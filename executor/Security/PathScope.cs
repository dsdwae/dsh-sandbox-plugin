namespace MCPHub.SandboxExecutor.Security;

/// <summary>
/// Separator-safe path containment check shared by the ACL grant loop and the audit
/// path filter. Callers pass absolute paths; the comparison must not treat a sibling
/// that only shares a string prefix ("C:\work" vs "C:\workshop") as contained.
/// </summary>
internal static class PathScope
{
    public static bool IsSameOrInside(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        if (normalizedRoot.Length == 0) return false;
        if (path.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar) ||
                     normalizedRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
