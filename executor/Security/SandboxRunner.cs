using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MCPHub.SandboxExecutor.Config;
using MCPHub.SandboxExecutor.Interop;
using MCPHub.SandboxExecutor.Networking;

namespace MCPHub.SandboxExecutor.Security;

public sealed class SandboxRequest
{
    public string SessionId { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string CommandLine { get; set; } = "";
    /// <summary>
    /// The command in plain text. <see cref="CommandLine"/> is the shell invocation
    /// the plugin builds, which on Windows is an -EncodedCommand base64 blob, so
    /// policy keyword matching and audit path scanning must use this instead.
    /// Empty when the caller has nothing to add.
    /// </summary>
    public string AuditCommand { get; set; } = "";
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ToolName { get; set; } = "";
    public int TimeoutMs { get; set; }
}

public sealed record SandboxHealth(
    bool SandboxEnabled,
    bool DesktopIsolationRequested,
    bool DesktopIsolationActive,
    string DesktopIsolation,
    bool Degraded,
    string? Warning,
    bool WindowStationAvailable);

public sealed class SandboxResult
{    public int ExitCode { get; set; }
    public string StdOut { get; set; } = "";
    public string StdErr { get; set; } = "";
    public bool TimedOut { get; set; }
    public bool Sandboxed { get; set; }
    public string LaunchMethod { get; set; } = "";
    public long DurationMs { get; set; }
}

public sealed class SandboxException : Exception
{
    public SandboxException(string message, int nativeError = 0) : base(message)
    {
        NativeError = nativeError;
    }

    public int NativeError { get; }
}

/// <summary>
/// Step 3 execution path, now based on Windows AppContainer (LowBox). No
/// restricted-token privileges are required, and no WindowStation/Desktop ACL is
/// modified. Default-deny filesystem access is opened only for the workspace,
/// its sandbox profile, and a non-system program file when necessary.
/// </summary>
public sealed class SandboxRunner : IDisposable
{
    private const int ExecutionTimeoutMs = 300_000;
    private const int MaxOutputBytes = 2 * 1024 * 1024;
    private const uint FileGenericRead = 0x00120089;
    private const uint FileGenericExecute = 0x001200A0;
    private const uint FileReadExecute = FileGenericRead | FileGenericExecute;
    private const uint FileReadWriteExecute = FileGenericRead | FileGenericWrite | FileGenericExecute | 0x00010000 | 0x00000040;
    private const uint FileGenericWrite = 0x00120116;

    private readonly IntPtr _appContainerSid;
    private readonly string _appContainerName;
    private readonly LocalProxyServer _proxy;
    private readonly HashSet<string> _aclReady = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _aclLock = new();
    private IntPtr _internetClientSid;
    private bool _networkConfigured;
    private bool _loopbackAdded;
    private bool _pathAclsApplied;
    private IntPtr _privateWinsta;
    private IntPtr _privateDesktop;
    private string _privateDesktopPath = "";
    private bool _disposed;

    public SandboxRunner()
    {
        _proxy = new LocalProxyServer();
        // One stable AppContainer identity for every executor run. A per-process
        // name (the old "<name>_<pid>_<random>" scheme) forced Windows to create
        // a brand-new container profile on every executor start, which costs tens
        // of seconds on the first command and leaves one orphan profile folder
        // per run under %LOCALAPPDATA%\Packages. A stable name also keeps the
        // derived SID stable, so the ACL grants applied for a workspace and for
        // the toolchain stay valid across DSH sessions instead of being redone.
        _appContainerName = "MCPHubSandbox";

        var hr = NativeMethods.CreateAppContainerProfile(
            _appContainerName, _appContainerName, _appContainerName, IntPtr.Zero, 0, out _appContainerSid);
        if (hr != 0)
        {
            // Normal path after the first run: the profile already exists, so
            // derive its SID instead of failing.
            hr = NativeMethods.DeriveAppContainerSidFromAppContainerName(_appContainerName, out _appContainerSid);
            if (hr != 0 || _appContainerSid == IntPtr.Zero)
                throw new SandboxException($"CreateAppContainerProfile failed: 0x{hr:X8}");
        }
        AppContainerSid = GetSidString(_appContainerSid);
    }

    public string AppContainerSid { get; }
    public string AppContainerName => _appContainerName;
    public int ProxyPort => _proxy.Port;

