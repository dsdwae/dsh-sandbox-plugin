using System.Text.Json;
using System.Text.RegularExpressions;
using MCPHub.SandboxExecutor.Config;
using MCPHub.SandboxExecutor.Protocol;
using MCPHub.SandboxExecutor.Security;
using MCPHub.SandboxExecutor.Services;

namespace MCPHub.SandboxExecutor;

internal static class Program
{
    private const string Version = "1.0.0";
    private const int DefaultAuditLimit = 50;
    private const int MaxAuditLimit = 200;
    private const int MaxAuditPaths = 10;

    /// <summary>
    /// Absolute path tokens in a command line: drive-rooted and UNC. Quoted arguments,
    /// spaces and shell metacharacters terminate a token, which is enough to spot an
    /// argument that points outside the granted roots.
    /// </summary>
    private static readonly Regex PathTokenRegex = new(
        @"[A-Za-z]:\\[^""'\s<>|]*|\\\\[^""'\s<>|]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly object OutputLock = new();

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (!TryParseArgs(args, out var configPath, out var noPipe, out var showHelp, out var parseError))
        {
            Console.Error.WriteLine(parseError);
            PrintUsage();
            return 2;
        }
        if (showHelp)
        {
            PrintUsage();
            return 0;
        }

        // One executor per user session. A named pipe accepts several server
        // instances on the same name, so without this guard a caller that fails
        // to reconnect silently spawns a second executor: two processes then own
        // two audit rings, two ACL caches and two pipe instances, and clients
        // land on whichever one answered first. The mutex is abandoned-safe: a
        // crashed predecessor leaves it unowned, so the next start takes it.
        Mutex? instanceLock = null;
        if (!noPipe)
        {
            instanceLock = new Mutex(false, @"Local\MCPHub.SandboxExecutor");
            bool owned;
            try
            {
                owned = instanceLock.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }
            if (!owned)
            {
                Console.WriteLine("Another sandbox executor instance is already serving; exiting.");
                return 0;
            }
        }

        Console.WriteLine($"MCP Hub Sandbox Executor {Version} (Step 3)");
        Console.WriteLine($"Config: {configPath}");
        Console.WriteLine("Mode: config + hot reload + named pipe + restricted process execution.");
        Console.WriteLine();

        using var store = new ConfigStore(configPath);
        store.Changed += result => PrintResult(result);
        SandboxPipeServer? server = null;
        SandboxRunner? runner = null;
        try
        {
            var audit = new AuditStore();
            store.LoadInitial();
            store.Start();
            Console.WriteLine($"Audit: {audit.FilePath}");

            if (!noPipe)
            {
                runner = new SandboxRunner();
                server = new SandboxPipeServer(
                    request => HandleRequest(request, store, runner, audit),
                    message => WriteLine($"[pipe] {message}"));
                server.Start();
                Console.WriteLine($"Pipe: \\\\.\\pipe\\{Protocol.PipeProtocol.PipeName}");
                Console.WriteLine($"AppContainer SID: {runner.AppContainerSid}");

                // Move the one-time PATH ACL propagation off the first tool
                // call's critical path; otherwise the first command after a DSH
                // start can block for tens of seconds on a large toolchain tree.
                var warmRunner = runner;
                _ = Task.Run(() =>
                {
                    var startedAt = DateTimeOffset.Now;
                    WriteLine("[warm] applying PATH read/execute grants in the background");
                    warmRunner.WarmUp(store.Current);
                    WriteLine($"[warm] done in {(DateTimeOffset.Now - startedAt).TotalSeconds:F1}s");
                });
            }
            else
            {
                Console.WriteLine("Pipe disabled by --no-pipe.");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"startup failed: {ex.Message}");
            server?.Dispose();
            runner?.Dispose();
            return 1;
        }

        Console.WriteLine($"Watching directory: {Path.GetDirectoryName(store.Path)}");
        Console.WriteLine("Edit the JSON file to see a hot-reload line. Ctrl+C exits.");
        Console.WriteLine();

        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };
        stop.Wait();
        server?.Dispose();
        runner?.Dispose();
        Console.WriteLine("Stopped.");
        return 0;
    }

    private static Task<PipeResponse> HandleRequest(
        PipeRequest request, ConfigStore store, SandboxRunner runner, AuditStore audit)
    {
        var action = (request.Action ?? "").Trim();
        if (action.Equals("Ping", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(PipeResponse.Ok(request.RequestId, new
            {
                Version,
                Step = 3,
                PipeName = PipeProtocol.PipeName,
                ConfigPath = store.Path,
                Config = store.Current,
                AppContainerSid = runner.AppContainerSid,
                Health = runner.GetHealth(store.Current),
            }));
        }

        if (action.Equals("GetConfig", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(PipeResponse.Ok(request.RequestId, store.Current));
        }

        if (action.Equals("GetAudit", StringComparison.OrdinalIgnoreCase))
        {
            var limit = Math.Clamp(
                ReadAuditLimit(request.Payload, DefaultAuditLimit), 1, MaxAuditLimit);
            return Task.FromResult(PipeResponse.Ok(request.RequestId, new
            {
                Entries = audit.Recent(limit),
            }));
        }

        if (action.Equals("ClearAudit", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(PipeResponse.Ok(request.RequestId, new
            {
                Cleared = audit.Clear(),
            }));
        }

        if (action.Equals("ExecuteTool", StringComparison.OrdinalIgnoreCase))
        {
            SandboxRequest? payload;
            try
            {
                payload = request.Payload.ValueKind == System.Text.Json.JsonValueKind.Object
                    ? request.Payload.Deserialize<SandboxRequest>(PipeProtocol.JsonOptions)
                    : null;
            }
            catch (Exception ex)
            {
                return Task.FromResult(PipeResponse.Fail(request.RequestId, "BAD_REQUEST", ex.Message));
            }

            if (payload == null || string.IsNullOrWhiteSpace(payload.CommandLine) ||
                string.IsNullOrWhiteSpace(payload.WorkingDirectory))
            {
                return Task.FromResult(PipeResponse.Fail(
                    request.RequestId, "BAD_REQUEST", "WorkingDirectory and CommandLine are required"));
            }

            var config = store.Current;
            var auditText = string.IsNullOrWhiteSpace(payload.AuditCommand) ? payload.CommandLine : payload.AuditCommand;
            if (payload.ToolName.Length > 0 &&
                config.BlockedTools.Any(t => payload.ToolName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                                             auditText.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                audit.Record(payload.SessionId, payload.ToolName, auditText,
                    "blocked-tool", Array.Empty<string>());
                return Task.FromResult(PipeResponse.Fail(
                    request.RequestId, "TOOL_BLOCKED", "command matched a blocked-tool policy keyword"));
            }

            RecordOutsidePaths(audit, config, payload);
            try
            {
                var result = runner.Run(payload, config);
                return Task.FromResult(PipeResponse.Ok(request.RequestId, result));
            }
            catch (SandboxException ex)
            {
                return Task.FromResult(PipeResponse.Fail(
                    request.RequestId, "EXEC_FAILED",
                    ex.NativeError != 0 ? $"{ex.Message} (Win32 {ex.NativeError})" : ex.Message));
            }
            catch (Exception ex)
            {
                return Task.FromResult(PipeResponse.Fail(request.RequestId, "EXEC_FAILED", ex.Message));
            }
        }

        return Task.FromResult(PipeResponse.Fail(
            request.RequestId,
            "UNKNOWN_ACTION",
            string.IsNullOrWhiteSpace(action) ? "Action is required" : $"Unknown action: {action}"));
    }

    /// <summary>
    /// Records — never blocks — an accepted command whose command line names absolute
    /// paths outside the working directory and every configured extra root. The entry
    /// is diagnostic: the command still runs under the normal ACL policy.
    /// </summary>
    private static void RecordOutsidePaths(AuditStore audit, SandboxConfig config, SandboxRequest payload)
    {
        try
        {
            var matches = PathTokenRegex.Matches(
                string.IsNullOrWhiteSpace(payload.AuditCommand) ? payload.CommandLine : payload.AuditCommand);
            if (matches.Count == 0) return;

            string workingDirectory;
            try { workingDirectory = Path.GetFullPath(payload.WorkingDirectory); }
            catch { workingDirectory = payload.WorkingDirectory; }

            var extraRoots = config.ExtraRoots ?? Array.Empty<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var outside = new List<string>();
            foreach (Match match in matches)
            {
                string full;
                try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(match.Value)); }
                catch { continue; }
                if (PathScope.IsSameOrInside(full, workingDirectory)) continue;
                if (extraRoots.Any(root => PathScope.IsSameOrInside(full, root))) continue;
                if (!seen.Add(full)) continue;
                outside.Add(full);
                if (outside.Count >= MaxAuditPaths) break;
            }

            if (outside.Count == 0) return;
            audit.Record(payload.SessionId, payload.ToolName,
                string.IsNullOrWhiteSpace(payload.AuditCommand) ? payload.CommandLine : payload.AuditCommand,
                "outside-path", outside);
        }
        catch (Exception ex)
        {
            // Auditing is advisory only; it must never fail the tool call.
            Console.Error.WriteLine($"[audit] path scan skipped: {ex.Message}");
        }
    }

    private static int ReadAuditLimit(JsonElement payload, int fallback)
    {
        if (payload.ValueKind != JsonValueKind.Object) return fallback;
        foreach (var name in new[] { "Limit", "limit" })
        {
            if (payload.TryGetProperty(name, out var element) &&
                element.ValueKind == JsonValueKind.Number &&
                element.TryGetInt32(out var value))
                return value;
        }
        return fallback;
    }

    private static void PrintResult(ConfigLoadResult result)
    {
        lock (OutputLock)
        {
            var stamp = result.LoadedAt.ToString("HH:mm:ss.fff");
            if (!string.IsNullOrEmpty(result.Error))
            {
                Console.Error.WriteLine($"[{stamp}] {(result.Initial ? "initial" : "reload")} ERROR: {result.Error}");
                if (result.Config != null)
                    Console.Error.WriteLine($"           keep: {result.Config.Describe()}");
                return;
            }

            Console.WriteLine($"[{stamp}] {(result.Initial ? "initial" : "reload")} loaded {result.Path}");
            Console.WriteLine($"           {result.Config?.Describe() ?? "no config"}");
        }
    }

    private static void WriteLine(string message)
    {
        lock (OutputLock) Console.WriteLine(message);
    }

    private static bool TryParseArgs(
        string[] args, out string configPath, out bool noPipe, out bool showHelp, out string error)
    {
        configPath = ConfigStore.GetDefaultPath();
        noPipe = false;
        showHelp = false;
        error = "";
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help")
            {
                showHelp = true;
                return true;
            }
            if (arg == "--no-pipe")
            {
                noPipe = true;
                continue;
            }
            if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                var value = arg["--config=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                {
                    error = "--config requires a path";
                    return false;
                }
                configPath = Path.GetFullPath(value);
                continue;
            }
            if (arg == "--config")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = "--config requires a path";
                    return false;
                }
                configPath = Path.GetFullPath(args[++i]);
                continue;
            }
            error = $"unknown argument: {arg}";
            return false;
        }
        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: MCPHub.SandboxExecutor [--config <path>] [--no-pipe]");
        Console.WriteLine();
        Console.WriteLine("  --config <path>  JSON file to watch (default: %UserProfile%\\.dsh\\sandbox\\sandbox.json)");
        Console.WriteLine("  --no-pipe        disable the named-pipe server (Step 1 hot-reload testing)");
        Console.WriteLine("  -h, --help       show this help");
        Console.WriteLine();
        Console.WriteLine("Sandbox fields: EnforceSandbox, AllowDesktopInteraction, BlockedTools, PythonRedirects, EnableNetwork.");
        Console.WriteLine("The config file is read-only; the executor never rewrites the MCP Hub gateway config.");
    }
}
