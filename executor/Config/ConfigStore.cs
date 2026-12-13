using System.Text.Json;

namespace MCPHub.SandboxExecutor.Config;

public sealed class SandboxConfig
{
    /// <summary>
    /// Empty by default. The keyword list is a user-owned, coarse convenience
    /// filter (substring match on the plaintext command line), not a security
    /// boundary; shipping defaults here only produced false positives.
    /// </summary>
    public static readonly string[] DefaultBlockedTools = Array.Empty<string>();

    public bool EnforceSandbox { get; set; } = true;
    public bool AllowDesktopInteraction { get; set; }
    public string[] BlockedTools { get; set; } = DefaultBlockedTools.ToArray();
    public bool PythonRedirects { get; set; } = true;
    public bool EnableNetwork { get; set; } = true;
    public string PrivateWindowStation { get; set; } = "";
    public int ExecutionTimeoutMs { get; set; } = 300000;

    /// <summary>
    /// Additional directories, besides the per-call working directory, that the
    /// confined process may read and write. Empty by default.
    /// </summary>
    public string[] ExtraRoots { get; set; } = Array.Empty<string>();

    public SandboxConfig Normalize()
    {
        BlockedTools = (BlockedTools ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ExtraRoots = (ExtraRoots ?? Array.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(r =>
            {
                try { return Path.GetFullPath(r); }
                catch { return r; }
            })
            .ToArray();
        ExecutionTimeoutMs = Math.Clamp(ExecutionTimeoutMs, 1000, 3_600_000);
        return this;
    }

    public string Describe()
    {
        var tools = BlockedTools.Length == 0 ? "(none)" : string.Join(", ", BlockedTools);
        var roots = ExtraRoots is { Length: > 0 } ? string.Join(", ", ExtraRoots) : "(none)";
        return $"EnforceSandbox={EnforceSandbox.ToString().ToLowerInvariant()} " +
               $"AllowDesktopInteraction={AllowDesktopInteraction.ToString().ToLowerInvariant()} " +
               $"PythonRedirects={PythonRedirects.ToString().ToLowerInvariant()} " +
               $"EnableNetwork={EnableNetwork.ToString().ToLowerInvariant()} " +
               $"PrivateWindowStation={(string.IsNullOrWhiteSpace(PrivateWindowStation) ? "(default desktop)" : PrivateWindowStation)} " +
               $"ExecutionTimeoutMs={ExecutionTimeoutMs} " +
               $"BlockedTools=[{tools}] " +
               $"ExtraRoots=[{roots}]";
    }
}

public sealed record ConfigLoadResult(
    string Path,
    SandboxConfig? Config,
    string? Error,
    bool Initial,
    DateTimeOffset LoadedAt);

public sealed class ConfigStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _path;
    private readonly string _directory;
    private readonly string _fileName;
    private readonly object _sync = new();
    private readonly object _loadGate = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private SandboxConfig? _current;
    private bool _disposed;

    public ConfigStore(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        _directory = System.IO.Path.GetDirectoryName(_path) ?? Environment.CurrentDirectory;
        _fileName = System.IO.Path.GetFileName(_path);
    }

    public event Action<ConfigLoadResult>? Changed;

    public string Path => _path;

    public SandboxConfig Current
    {
        get
        {
            lock (_sync) return _current ?? new SandboxConfig();
        }
    }

    public static string GetDefaultPath()
    {
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(dshHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            dshHome = System.IO.Path.Combine(home, ".dsh");
        }
        return System.IO.Path.Combine(dshHome, "sandbox", "sandbox.json");
    }

    public void LoadInitial()
    {
        Directory.CreateDirectory(_directory);
        if (!File.Exists(_path))
        {
            try
            {
                var defaults = new SandboxConfig().Normalize();
                var text = JsonSerializer.Serialize(defaults, new JsonSerializerOptions
                {
                    WriteIndented = true,
                });
                File.WriteAllText(_path, text, new System.Text.UTF8Encoding(false));
            }
            catch
            {
                // Load() below will publish the actionable error while keeping
                // the built-in safe defaults.
            }
        }
        Load(initial: true);
    }

    public void Start()
    {
        if (_watcher != null) return;
        Directory.CreateDirectory(_directory);
        _watcher = new FileSystemWatcher(_directory, _fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size |
                           NotifyFilters.FileName | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnWatcherError;
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => ScheduleReload();
    private void OnRenamed(object sender, RenamedEventArgs e) => ScheduleReload();

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var error = e.GetException().Message;
        Publish(new ConfigLoadResult(_path, Current, $"watcher error: {error}", false, DateTimeOffset.Now));
    }

    private void ScheduleReload()
    {
        if (_disposed) return;
        lock (_sync)
        {
            // Editors commonly write a temp file, rename it, and fire several
            // events. Coalesce them so one save produces one reload.
            var next = new Timer(_ => Load(initial: false), null, 350, Timeout.Infinite);
            var old = _debounce;
            _debounce = next;
            old?.Dispose();
        }
    }

    private void Load(bool initial)
    {
        lock (_loadGate)
        {
            var now = DateTimeOffset.Now;
            if (!File.Exists(_path))
            {
                var defaults = new SandboxConfig();
                lock (_sync) _current = defaults;
                Publish(new ConfigLoadResult(_path, defaults, "file not found; using defaults", initial, now));
                return;
            }

            try
            {
                var text = File.ReadAllText(_path);
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });

                var target = doc.RootElement;
                // The normal schema is top-level. Accept a nested "Sandbox"
                // object as a forward-compatible fallback for shared configs.
                if (!target.TryGetProperty(nameof(SandboxConfig.EnforceSandbox), out _) &&
                    !target.TryGetProperty("EnforceSandbox", out _) &&
                    target.TryGetProperty("Sandbox", out var nested) &&
                    nested.ValueKind == JsonValueKind.Object)
                {
                    target = nested;
                }

                var config = target.Deserialize<SandboxConfig>(JsonOptions) ?? new SandboxConfig();
                config.Normalize();
                lock (_sync) _current = config;
                Publish(new ConfigLoadResult(_path, config, null, initial, now));
            }
            catch (Exception ex)
            {
                // Keep the last known-good config. A partially written file or
                // an editor's atomic-save transition can cause transient events.
                Publish(new ConfigLoadResult(_path, Current, $"reload failed: {ex.Message}", initial, now));
            }
        }
    }

    private void Publish(ConfigLoadResult result) => Changed?.Invoke(result);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnChanged;
            _watcher.Created -= OnChanged;
            _watcher.Deleted -= OnChanged;
            _watcher.Renamed -= OnRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }
        lock (_sync)
        {
            _debounce?.Dispose();
            _debounce = null;
        }
    }
}