    public SandboxHealth GetHealth(SandboxConfig config)
    {
        var name = (config.PrivateWindowStation ?? "").Trim();
        // Probe the WindowStation independently of the bypass decision: "is the
        // keeper holding the private desktop" and "is protection switched on"
        // are different questions, and the settings page shows both.
        var winstaAvailable = false;
        if (name.Length > 0)
        {
            var probe = NativeMethods.OpenWindowStationW(name, false, NativeMethods.WINSTA_ALL_ACCESS);
            if (probe != IntPtr.Zero)
            {
                winstaAvailable = true;
                NativeMethods.CloseWindowStation(probe);
            }
        }

        if (!config.EnforceSandbox)
            return new SandboxHealth(false, false, false, "DISABLED", true,
                "EnforceSandbox=false: commands run without AppContainer confinement", winstaAvailable);

        if (config.AllowDesktopInteraction)
            return new SandboxHealth(true, false, false, "BYPASSED", true,
                "AllowDesktopInteraction=true: desktop/screenshot isolation is disabled", winstaAvailable);

        if (name.Length == 0)
            return new SandboxHealth(true, true, false, "INACTIVE", true,
                "PrivateWindowStation is empty: desktop/screenshot isolation is inactive", winstaAvailable);

        if (!winstaAvailable)
            return new SandboxHealth(true, true, false, "UNAVAILABLE", true,
                $"Private WindowStation '{name}' is unavailable; run Install-Keeper.ps1 elevated", winstaAvailable);

        return new SandboxHealth(true, true, true, "ACTIVE", false, null, winstaAvailable);
    }

    /// <summary>
    /// Applies the PATH-wide read/execute grants ahead of the first command.
    /// Propagating one inheritable ACE over a large toolchain tree (a Python or
    /// JDK install can hold tens of thousands of files) costs tens of seconds,
    /// and doing it inside the first ExecuteTool request makes the first tool
    /// call look hung. Safe to call from a background thread; PrepareAcl is
    /// idempotent and guarded by its own lock.
    /// </summary>
    public void WarmUp(SandboxConfig config)
    {
        if (config == null || !config.EnforceSandbox) return;
        try
        {
            EnsurePathRuntimeAcls();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[sandbox] warm-up skipped: {ex.Message}");
        }
    }

    public SandboxResult Run(SandboxRequest request, SandboxConfig config)
    {
        if (request == null) throw new SandboxException("request is required");
        if (string.IsNullOrWhiteSpace(request.CommandLine)) throw new SandboxException("CommandLine is required");
        // CommandLine is the encoded shell invocation; policy keywords must be
        // matched against the plaintext the caller supplied.
        var policyText = string.IsNullOrWhiteSpace(request.AuditCommand) ? request.CommandLine : request.AuditCommand;
        if (request.ToolName.Length > 0 &&
            config.BlockedTools.Any(t => request.ToolName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                                         policyText.Contains(t, StringComparison.OrdinalIgnoreCase)))
            throw new SandboxException($"command blocked by policy keyword '{config.BlockedTools.First(t => request.ToolName.Contains(t, StringComparison.OrdinalIgnoreCase) || policyText.Contains(t, StringComparison.OrdinalIgnoreCase))}'");

        var workingDirectory = Path.GetFullPath(request.WorkingDirectory);
        if (!Directory.Exists(workingDirectory))
            Directory.CreateDirectory(workingDirectory);

        var sandboxRoot = Path.Combine(
            Path.GetDirectoryName(ConfigStore.GetDefaultPath()) ?? Path.GetTempPath(),
            "runtime");
        var sessionRoot = Path.Combine(sandboxRoot, SessionKey(request.SessionId));
        var sandboxTemp = Path.Combine(sessionRoot, "temp");
        var profile = Path.Combine(sessionRoot, "profile");
        var pipCache = Path.Combine(profile, "pip-cache");
        var packageTemp = Path.Combine(profile, "AppData", "Local", "Packages",
            _appContainerName, "AC", "Temp");
        var localTemp = Path.Combine(profile, "AppData", "Local", "Temp");
        Directory.CreateDirectory(sandboxTemp);
        Directory.CreateDirectory(Path.Combine(profile, "AppData", "Roaming"));
        Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local"));
        Directory.CreateDirectory(pipCache);
        Directory.CreateDirectory(packageTemp);
        Directory.CreateDirectory(localTemp);

        if (config.EnforceSandbox)
        {
            // AllowDesktopInteraction can flip through the config watcher between
            // commands. Release the cached private desktop first so the next launch
            // really happens on the interactive desktop instead of reusing the
            // handles opened for an earlier command.
            if (config.AllowDesktopInteraction)
                ReleasePrivateDesktop();
            else
                EnsurePrivateDesktop(config);
            PrepareAcl(workingDirectory, FileReadWriteExecute, inherit: true);
            PrepareTraversalAcl(workingDirectory);
            foreach (var extraRoot in config.ExtraRoots ?? Array.Empty<string>())
            {
                if (!Directory.Exists(extraRoot)) continue;
                // A root inside the working directory is already covered by the two
                // grants above; only roots outside it need their own traversal chain.
                if (PathScope.IsSameOrInside(extraRoot, workingDirectory)) continue;
                try
                {
                    PrepareTraversalAcl(extraRoot);
                    PrepareAcl(extraRoot, FileReadWriteExecute, inherit: true);
                }
                catch (Exception ex)
                {
                    // One unusable root must not fail an otherwise valid command.
                    Console.Error.WriteLine($"[sandbox] extra root ACL skipped: {extraRoot} ({ex.Message})");
                }
            }
            PrepareAcl(Path.GetDirectoryName(sandboxRoot)!, FileReadExecute, inherit: false);
            PrepareAcl(sandboxRoot, FileReadWriteExecute, inherit: true);
            var nodeRuntime = Path.Combine(Path.GetDirectoryName(sandboxRoot)!, "node");
            if (Directory.Exists(nodeRuntime)) PrepareAcl(nodeRuntime, FileReadExecute, inherit: true);
            PrepareAcl(sessionRoot, FileReadWriteExecute, inherit: true);
            PrepareAcl(sandboxTemp, FileReadWriteExecute, inherit: true);
            PrepareAcl(profile, FileReadWriteExecute, inherit: true);
            PrepareAcl(pipCache, FileReadWriteExecute, inherit: true);
            PrepareAcl(Path.Combine(profile, "AppData", "Local", "Packages"),
                FileReadWriteExecute, inherit: true);
            PrepareAcl(packageTemp, FileReadWriteExecute, inherit: true);
            PrepareAcl(localTemp, FileReadWriteExecute, inherit: true);
            PrepareProgramAcl(request.CommandLine);
            EnsurePathRuntimeAcls();
            if (config.EnableNetwork) EnsureNetwork();
        }

        var environment = BuildEnvironment(sandboxTemp, profile, request.EnvironmentVariables,
            config.EnforceSandbox && config.EnableNetwork, config.PythonRedirects);
        var timeoutMs = request.TimeoutMs > 0
            ? Math.Min(request.TimeoutMs, config.ExecutionTimeoutMs)
            : config.ExecutionTimeoutMs;
        var started = DateTimeOffset.UtcNow;
        var result = config.EnforceSandbox
            ? RunAppContainer(workingDirectory, environment, request.CommandLine,
                config.EnableNetwork, timeoutMs)
            : RunNormal(workingDirectory, environment, request.CommandLine, timeoutMs);
        result.DurationMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
        return result;
    }

