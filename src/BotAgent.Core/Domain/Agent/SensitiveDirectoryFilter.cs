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

    public static bool IsExtendedOrNtDevicePrefix(string? path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        return trimmed.StartsWith(@"\\?\", StringComparison.Ordinal)
            || trimmed.StartsWith("//?/", StringComparison.Ordinal)
            || (isWindows && trimmed.StartsWith(@"\??\", StringComparison.Ordinal));
    }

    public static bool TrySanitizeRawLinkTarget(string? rawTarget, out string sanitized, bool? isWindowsOverride = null)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawTarget) || HasInvalidPathChars(rawTarget))
            return false;

        var trimmed = rawTarget.Trim();
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("//?/Volume{", StringComparison.OrdinalIgnoreCase)
            || (isWindows && (trimmed.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        if (IsExtendedOrNtDevicePrefix(trimmed, isWindows))
        {
            if (isWindows && trimmed.Length >= 6 && char.IsAsciiLetter(trimmed[4]) && trimmed[5] == ':')
            {
                if (trimmed.Length == 6) trimmed = trimmed[4..] + "\\";
                else if (trimmed[6] is '\\' or '/') trimmed = trimmed[4..];
                else return false;
            }
            else
            {
                return false;
            }
        }

        if (IsUncOrDevicePath(trimmed, isWindows))
            return false;

        if (isWindows && trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':'
            && (trimmed.Length == 2 || (trimmed[2] != '\\' && trimmed[2] != '/')))
        {
            return false;
        }

        sanitized = trimmed;
        return true;
    }

    public static bool TryDecomposeRawPath(
        string? rawPath,
        string basePhysicalDir,
        out string startDir,
        out string[] segments,
        bool? isWindowsOverride = null)
    {
        startDir = string.Empty;
        segments = Array.Empty<string>();
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (!TrySanitizeRawLinkTarget(rawPath, out var clean, isWindows))
            return false;

        var seps = isWindows ? new[] { '\\', '/' } : new[] { '/' };
        if (isWindows)
        {
            if (clean.Length >= 3 && char.IsAsciiLetter(clean[0]) && clean[1] == ':' && (clean[2] == '\\' || clean[2] == '/'))
            {
                startDir = $"{char.ToUpperInvariant(clean[0])}:\\";
                segments = clean[3..].Split(seps, StringSplitOptions.RemoveEmptyEntries);
                return true;
            }

            if (clean[0] == '\\' || clean[0] == '/')
            {
                var baseClean = basePhysicalDir.Trim();
                if (baseClean.Length < 2 || !char.IsAsciiLetter(baseClean[0]) || baseClean[1] != ':')
                    return false;
                startDir = $"{char.ToUpperInvariant(baseClean[0])}:\\";
                segments = clean[1..].Split(seps, StringSplitOptions.RemoveEmptyEntries);
                return true;
            }

            if (string.IsNullOrWhiteSpace(basePhysicalDir))
                return false;
            startDir = TrimTrailingSeparatorsPreservingRoot(basePhysicalDir, isWindows);
            segments = clean.Split(seps, StringSplitOptions.RemoveEmptyEntries);
            return true;
        }

        if (clean[0] == '/')
        {
            startDir = "/";
            segments = clean.Split(seps, StringSplitOptions.RemoveEmptyEntries);
            return true;
        }

        if (string.IsNullOrWhiteSpace(basePhysicalDir))
            return false;
        startDir = TrimTrailingSeparatorsPreservingRoot(basePhysicalDir, isWindows);
        segments = clean.Split(seps, StringSplitOptions.RemoveEmptyEntries);
        return true;
    }

    public static string TrimTrailingSeparatorsPreservingRoot(string path, bool? isWindowsOverride = null)
    {
        var trimmed = path.Trim();
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (isWindows)
        {
            var stripped = trimmed.TrimEnd('\\', '/');
            if (stripped.Length == 2 && char.IsAsciiLetter(stripped[0]) && stripped[1] == ':')
                return stripped + "\\";
            return stripped;
        }
        return trimmed == "/" ? "/" : trimmed.TrimEnd('/');
    }

    public static string StepParent(string physicalPath, bool? isWindowsOverride = null)
    {
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var normalized = TrimTrailingSeparatorsPreservingRoot(physicalPath, isWindows);
        if (isWindows)
        {
            if (normalized.Length == 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
                return normalized;
            var sepIdx = normalized.LastIndexOfAny(['\\', '/']);
            if (sepIdx < 0) return normalized;
            if (sepIdx == 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
                return normalized[..3];
            return normalized[..sepIdx];
        }

        if (normalized == "/") return "/";
        var idx = normalized.LastIndexOf('/');
        return idx <= 0 ? "/" : normalized[..idx];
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
