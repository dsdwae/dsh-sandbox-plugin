using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

internal static class Program
{
    private const uint WinstaAllAccess = 0x000F037F;
    private const uint DesktopAllAccess = 0x000F01FF;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowStationW(string? name, uint flags, uint access, IntPtr sa);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenWindowStationW(string name, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(IntPtr hWinsta);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr devmode,
        uint flags, uint access, IntPtr sa);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenDesktopW(string name, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseWindowStation(IntPtr winsta);

    private static int Main(string[] args)
    {
        var name = args.Length > 0 && !args[0].StartsWith("-") ? args[0] : "MCPHubSandbox";
        var checkOnly = args.Contains("--check");
        var keep = args.Contains("--keep");

        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        var isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);

        Log($"start pid={Environment.ProcessId} station='{name}' keep={keep} check={checkOnly} " +
            $"user='{identity.Name}' elevated={isAdmin}");

        if (!isAdmin && !checkOnly)
        {
            Log("refused: not elevated");
            Console.Error.WriteLine("This provisioner must run elevated (Run as administrator).");
            return 5;
        }

        // The keeper only exists to hold the private WindowStation while screen
        // protection is switched on. When sandbox.json says protection is off,
        // exit without holding anything: the scheduled task re-runs, notices the
        // same thing, and exits again, so nothing stays resident and no window
        // (this binary is WinExe) is rendered.
        if (keep && !ProtectionRequested())
        {
            Log("screen protection is off in sandbox.json; keeper exits without holding a station");
            return 0;
        }

        var winsta = IntPtr.Zero;
        if (checkOnly)
        {
            winsta = OpenWindowStationW(name, false, WinstaAllAccess);
            if (winsta == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                Log($"check: station unavailable (error {err})");
                Console.Error.WriteLine($"private WindowStation '{name}' is not available (error {err})");
                return 2;
            }
            CloseWindowStation(winsta);
            Log("check: station exists");
            Console.WriteLine($"private WindowStation '{name}' exists");
            return 0;
        }

        // A second keeper (or a leftover handle holder) may already own the
        // station. Create fails with ERROR_ACCESS_DENIED in that case; adopting
        // the existing object keeps this process as a valid holder instead of
        // failing the task and leaving the station unprotected-but-gone.
        winsta = CreateWindowStationW(name, 0, WinstaAllAccess, IntPtr.Zero);
        if (winsta == IntPtr.Zero)
        {
            var createError = Marshal.GetLastWin32Error();
            winsta = OpenWindowStationW(name, false, WinstaAllAccess);
            if (winsta == IntPtr.Zero)
            {
                var openError = Marshal.GetLastWin32Error();
                Log($"failed: create error {createError}, open error {openError}");
                Console.Error.WriteLine($"CreateWindowStation('{name}') failed (error {createError}); " +
                                        $"open failed (error {openError})");
                return 2;
            }
            Log($"station already existed (create error {createError}); adopted existing handle");
        }
        else
        {
            Log("created private station");
        }

        var previous = GetProcessWindowStation();
        IntPtr desktop;
        try
        {
            if (!SetProcessWindowStation(winsta))
            {
                var err = Marshal.GetLastWin32Error();
                Log($"failed: SetProcessWindowStation error {err}");
                Console.Error.WriteLine($"SetProcessWindowStation failed (error {err})");
                return 3;
            }
            desktop = OpenDesktopW("Default", 0, false, DesktopAllAccess);
            if (desktop == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                desktop = error == 2
                    ? CreateDesktopW("Default", IntPtr.Zero, IntPtr.Zero, 0, DesktopAllAccess, IntPtr.Zero)
                    : IntPtr.Zero;
                if (desktop != IntPtr.Zero) Log($"created desktop 'Default' (open error {error})");
            }
            else
            {
                Log("opened existing desktop 'Default'");
            }
        }
        finally
        {
            SetProcessWindowStation(previous);
        }

        if (desktop == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            Log($"failed: desktop unavailable (error {err})");
            Console.Error.WriteLine($"Default desktop unavailable (error {err})");
            CloseWindowStation(winsta);
            return 4;
        }

        Log($"ready: station '{name}' + desktop held by pid {Environment.ProcessId}");
        Console.WriteLine($"Created private WindowStation '{name}' with desktop 'Default'.");
        Console.WriteLine("Set in sandbox.json:");
        Console.WriteLine($"  \"PrivateWindowStation\": \"{name}\"");

        if (keep)
        {
            Console.WriteLine();
            Console.WriteLine("  MCPHub Sandbox - Desktop Protection");
            Console.WriteLine("  ==================================");
            Console.WriteLine();
            Console.WriteLine("  This window keeps desktop protection alive.");
            Console.WriteLine("  While it is open, sandboxed commands cannot read your screen");
            Console.WriteLine("  or interact with your desktop.");
            Console.WriteLine();
            Console.WriteLine("  PLEASE DO NOT CLOSE THIS WINDOW.");
            Console.WriteLine();
            Console.WriteLine("  Protection ends the moment this window disappears. Close it");
            Console.WriteLine("  (or switch protection off in the sandbox panel) when you want");
            Console.WriteLine("  screen access back.");
            Console.WriteLine();

            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Log("process exit (station handle released)");
            // Poll the config so switching protection off releases the station
            // promptly instead of leaving an elevated process behind.
            while (!stop.Wait(2_000))
            {
                if (!ProtectionRequested())
                {
                    Log("screen protection turned off; keeper releasing the station");
                    Console.WriteLine("  Screen protection was switched off - releasing the private desktop.");
                    Console.WriteLine("  This window will close now.");
                    break;
                }
            }
            if (stop.IsSet) Log("stopped by Ctrl+C / shutdown signal");
        }

        CloseDesktop(desktop);
        CloseWindowStation(winsta);
        Log("clean shutdown");
        return 0;
    }

    private static readonly object LogLock = new();

    /// <summary>
    /// True when sandbox.json asks for screen protection: sandbox enforced and
    /// desktop interaction still blocked. A missing or unreadable config counts
    /// as "on", matching the executor's own defaults.
    /// </summary>
    private static bool ProtectionRequested()
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var file = Path.Combine(home, ".dsh", "sandbox", "sandbox.json");
            if (!File.Exists(file)) return true;
            using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return true;
            if (root.TryGetProperty("EnforceSandbox", out var enforce) && enforce.ValueKind == JsonValueKind.False) return false;
            if (root.TryGetProperty("AllowDesktopInteraction", out var allow) && allow.ValueKind == JsonValueKind.True) return false;
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Appends one line to %UserProfile%\.dsh\sandbox\logs\keeper.log so a keeper
    /// that exits on its own leaves evidence behind. Logging failures are
    /// ignored: the keeper must never die because its log directory is odd.
    /// </summary>
    private static void Log(string message)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dir = Path.Combine(home, ".dsh", "sandbox", "logs");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "keeper.log");
            var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            lock (LogLock)
            {
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                    File.Move(file, file + ".1", overwrite: true);
                File.AppendAllText(file, $"[{stamp}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never break the keeper.
        }
    }
}