    private SandboxResult RunAppContainer(string workingDirectory, Dictionary<string, string> environment,
                                          string commandLine, bool networkEnabled, int timeoutMs)
    {
        var envBlock = BuildEnvironmentBlock(environment);
        var startup = CreateStartupInfo(out var stdinRead, out var stdinWrite,
            out var stdoutRead, out var stdoutWrite, out var stderrRead, out var stderrWrite);
        if (!string.IsNullOrEmpty(_privateDesktopPath))
            startup.lpDesktop = _privateDesktopPath;
        var attrSize = IntPtr.Zero;
        var attributeCount = 1;
        NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref attrSize);
        var attrList = Marshal.AllocHGlobal(attrSize);
        var capsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.SecurityCapabilities>());
        var capsArray = IntPtr.Zero;
        NativeMethods.ProcessInformation process = default;
        var job = IntPtr.Zero;
        try
        {
            if (!NativeMethods.InitializeProcThreadAttributeList(attrList, attributeCount, 0, ref attrSize))
                throw new SandboxException("InitializeProcThreadAttributeList failed", Marshal.GetLastWin32Error());

            if (networkEnabled)
            {
                capsArray = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.SidAndAttributes>());
                Marshal.StructureToPtr(new NativeMethods.SidAndAttributes
                {
                    Sid = _internetClientSid,
                    Attributes = NativeMethods.SE_GROUP_ENABLED,
                }, capsArray, false);
            }

            var caps = new NativeMethods.SecurityCapabilities
            {
                AppContainerSid = _appContainerSid,
                Capabilities = capsArray,
                CapabilityCount = networkEnabled ? 1u : 0u,
                Reserved = 0,
            };
            Marshal.StructureToPtr(caps, capsPtr, false);
            if (!NativeMethods.UpdateProcThreadAttribute(
                    attrList, 0,
                    (IntPtr)NativeMethods.PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES,
                    capsPtr, (IntPtr)Marshal.SizeOf<NativeMethods.SecurityCapabilities>(),
                    IntPtr.Zero, IntPtr.Zero))
                throw new SandboxException("UpdateProcThreadAttribute(AppContainer) failed", Marshal.GetLastWin32Error());

            var startupEx = new NativeMethods.StartupInfoEx
            {
                StartupInfo = startup,
                lpAttributeList = attrList,
            };
            startupEx.StartupInfo.cb = Marshal.SizeOf<NativeMethods.StartupInfoEx>();

            job = CreateKillOnCloseJob();
            const uint flags = NativeMethods.CREATE_SUSPENDED |
                               NativeMethods.CREATE_UNICODE_ENVIRONMENT |
                               NativeMethods.CREATE_NO_WINDOW |
                               NativeMethods.EXTENDED_STARTUPINFO_PRESENT;
            if (!NativeMethods.CreateProcessWithStartupInfoEx(
                    null, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags,
                    envBlock, workingDirectory, ref startupEx, out process))
                throw new SandboxException("CreateProcess(AppContainer) failed", Marshal.GetLastWin32Error());

            CloseHandle(stdinWrite);
            stdinWrite = IntPtr.Zero;
            CloseHandle(stdoutWrite);
            stdoutWrite = IntPtr.Zero;
            CloseHandle(stderrWrite);
            stderrWrite = IntPtr.Zero;

            if (!NativeMethods.AssignProcessToJobObject(job, process.hProcess))
                throw new SandboxException("AssignProcessToJobObject failed", Marshal.GetLastWin32Error());

