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

    public static bool IsUncOrDevicePath(string? path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            return true;
        return (isWindowsOverride ?? OperatingSystem.IsWindows())
            && trimmed.StartsWith("//", StringComparison.Ordinal);
    }

    public static bool TryNormalizeLinkTargetPath(string? targetPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(targetPath)) return false;
        var trimmed = targetPath.Trim();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//?/Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if ((trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) || trimmed.StartsWith("//?/", StringComparison.Ordinal))
            && trimmed.Length >= 6 && char.IsLetter(trimmed[4]) && trimmed[5] == ':')
        {
            trimmed = trimmed[4..];
        }

        if (IsUncOrDevicePath(trimmed))
            return false;

        try
        {
            var full = Path.GetFullPath(trimmed);
            if (IsUncOrDevicePath(full))
                return false;
            normalized = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool IsSensitivePath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var rawSegments = fullPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (MatchesSensitiveSegments(rawSegments)) return true;

        var folded = new List<string>(rawSegments.Length);
        var minKeep = rawSegments.Length > 0 && rawSegments[0].Length == 2 && char.IsLetter(rawSegments[0][0]) && rawSegments[0][1] == ':'
            ? 1
            : 0;
        foreach (var raw in rawSegments)
        {
            var seg = raw.Trim();
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..")
            {
                if (folded.Count > minKeep) folded.RemoveAt(folded.Count - 1);
                continue;
            }
            folded.Add(seg);
        }

        return MatchesSensitiveSegments(folded);
    }

    private static bool MatchesSensitiveSegments(IReadOnlyList<string> segments)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (IsSensitiveDirectoryName(seg)) return true;
            if (i + 1 < segments.Count && string.Equals(seg, "ops", StringComparison.OrdinalIgnoreCase))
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
