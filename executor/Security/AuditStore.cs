using System.Text;
using System.Text.Json;
using MCPHub.SandboxExecutor.Config;

namespace MCPHub.SandboxExecutor.Security;

/// <summary>
/// One tool-call audit record. <see cref="At"/> is an ISO-8601 local timestamp;
/// <see cref="Kind"/> is "outside-path" (the command line referenced an absolute path
/// outside the workspace and every extra root) or "blocked-tool" (policy keyword match).
/// </summary>
public sealed record AuditEntry(
    string At,
    string SessionId,
    string ToolName,
    string Command,
    string Kind,
    string[] Paths);

/// <summary>
/// Append-only JSON Lines audit trail plus a small in-memory ring served over the pipe.
/// The file lives under <c>%UserProfile%\.dsh\sandbox\audit</c>, a directory that is
/// never granted to the AppContainer SID, so a confined process cannot rewrite the
/// trail of its own tool calls. Every write is guarded: an audit failure must never
/// fail the request that produced it.
/// </summary>
public sealed class AuditStore
{
    private const int RingCapacity = 200;
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private const string FileName = "audit.jsonl";
    // A tool call can carry a whole script. The ledger is a record of intent, not
    // a command archive, so keep enough to recognise the call and no more.
    private const int MaxCommandChars = 500;

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new();

    private readonly object _sync = new();
    private readonly AuditEntry[] _ring = new AuditEntry[RingCapacity];
    private readonly string _directory;
    private readonly string _path;
    private int _next;
    private int _count;
    private bool _writeFailureLogged;

    public AuditStore(string? filePath = null)
    {
        _path = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultPath()
            : Path.GetFullPath(filePath);
        _directory = Path.GetDirectoryName(_path) ?? Environment.CurrentDirectory;
        try
        {
            Directory.CreateDirectory(_directory);
        }
        catch (Exception ex)
        {
            // Record() retries the directory before every append; never block startup.
            Console.Error.WriteLine($"[audit] cannot create audit directory: {ex.Message}");
        }
    }

    /// <summary>Absolute path of the JSON Lines file (also used in startup logging).</summary>
    public string FilePath => _path;

    public static string GetDefaultPath()
    {
        // Same DSH home resolution as the config file, so the trail always sits beside
        // the sandbox runtime directory the runner already knows about.
        var sandboxDirectory = Path.GetDirectoryName(ConfigStore.GetDefaultPath()) ?? Environment.CurrentDirectory;
        return Path.Combine(sandboxDirectory, "audit", FileName);
    }

    public void Record(string sessionId, string toolName, string command, string kind, IEnumerable<string>? paths)
    {
        var entry = new AuditEntry(
            DateTimeOffset.Now.ToString("o"),
            sessionId ?? "",
            toolName ?? "",
            Clip(command),
            kind,
            (paths ?? Array.Empty<string>()).ToArray());
        lock (_sync)
        {
            _ring[_next] = entry;
            _next = (_next + 1) % RingCapacity;
            if (_count < RingCapacity) _count++;
            try
            {
                Append(entry);
                _writeFailureLogged = false;
            }
            catch (Exception ex)
            {
                // Log the first failure only, so a full disk cannot flood stderr.
                if (!_writeFailureLogged)
                {
                    _writeFailureLogged = true;
                    Console.Error.WriteLine($"[audit] write skipped: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Latest entries, newest first. Never returns more than the ring holds.</summary>
    public IReadOnlyList<AuditEntry> Recent(int limit)
    {
        if (limit <= 0) return Array.Empty<AuditEntry>();
        lock (_sync)
        {
            var take = Math.Min(limit, _count);
            var result = new AuditEntry[take];
            for (var i = 0; i < take; i++)
                result[i] = _ring[(_next - 1 - i + RingCapacity) % RingCapacity];
            return result;
        }
    }

    /// <summary>Drops the in-memory ring and deletes the ledger file(s).</summary>
    public bool Clear()
    {
        lock (_sync)
        {
            Array.Clear(_ring, 0, _ring.Length);
            _next = 0;
            _count = 0;
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
                var rotated = _path + ".1";
                if (File.Exists(rotated)) File.Delete(rotated);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[audit] clear failed: {ex.Message}");
                return false;
            }
        }
    }

    private static string Clip(string? command)
    {
        var text = command ?? "";
        return text.Length <= MaxCommandChars ? text : text[..MaxCommandChars] + "…";
    }

    private void Append(AuditEntry entry)
    {
        Directory.CreateDirectory(_directory);
        if (File.Exists(_path) && new FileInfo(_path).Length > MaxFileBytes)
            File.Move(_path, _path + ".1", overwrite: true);
        File.AppendAllText(_path, JsonSerializer.Serialize(entry, JsonOptions) + "\n", Utf8NoBom);
    }
}