            if (NativeMethods.ResumeThread(process.hThread) == -1)
                throw new SandboxException("ResumeThread failed", Marshal.GetLastWin32Error());

            var stdoutTask = ReadPipeAsync(stdoutRead);
            var stderrTask = ReadPipeAsync(stderrRead);
            stdoutRead = IntPtr.Zero;
            stderrRead = IntPtr.Zero;

            var wait = NativeMethods.WaitForSingleObject(process.hProcess, (uint)timeoutMs);
            var timedOut = wait == NativeMethods.WAIT_TIMEOUT;
            if (timedOut)
            {
                NativeMethods.TerminateJobObject(job, 1);
                NativeMethods.WaitForSingleObject(process.hProcess, 5000);
            }

            var stdout = WaitForOutput(stdoutTask);
            var stderr = WaitForOutput(stderrTask);
            NativeMethods.GetExitCodeProcess(process.hProcess, out var exitCode);
            return new SandboxResult
            {
                ExitCode = unchecked((int)exitCode),
                StdOut = stdout,
                StdErr = stderr,
                TimedOut = timedOut,
                Sandboxed = true,
                LaunchMethod = "AppContainer",
            };
        }
        finally
        {
            if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
            if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
            CloseHandle(stdinRead);
            CloseHandle(stdinWrite);
            CloseHandle(stdoutRead);
            CloseHandle(stdoutWrite);
            CloseHandle(stderrRead);
            CloseHandle(stderrWrite);
            if (job != IntPtr.Zero) CloseHandle(job);
            NativeMethods.DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
            Marshal.FreeHGlobal(capsPtr);
            if (capsArray != IntPtr.Zero) Marshal.FreeHGlobal(capsArray);
            Marshal.FreeHGlobal(envBlock);
        }
    }

    private SandboxResult RunNormal(string workingDirectory, Dictionary<string, string> environment,
                                    string commandLine, int timeoutMs)
    {
        var envBlock = BuildEnvironmentBlock(environment);
        var startup = CreateStartupInfo(out var stdinRead, out var stdinWrite,
            out var stdoutRead, out var stdoutWrite, out var stderrRead, out var stderrWrite);
        NativeMethods.ProcessInformation process = default;
        try
        {
            const uint flags = NativeMethods.CREATE_SUSPENDED |
                               NativeMethods.CREATE_UNICODE_ENVIRONMENT |
                               NativeMethods.CREATE_NO_WINDOW;
            if (!NativeMethods.CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags,
                    envBlock, workingDirectory, ref startup, out process))
                throw new SandboxException("cannot create process", Marshal.GetLastWin32Error());

            CloseHandle(stdinWrite);
            stdinWrite = IntPtr.Zero;
            CloseHandle(stdoutWrite);
            stdoutWrite = IntPtr.Zero;
            CloseHandle(stderrWrite);
            stderrWrite = IntPtr.Zero;
            NativeMethods.ResumeThread(process.hThread);

            var stdoutTask = ReadPipeAsync(stdoutRead);
            var stderrTask = ReadPipeAsync(stderrRead);
            stdoutRead = IntPtr.Zero;
            stderrRead = IntPtr.Zero;

            var timedOut = NativeMethods.WaitForSingleObject(process.hProcess, (uint)timeoutMs) == NativeMethods.WAIT_TIMEOUT;
            if (timedOut)
            {
                NativeMethods.TerminateProcess(process.hProcess, 1);
                NativeMethods.WaitForSingleObject(process.hProcess, 5000);
            }
            var stdout = WaitForOutput(stdoutTask);
            var stderr = WaitForOutput(stderrTask);
            NativeMethods.GetExitCodeProcess(process.hProcess, out var exitCode);
            return new SandboxResult
            {
                ExitCode = unchecked((int)exitCode),
                StdOut = stdout,
                StdErr = stderr,
                TimedOut = timedOut,
                Sandboxed = false,
                LaunchMethod = "CreateProcess",
            };
        }
        finally
        {
            if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
            if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
            CloseHandle(stdinRead);
            CloseHandle(stdinWrite);
            CloseHandle(stdoutRead);
            CloseHandle(stdoutWrite);
            CloseHandle(stderrRead);
            CloseHandle(stderrWrite);
            Marshal.FreeHGlobal(envBlock);
        }
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            throw new SandboxException("CreateJobObject failed", Marshal.GetLastWin32Error());

        var info = new NativeMethods.JobObjectExtendedLimitInformation
        {
            BasicLimitInformation =
            {
                LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };
        if (!NativeMethods.SetInformationJobObject(
                job, NativeMethods.JobObjectExtendedLimitInformationClass, ref info,
                (uint)Marshal.SizeOf<NativeMethods.JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            CloseHandle(job);
            throw new SandboxException("SetInformationJobObject failed", error);
        }

        var ui = new NativeMethods.JobObjectBasicUiRestrictions
        {
            UIRestrictionsClass = NativeMethods.JOB_OBJECT_UILIMIT_HANDLES |
                                  NativeMethods.JOB_OBJECT_UILIMIT_DESKTOP |
                                  NativeMethods.JOB_OBJECT_UILIMIT_READCLIPBOARD |
                                  NativeMethods.JOB_OBJECT_UILIMIT_WRITECLIPBOARD |
                                  NativeMethods.JOB_OBJECT_UILIMIT_GLOBALATOMS,
        };
        NativeMethods.SetInformationJobObjectUi(
            job, NativeMethods.JobObjectBasicUIRestrictionsClass, ref ui,
            (uint)Marshal.SizeOf<NativeMethods.JobObjectBasicUiRestrictions>());
        return job;
    }

    private static NativeMethods.StartupInfo CreateStartupInfo(
        out IntPtr stdinRead, out IntPtr stdinWrite,
        out IntPtr stdoutRead, out IntPtr stdoutWrite,
        out IntPtr stderrRead, out IntPtr stderrWrite)
    {
        var sa = new NativeMethods.SecurityAttributes
        {
            nLength = Marshal.SizeOf<NativeMethods.SecurityAttributes>(),
            bInheritHandle = 1,
        };
        if (!NativeMethods.CreatePipe(out stdinRead, out stdinWrite, ref sa, 0))
            throw new SandboxException("CreatePipe(stdin) failed", Marshal.GetLastWin32Error());
        if (!NativeMethods.CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0))
        {
            CloseHandle(stdinRead); CloseHandle(stdinWrite);
            throw new SandboxException("CreatePipe(stdout) failed", Marshal.GetLastWin32Error());
        }
        if (!NativeMethods.CreatePipe(out stderrRead, out stderrWrite, ref sa, 0))
        {
            CloseHandle(stdinRead); CloseHandle(stdinWrite);
            CloseHandle(stdoutRead); CloseHandle(stdoutWrite);
            throw new SandboxException("CreatePipe(stderr) failed", Marshal.GetLastWin32Error());
        }
        NativeMethods.SetHandleInformation(stdinWrite, NativeMethods.HANDLE_FLAG_INHERIT, 0);
        NativeMethods.SetHandleInformation(stdoutRead, NativeMethods.HANDLE_FLAG_INHERIT, 0);
        NativeMethods.SetHandleInformation(stderrRead, NativeMethods.HANDLE_FLAG_INHERIT, 0);

        return new NativeMethods.StartupInfo
        {
            cb = Marshal.SizeOf<NativeMethods.StartupInfo>(),
            dwFlags = NativeMethods.STARTF_USESTDHANDLES | NativeMethods.STARTF_USESHOWWINDOW,
            wShowWindow = NativeMethods.SW_HIDE,
            hStdInput = stdinRead,
            hStdOutput = stdoutWrite,
            hStdError = stderrWrite,
        };
    }
    private static string SessionKey(string sessionId)
    {
        var raw = string.IsNullOrWhiteSpace(sessionId) ? "default" : sessionId;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return hash[..16];
    }

    private void PrepareTraversalAcl(string workingDirectory)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var current = Directory.GetParent(workingDirectory);
        while (current != null)
        {
            if (current.FullName.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) break;
            try
            {
                PrepareAcl(current.FullName, FileReadExecute, inherit: false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[sandbox] traversal ACL skipped: {current.FullName} ({ex.Message})");
            }
            current = current.Parent;
        }
    }
    private void PrepareAcl(string path, uint access, bool inherit)
    {
        lock (_aclLock)
        {
            // PATH commonly lists the same directory twice ("C:\X" and "C:\X\").
            // Path.GetFullPath keeps the trailing separator, so the raw string
            // would produce two different keys and propagate one inheritable ACE
            // over the whole tree twice. Normalize the identity key.
            var key = Path.TrimEndingDirectorySeparator(path) + "|" + access + "|" + inherit;
            if (_aclReady.Contains(key)) return;

            // Windows re-propagates an inheritable ACE through the whole subtree
            // even when the resulting DACL is identical. On a 47k-file toolchain
            // directory that is tens of seconds per executor start, so ask the
            // existing DACL first and skip the write when the grant is already
            // there. The first run on a machine still pays the propagation once.
            if (HasGrant(path, access, inherit))
            {
                _aclReady.Add(key);
                return;
            }

            var rc = NativeMethods.GetNamedSecurityInfo(
                path, NativeMethods.SE_FILE_OBJECT, NativeMethods.DACL_SECURITY_INFORMATION,
                out _, out _, out var oldDacl, out _, out var securityDescriptor);
            if (rc != 0)
                throw new SandboxException("GetNamedSecurityInfo failed", (int)rc);

            IntPtr newDacl = IntPtr.Zero;
            try
            {
                var entry = new NativeMethods.ExplicitAccess
                {
                    grfAccessPermissions = access,
                    grfAccessMode = NativeMethods.GRANT_ACCESS,
                    grfInheritance = inherit
                        ? NativeMethods.SUB_CONTAINERS_AND_OBJECTS_INHERIT
                        : NativeMethods.NO_INHERITANCE,
                    Trustee = new NativeMethods.Trustee
                    {
                        TrusteeForm = NativeMethods.TRUSTEE_IS_SID,
                        TrusteeType = NativeMethods.TRUSTEE_IS_UNKNOWN,
                        ptstrName = _appContainerSid,
                    },
                };
                var aclRc = NativeMethods.SetEntriesInAclW(1, new[] { entry }, oldDacl, out newDacl);
                if (aclRc != 0)
                    throw new SandboxException("SetEntriesInAcl failed", (int)aclRc);

                var setRc = NativeMethods.SetNamedSecurityInfo(
                    path, NativeMethods.SE_FILE_OBJECT, NativeMethods.DACL_SECURITY_INFORMATION,
                    IntPtr.Zero, IntPtr.Zero, newDacl, IntPtr.Zero);
                if (setRc != 0)
                    throw new SandboxException("SetNamedSecurityInfo failed", (int)setRc);
                _aclReady.Add(key);
            }
            finally
            {
                if (newDacl != IntPtr.Zero) NativeMethods.LocalFree(newDacl);
                if (securityDescriptor != IntPtr.Zero) NativeMethods.LocalFree(securityDescriptor);
            }
        }
    }

    /// <summary>
    /// True when the AppContainer SID already holds at least <paramref name="access"/>
    /// on this object, with inheritable scope when one was requested. Reads the
    /// object's own DACL only, so it stays cheap on directories with huge
    /// subtrees; any doubt returns false and the native grant path runs and
    /// reports its own error.
    /// </summary>
    private bool HasGrant(string path, uint access, bool inherit)
    {
        try
        {
            var isDirectory = Directory.Exists(path);
            FileSystemSecurity security = isDirectory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            var sid = new SecurityIdentifier(AppContainerSid);
            var wantRights = (int)access;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (!rule.IdentityReference.Equals(sid)) continue;
                if (((int)rule.FileSystemRights & wantRights) != wantRights) continue;
                if (inherit && isDirectory &&
                    (rule.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) !=
                    (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) continue;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void PrepareProgramAcl(string commandLine)
    {
        var program = FirstToken(commandLine);
        if (string.IsNullOrEmpty(program)) return;
        string full;
        try { full = Path.GetFullPath(program); }
        catch { return; }
        if (!File.Exists(full)) return;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (full.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        try { PrepareAcl(full, FileReadExecute, inherit: false); } catch { }
    }

    private void EnsurePathRuntimeAcls()
    {
        if (_pathAclsApplied) return;
        _pathAclsApplied = true;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var raw in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim('"'))); } catch { continue; }
            if (!Directory.Exists(full)) continue;
            if (full.Equals(windows.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) continue;
            if (full.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) continue;
            var lower = full.ToLowerInvariant();
            if (lower.Contains("\\system32") || lower.Contains("\\syswow64") || lower.Contains("\\windows\\")) continue;
            if (Path.GetPathRoot(full)?.Equals(full, StringComparison.OrdinalIgnoreCase) == true) continue;
            try { PrepareAcl(full, FileReadExecute, inherit: true); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[sandbox] PATH read ACL skipped: {full} ({ex.Message})");
            }
        }
    }

    private void EnsureNetwork()
    {
        if (_networkConfigured) return;
        if (!NativeMethods.ConvertStringSidToSid("S-1-15-3-1", out _internetClientSid) ||
            _internetClientSid == IntPtr.Zero)
            throw new SandboxException("cannot create internetClient capability SID", Marshal.GetLastWin32Error());
        EnsureLoopbackExemption();
        _networkConfigured = true;
    }

    private void EnsureLoopbackExemption()
    {
        if (_loopbackAdded) return;
        var cni = Path.Combine(Environment.SystemDirectory, "CheckNetIsolation.exe");
        if (!File.Exists(cni)) throw new SandboxException("CheckNetIsolation.exe not found");
        var psi = new ProcessStartInfo(cni)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("LoopbackExempt");
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add("-n=" + _appContainerName);
        using var process = Process.Start(psi) ?? throw new SandboxException("cannot start CheckNetIsolation.exe");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(5000))
        {
            try { process.Kill(); } catch { }
            throw new SandboxException("CheckNetIsolation timeout");
        }
        if (process.ExitCode != 0)
            throw new SandboxException($"CheckNetIsolation failed ({process.ExitCode}): {stderr.Trim()} {stdout.Trim()}".Trim());
        _loopbackAdded = true;
    }

    private static string FirstToken(string commandLine)
    {
        var text = commandLine.TrimStart();
        if (text.StartsWith("\""))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : "";
        }
        var space = text.IndexOfAny(new[] { ' ', '\t' });
        return space < 0 ? text : text[..space];
    }

    private Dictionary<string, string> BuildEnvironment(
        string sandboxTemp, string profile, Dictionary<string, string> requested, bool networkEnabled,
        bool pythonRedirects)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            var value = entry.Value?.ToString();
            if (!string.IsNullOrEmpty(key) && value != null) env[key] = value;
        }
        if (requested != null)
        {
            foreach (var pair in requested)
            {
                if (!string.IsNullOrEmpty(pair.Key) && !pair.Key.Contains('='))
                    env[pair.Key] = pair.Value ?? "";
            }
        }
        var root = Path.GetPathRoot(profile) ?? "C:\\";
        env["USERPROFILE"] = profile;
        env["APPDATA"] = Path.Combine(profile, "AppData", "Roaming");
        env["LOCALAPPDATA"] = Path.Combine(profile, "AppData", "Local");
        env["HOMEDRIVE"] = root.TrimEnd('\\');
        env["HOMEPATH"] = profile.Length > root.Length ? "\\" + profile[root.Length..] : "\\";
        env["TEMP"] = sandboxTemp;
        env["TMP"] = sandboxTemp;
        if (pythonRedirects)
        {
            env["PIP_TARGET"] = sandboxTemp;
            env["PIP_CACHE_DIR"] = Path.Combine(profile, "pip-cache");
            var priorPythonPath = env.TryGetValue("PYTHONPATH", out var pythonPathValue) ? pythonPathValue : "";
            env["PYTHONPATH"] = string.IsNullOrEmpty(priorPythonPath)
                ? sandboxTemp
                : sandboxTemp + ";" + priorPythonPath;
            env["PYTHONUSERBASE"] = sandboxTemp;
            env["PYTHONPYCACHEPREFIX"] = sandboxTemp;
        }
        env["NPM_CONFIG_PREFIX"] = sandboxTemp;
        env["NPM_CONFIG_CACHE"] = sandboxTemp;
        env["GOPATH"] = sandboxTemp;
        env["GOCACHE"] = sandboxTemp;
        env["CARGO_HOME"] = sandboxTemp;
        var nodeDir = Path.Combine(Path.GetDirectoryName(ConfigStore.GetDefaultPath())!, "node");
        if (File.Exists(Path.Combine(nodeDir, "node.exe")))
            env["PATH"] = nodeDir + ";" + (env.TryGetValue("PATH", out var pathValue) ? pathValue : "");
        if (networkEnabled)
        {
            var proxy = $"http://127.0.0.1:{_proxy.Port}";
            env["HTTP_PROXY"] = proxy;
            env["HTTPS_PROXY"] = proxy;
            env["ALL_PROXY"] = proxy;
            env["http_proxy"] = proxy;
            env["https_proxy"] = proxy;
            env["all_proxy"] = proxy;
            env["NO_PROXY"] = "localhost,127.0.0.1";
        }
        else
        {
            foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
                env.Remove(name);
        }
        return env;
    }

    private static IntPtr BuildEnvironmentBlock(Dictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var pair in env)
        {
            if (pair.Key.Length == 0 || pair.Key.Contains('=')) continue;
            sb.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        sb.Append('\0');
        return Marshal.StringToHGlobalUni(sb.ToString());
    }
    private void EnsurePrivateDesktop(SandboxConfig config)
    {
        if (_privateDesktop != IntPtr.Zero) return;
        var name = (config.PrivateWindowStation ?? "").Trim();
        if (name.Length == 0) return;

        var winsta = NativeMethods.OpenWindowStationW(name, false, NativeMethods.WINSTA_ALL_ACCESS);
        if (winsta == IntPtr.Zero)
            throw new SandboxException(
                $"private WindowStation '{name}' is not available; run the elevated provisioner",
                Marshal.GetLastWin32Error());

        var previous = NativeMethods.GetProcessWindowStation();
        IntPtr desktop;
        try
        {
            if (!NativeMethods.SetProcessWindowStation(winsta))
                throw new SandboxException("SetProcessWindowStation(private) failed", Marshal.GetLastWin32Error());
            desktop = NativeMethods.OpenDesktopW("Default", 0, false, NativeMethods.DESKTOP_ALL_ACCESS);
        }
        finally
        {
            NativeMethods.SetProcessWindowStation(previous);
        }
        if (desktop == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            NativeMethods.CloseWindowStation(winsta);
            throw new SandboxException("OpenDesktop(private Default) failed", error);
        }

        try
        {
            PreparePrivateObjectAcl(winsta);
            PreparePrivateObjectAcl(desktop);
            _privateWinsta = winsta;
            _privateDesktop = desktop;
            _privateDesktopPath = name + "\\Default";
        }
        catch
        {
            NativeMethods.CloseDesktop(desktop);
            NativeMethods.CloseWindowStation(winsta);
            throw;
        }
    }

    /// <summary>
    /// Closes the cached private WindowStation/Desktop and forgets them, so the next
    /// app-container launch falls back to the interactive desktop. Idempotent: a call
    /// with nothing cached clears the remaining state and releases no handle.
    /// </summary>
    private void ReleasePrivateDesktop()
    {
        var desktop = _privateDesktop;
        var winsta = _privateWinsta;
        _privateDesktop = IntPtr.Zero;
        _privateWinsta = IntPtr.Zero;
        _privateDesktopPath = "";
        if (desktop != IntPtr.Zero) NativeMethods.CloseDesktop(desktop);
        if (winsta != IntPtr.Zero) NativeMethods.CloseWindowStation(winsta);
    }

    private void PreparePrivateObjectAcl(IntPtr handle)
    {
        var getRc = NativeMethods.GetSecurityInfo(
            handle, NativeMethods.SE_WINDOW_OBJECT, NativeMethods.DACL_SECURITY_INFORMATION,
            out _, out _, out var oldDacl, out _, out var securityDescriptor);
        if (getRc != 0)
            throw new SandboxException("GetSecurityInfo(private object) failed", (int)getRc);

        var entry = new NativeMethods.ExplicitAccess
        {
            grfAccessPermissions = NativeMethods.GENERIC_ALL,
            grfAccessMode = NativeMethods.GRANT_ACCESS,
            grfInheritance = NativeMethods.NO_INHERITANCE,
            Trustee = new NativeMethods.Trustee
            {
                TrusteeForm = NativeMethods.TRUSTEE_IS_SID,
                TrusteeType = NativeMethods.TRUSTEE_IS_UNKNOWN,
                ptstrName = _appContainerSid,
            },
        };
        var rc = NativeMethods.SetEntriesInAclW(1, new[] { entry }, oldDacl, out var dacl);
        if (rc != 0)
            throw new SandboxException("SetEntriesInAcl(private object) failed", (int)rc);
        try
        {
            var setRc = NativeMethods.SetSecurityInfo(
                handle, NativeMethods.SE_WINDOW_OBJECT, NativeMethods.DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero);
            if (setRc != 0)
                throw new SandboxException("SetSecurityInfo(private object) failed", (int)setRc);
        }
        finally
        {
            NativeMethods.LocalFree(dacl);
            if (securityDescriptor != IntPtr.Zero) NativeMethods.LocalFree(securityDescriptor);
        }
    }
    private static async Task<string> ReadPipeAsync(IntPtr readHandle)
    {
        if (readHandle == IntPtr.Zero) return "";
        using var stream = new FileStream(new SafeFileHandle(readHandle, ownsHandle: true), FileAccess.Read,
            4096, isAsync: false);
        var buffer = new byte[8192];
        using var output = new MemoryStream();
        var truncated = false;
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length < MaxOutputBytes)
            {
                var remaining = (int)(MaxOutputBytes - output.Length);
                output.Write(buffer, 0, Math.Min(read, remaining));
            }
            else
            {
                truncated = true;
            }
        }
        var text = DecodeOutput(output.ToArray());
        return truncated ? text + "\n...[truncated]" : text;
    }

    private static string DecodeOutput(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length >= 2 && (bytes[0] == 0xFF && bytes[1] == 0xFE || LooksLikeUtf16Le(bytes)))
        {
            var utf16 = Encoding.Unicode.GetString(bytes);
            return utf16.TrimStart('\uFEFF');
        }
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
            {
                var candidate = encoding.GetString(bytes).TrimStart('\uFEFF');
                if (!candidate.Contains('\0')) return candidate;
            }
        }
        try
        {
            var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return utf8.TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            try
            {
                var chars = new char[bytes.Length * 2 + 2];
                var count = NativeMethods.MultiByteToWideChar(
                    NativeMethods.GetOEMCP(), 0, bytes, bytes.Length, chars, chars.Length);
                return count > 0 ? new string(chars, 0, count) : Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    private static bool LooksLikeUtf16Le(byte[] bytes)
    {
        if (bytes.Length < 4 || (bytes.Length & 1) != 0) return false;
        var zerosAtOdd = 0;
        var zerosAtEven = 0;
        for (var i = 0; i < bytes.Length; i += 2)
        {
            if (bytes[i] == 0) zerosAtEven++;
            if (bytes[i + 1] == 0) zerosAtOdd++;
        }
        return zerosAtOdd > bytes.Length / 8 && zerosAtOdd > zerosAtEven * 2;
    }

    private static string WaitForOutput(Task<string> task)
    {
        if (!task.Wait(5000)) return "[output timeout]";
        return task.Result;
    }

    private static void CloseHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero) NativeMethods.CloseHandle(handle);
    }

    private static string GetSidString(IntPtr sid)
    {
        if (!NativeMethods.ConvertSidToStringSid(sid, out var text) || text == IntPtr.Zero)
            throw new SandboxException("ConvertSidToStringSid failed", Marshal.GetLastWin32Error());
        try { return Marshal.PtrToStringUni(text) ?? ""; }
        finally { NativeMethods.LocalFree(text); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_loopbackAdded)
        {
            try
            {
                var cni = Path.Combine(Environment.SystemDirectory, "CheckNetIsolation.exe");
                var psi = new ProcessStartInfo(cni)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("LoopbackExempt");
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add("-n=" + _appContainerName);
                using var process = Process.Start(psi);
                process?.WaitForExit(3000);
            }
            catch { }
        }
        _proxy?.Dispose();
        if (_privateDesktop != IntPtr.Zero) NativeMethods.CloseDesktop(_privateDesktop);
        if (_privateWinsta != IntPtr.Zero) NativeMethods.CloseWindowStation(_privateWinsta);
        try { NativeMethods.DeleteAppContainerProfile(_appContainerName); } catch { }
        if (_internetClientSid != IntPtr.Zero) NativeMethods.LocalFree(_internetClientSid);
        if (_appContainerSid != IntPtr.Zero) NativeMethods.FreeSid(_appContainerSid);
    }
}
