namespace BotAgent.Domain.Agent;

/// <summary>
/// Pure security filter blocking invalid path characters and sensitive credential/secret directories
/// when probing workspace root candidates or subdirectories (Q7).
/// </summary>
public static class SensitiveDirectoryFilter
{
    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".gnupg", ".gpg", ".aws", ".kube", ".azure", ".gcloud", ".docker", ".npm", ".pki", ".vault-token",
        "secrets", "private", "credentials", "keychain", "keychains", "System Volume Information", "$Recycle.Bin",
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
        => !string.IsNullOrWhiteSpace(name) && SensitiveNames.Contains(NormalizeSegmentForSensitiveMatch(name));

    public static bool IsUncOrDevicePath(string? path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var s = path.TrimStart();
        if (s.StartsWith("\\\\", StringComparison.Ordinal))
            return true;
        return (isWindowsOverride ?? OperatingSystem.IsWindows())
            && s.Length >= 2 && IsWinSep(s[0]) && IsWinSep(s[1]);
    }

    public static bool IsExtendedOrNtDevicePrefix(string? path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var s = path.TrimStart();
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal) || s.StartsWith("//?/", StringComparison.Ordinal))
            return true;
        return isWindows && s.Length >= 4
            && ((IsWinSep(s[0]) && IsWinSep(s[1]) && s[2] == '?' && IsWinSep(s[3]))
                || (IsWinSep(s[0]) && s[1] == '?' && s[2] == '?' && IsWinSep(s[3])));
    }

    public static bool TrySanitizeRawLinkTarget(string? rawTarget, out string sanitized, bool? isWindowsOverride = null)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawTarget) || HasInvalidPathChars(rawTarget))
            return false;

        var candidate = rawTarget;
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (candidate.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("//?/Volume{", StringComparison.OrdinalIgnoreCase)
            || (isWindows && (candidate.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        if (IsExtendedOrNtDevicePrefix(candidate, isWindows))
        {
            if (isWindows
                && (candidate.StartsWith(@"\\?\", StringComparison.Ordinal) || candidate.StartsWith(@"\??\", StringComparison.Ordinal))
                && candidate.Length >= 6 && char.IsAsciiLetter(candidate[4]) && candidate[5] == ':')
            {
                if (candidate.Length == 6) candidate = candidate[4..] + "\\";
                else if (IsWinSep(candidate[6])) candidate = candidate[4..];
                else return false;
            }
            else
            {
                return false;
            }
        }

        if (IsUncOrDevicePath(candidate, isWindows))
            return false;

        if (isWindows && candidate.Length >= 2 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':'
            && (candidate.Length == 2 || !IsWinSep(candidate[2])))
        {
            return false;
        }

        sanitized = candidate;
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
        string[] rawSegments;
        if (isWindows)
        {
            if (clean.Length >= 3 && char.IsAsciiLetter(clean[0]) && clean[1] == ':' && IsWinSep(clean[2]))
            {
                startDir = $"{char.ToUpperInvariant(clean[0])}:\\";
                rawSegments = clean[3..].Split(seps, StringSplitOptions.RemoveEmptyEntries);
            }
            else if (IsWinSep(clean[0]))
            {
                if (string.IsNullOrEmpty(basePhysicalDir) || basePhysicalDir.Length < 2
                    || !char.IsAsciiLetter(basePhysicalDir[0]) || basePhysicalDir[1] != ':')
                {
                    return false;
                }
                startDir = $"{char.ToUpperInvariant(basePhysicalDir[0])}:\\";
                rawSegments = clean[1..].Split(seps, StringSplitOptions.RemoveEmptyEntries);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(basePhysicalDir))
                    return false;
                startDir = TrimTrailingSeparatorsPreservingRoot(basePhysicalDir, isWindows);
                rawSegments = clean.Split(seps, StringSplitOptions.RemoveEmptyEntries);
            }
        }
        else if (clean[0] == '/')
        {
            startDir = "/";
            rawSegments = clean.Split(seps, StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(basePhysicalDir))
                return false;
            startDir = TrimTrailingSeparatorsPreservingRoot(basePhysicalDir, isWindows);
            rawSegments = clean.Split(seps, StringSplitOptions.RemoveEmptyEntries);
        }

        return TryNormalizeDecomposedSegments(rawSegments, isWindows, out segments);
    }

    public static string TrimTrailingSeparatorsPreservingRoot(string path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (isWindows)
        {
            var stripped = path.TrimEnd('\\', '/');
            if (stripped.Length == 2 && char.IsAsciiLetter(stripped[0]) && stripped[1] == ':')
                return stripped + "\\";
            return stripped;
        }
        var posixStripped = path.TrimEnd('/');
        return posixStripped.Length == 0 && path[0] == '/' ? "/" : posixStripped;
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
            var seg = NormalizeSegmentForSensitiveMatch(raw);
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
            var seg = NormalizeSegmentForSensitiveMatch(segments[i]);
            if (IsSensitiveDirectoryName(seg)) return true;
            if (i + 1 < segments.Count && string.Equals(seg, "ops", StringComparison.OrdinalIgnoreCase))
            {
                var next = NormalizeSegmentForSensitiveMatch(segments[i + 1]);
                if (string.Equals(next, "secrets", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(next, "backups", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsWinSep(char ch) => ch is '\\' or '/';

    private static string NormalizeSegmentForSensitiveMatch(string raw)
    {
        var s = raw.Trim();
        return s is "." or ".." ? s : s.TrimEnd('.', ' ');
    }

    private static bool HasWindowsInvalidSegmentChars(string seg)
    {
        foreach (var ch in seg)
        {
            if (ch < 0x20 || ch is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\' or '/')
                return true;
        }
        return false;
    }

    private static bool TryNormalizeDecomposedSegments(string[] rawSegments, bool isWindows, out string[] normalizedSegments)
    {
        if (!isWindows)
        {
            normalizedSegments = rawSegments;
            return true;
        }

        normalizedSegments = Array.Empty<string>();
        var result = new string[rawSegments.Length];
        for (var i = 0; i < rawSegments.Length; i++)
        {
            var rawSeg = rawSegments[i];
            if (HasWindowsInvalidSegmentChars(rawSeg)) return false;
            if (rawSeg is "." or "..")
            {
                result[i] = rawSeg;
                continue;
            }
            var norm = rawSeg.TrimEnd('.', ' ');
            if (norm.Length == 0) return false;
            result[i] = norm;
        }
        normalizedSegments = result;
        return true;
    }
}
