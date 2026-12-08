namespace BotAgent.Domain.Agent;

/// <summary>
/// Pure security filter blocking invalid path characters and sensitive credential/secret directories
/// when probing workspace root candidates or subdirectories (Q7).
/// </summary>
public static class SensitiveDirectoryFilter
{
    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh",
        ".gnupg",
        ".gpg",
        ".aws",
        ".kube",
        ".azure",
        ".gcloud",
        ".docker",
        ".npm",
        ".pki",
        ".vault-token",
        "secrets",
        "private",
        "credentials",
        "keychain",
        "keychains",
        "System Volume Information",
        "$Recycle.Bin",
    };

    public static bool HasInvalidPathChars(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var invalidChars = Path.GetInvalidPathChars();
        foreach (var ch in path)
        {
            if (ch == '\0' || ch < 0x20 || Array.IndexOf(invalidChars, ch) >= 0)
                return true;
        }
        return false;
    }

    public static bool IsSensitiveDirectoryName(string? name)
        => !string.IsNullOrWhiteSpace(name) && SensitiveNames.Contains(name.Trim());

    public static bool IsSensitivePath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var segments = fullPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (IsSensitiveDirectoryName(seg)) return true;
            if (i + 1 < segments.Length && string.Equals(seg, "ops", StringComparison.OrdinalIgnoreCase))
            {
                var next = segments[i + 1];
                if (string.Equals(next, "secrets", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(next, "backups", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
