using System.Security;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>
/// Read-only directory probe for local container target: inspects only directory metadata
/// and direct subdirectories without exposing regular filenames or file contents (Q7).
/// </summary>
internal static class LocalDirectoryProbe
{
    public const int MaxDirectoryEntries = 80;

    public static TargetDirectoryListResult ListDirectories(string targetId, string? defaultWorkingRoot, string? requestedPath)
    {
        var suggested = BuildSuggestedRoots(defaultWorkingRoot);
        if (!string.IsNullOrEmpty(requestedPath) && SensitiveDirectoryFilter.HasInvalidPathChars(requestedPath))
            return Failure(targetId, string.Empty, null, suggested, "invalid_path");

        string rawCandidate;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            rawCandidate = suggested.Count > 0
                ? suggested[0]
                : (string.IsNullOrWhiteSpace(defaultWorkingRoot) ? Directory.GetCurrentDirectory() : defaultWorkingRoot);
        }
        else
        {
            rawCandidate = requestedPath;
        }

        if (SensitiveDirectoryFilter.IsUncOrDevicePath(rawCandidate)
            || SensitiveDirectoryFilter.IsExtendedOrNtDevicePrefix(rawCandidate)
            || SensitiveDirectoryFilter.IsSensitivePath(rawCandidate))
        {
            return Failure(targetId, string.Empty, null, suggested, "path_forbidden");
        }

        if (!TryResolveSafeRealDirectoryPath(rawCandidate, out var realPath, out var forbidden) || realPath is null)
        {
            if (forbidden)
                return Failure(targetId, string.Empty, null, suggested, "path_forbidden");
            return Failure(targetId, string.Empty, null, suggested, "invalid_path");
        }

        var dirInfo = new DirectoryInfo(realPath);
        if (!dirInfo.Exists)
            return Failure(targetId, dirInfo.FullName, SafeParent(dirInfo), suggested, "directory_not_found");

        var entries = ReadDirectSubdirectories(dirInfo);
        return new TargetDirectoryListResult(
            Ok: true,
            TargetId: targetId,
            CurrentPath: dirInfo.FullName,
            ParentPath: SafeParent(dirInfo),
            SuggestedRoots: suggested,
            Directories: entries,
            ErrorCode: null);
    }

    internal static IReadOnlyList<TargetDirectoryEntry> ReadDirectSubdirectories(
        DirectoryInfo dirInfo,
        Func<string, bool>? extraReject = null)
    {
        var items = new List<TargetDirectoryEntry>();
        try
        {
            foreach (var sub in dirInfo.EnumerateDirectories())
            {
                if (SensitiveDirectoryFilter.IsSensitiveDirectoryName(sub.Name)
                    || SensitiveDirectoryFilter.IsUncOrDevicePath(sub.FullName)
                    || SensitiveDirectoryFilter.IsSensitivePath(sub.FullName)
                    || (extraReject is not null && extraReject(sub.FullName)))
                {
                    continue;
                }

                var targetSub = sub;
                if (IsReparsePointOrLink(sub, new FileInfo(sub.FullName)))
                {
                    if (!TryResolveSafeRealDirectoryPath(sub.FullName, out var realSub, out var forbidden)
                        || forbidden
                        || string.IsNullOrWhiteSpace(realSub)
                        || (extraReject is not null && extraReject(realSub)))
                    {
                        continue;
                    }

                    targetSub = new DirectoryInfo(realSub);
                    if (!targetSub.Exists)
                        continue;
                }

                items.Add(new TargetDirectoryEntry(sub.Name, targetSub.FullName, HasWorkspaceMarker(targetSub)));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return items;
        }

        items.Sort(static (a, b) =>
        {
            var markerCmp = b.HasWorkspaceMarker.CompareTo(a.HasWorkspaceMarker);
            return markerCmp != 0 ? markerCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return items.Count > MaxDirectoryEntries
            ? items.GetRange(0, MaxDirectoryEntries)
            : items;
    }

    internal static bool HasWorkspaceMarker(DirectoryInfo sub)
    {
        try
        {
            if (new DirectoryInfo(Path.Combine(sub.FullName, ".git")).Exists) return true;
            if (new FileInfo(Path.Combine(sub.FullName, "AGENTS.md")).Exists) return true;
            if (new FileInfo(Path.Combine(sub.FullName, "package.json")).Exists) return true;
            return sub.EnumerateFiles("*.sln", SearchOption.TopDirectoryOnly).Any()
                || sub.EnumerateFiles("*.slnx", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> BuildSuggestedRoots(string? defaultWorkingRoot)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var roots = new List<string>();

        void TryAdd(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var candidatePath = candidate;
            if (SensitiveDirectoryFilter.IsUncOrDevicePath(candidatePath)
                || SensitiveDirectoryFilter.IsExtendedOrNtDevicePrefix(candidatePath)
                || SensitiveDirectoryFilter.IsSensitivePath(candidatePath))
            {
                return;
            }
            if (!TryResolveSafeRealDirectoryPath(candidatePath, out var realPath, out var forbidden) || forbidden || string.IsNullOrWhiteSpace(realPath)) return;
            if (!IsReadableDirectory(realPath)) return;
            if (seen.Add(realPath)) roots.Add(realPath);
        }

        TryAdd(defaultWorkingRoot);
        TryAdd(Directory.GetCurrentDirectory());

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TryAdd(home);
        if (!string.IsNullOrWhiteSpace(home))
        {
            TryAdd(Path.Combine(home, "workspace"));
            TryAdd(Path.Combine(home, "repos"));
        }
        TryAdd("/workspace");

        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    // Avoid enumerating Network drives to prevent blocking outbound SMB probes.
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                        TryAdd(drive.RootDirectory.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort drive enumeration on Windows hosts.
            }
        }

        return roots;
    }

    private static string? SafeParent(DirectoryInfo dirInfo)
    {
        var parent = dirInfo.Parent?.FullName;
        if (string.IsNullOrWhiteSpace(parent)
            || SensitiveDirectoryFilter.IsUncOrDevicePath(parent)
            || SensitiveDirectoryFilter.IsSensitivePath(parent))
        {
            return null;
        }
        return TryResolveSafeRealDirectoryPath(parent, out var realParent, out var forbidden) && !forbidden
            ? realParent
            : null;
    }

    private static bool IsReparsePointOrLink(DirectoryInfo dir, FileInfo file)
    {
        try
        {
            if (dir.LinkTarget is not null || file.LinkTarget is not null) return true;
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            return file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return true;
        }
    }

    internal static bool TryResolveSafeRealDirectoryPath(string rawPath, out string? realPath, out bool forbidden)
    {
        realPath = null;
        forbidden = false;
        if (string.IsNullOrWhiteSpace(rawPath) || SensitiveDirectoryFilter.HasInvalidPathChars(rawPath))
            return false;

        if (SensitiveDirectoryFilter.IsUncOrDevicePath(rawPath) || SensitiveDirectoryFilter.IsSensitivePath(rawPath))
        {
            forbidden = true;
            return false;
        }

        var hops = 0;
        var basePhysicalDir = string.Empty;
        if (!SensitiveDirectoryFilter.TryDecomposeRawPath(rawPath, string.Empty, out _, out _))
        {
            if (SensitiveDirectoryFilter.IsExtendedOrNtDevicePrefix(rawPath))
            {
                forbidden = true;
                return false;
            }
            if (!TryResolveSafeRealDirectoryPathCore(Directory.GetCurrentDirectory(), string.Empty, false, ref hops, out var realCwd, out var cwdForbidden)
                || cwdForbidden
                || string.IsNullOrWhiteSpace(realCwd))
            {
                forbidden = cwdForbidden;
                return false;
            }
            basePhysicalDir = realCwd;
        }

        return TryResolveSafeRealDirectoryPathCore(rawPath, basePhysicalDir, false, ref hops, out realPath, out forbidden);
    }

    private static bool TryResolveSafeRealDirectoryPathCore(
        string rawPath,
        string basePhysicalDir,
        bool isLinkHop,
        ref int hops,
        out string? realPath,
        out bool forbidden)
    {
        realPath = null;
        forbidden = false;
        if (SensitiveDirectoryFilter.IsSensitivePath(rawPath))
        {
            forbidden = true;
            return false;
        }

        if (!SensitiveDirectoryFilter.TryDecomposeRawPath(rawPath, basePhysicalDir, out var current, out var segments))
        {
            forbidden = isLinkHop
                || SensitiveDirectoryFilter.IsUncOrDevicePath(rawPath)
                || SensitiveDirectoryFilter.IsExtendedOrNtDevicePrefix(rawPath);
            return false;
        }

        if (SensitiveDirectoryFilter.IsUncOrDevicePath(current) || SensitiveDirectoryFilter.IsSensitivePath(current))
        {
            forbidden = true;
            return false;
        }

        try
        {
            var parentMissing = !new DirectoryInfo(current).Exists && !new FileInfo(current).Exists;
            foreach (var seg in segments)
            {
                if (seg == ".")
                {
                    if (!parentMissing && new FileInfo(current).Exists && !new DirectoryInfo(current).Exists)
                    {
                        forbidden = true;
                        return false;
                    }
                    continue;
                }

                if (seg == "..")
                {
                    if (!parentMissing && new FileInfo(current).Exists && !new DirectoryInfo(current).Exists)
                    {
                        forbidden = true;
                        return false;
                    }
                    current = SensitiveDirectoryFilter.StepParent(current);
                    parentMissing = !new DirectoryInfo(current).Exists && !new FileInfo(current).Exists;
                    if (SensitiveDirectoryFilter.IsUncOrDevicePath(current) || SensitiveDirectoryFilter.IsSensitivePath(current))
                    {
                        forbidden = true;
                        return false;
                    }
                    continue;
                }

                if (!parentMissing && new FileInfo(current).Exists && !new DirectoryInfo(current).Exists)
                {
                    forbidden = true;
                    return false;
                }

                var parentDir = current;
                current = Path.Combine(current, seg);
                if (SensitiveDirectoryFilter.IsSensitivePath(current) || SensitiveDirectoryFilter.IsUncOrDevicePath(current))
                {
                    forbidden = true;
                    return false;
                }

                if (parentMissing)
                    continue;

                var dir = new DirectoryInfo(current);
                var file = new FileInfo(current);
                if (!IsReparsePointOrLink(dir, file))
                {
                    if (!dir.Exists && !file.Exists)
                        parentMissing = true;
                    continue;
                }

                if (++hops > 16)
                {
                    forbidden = true;
                    return false;
                }

                // Expand unfolded LinkTarget from physical parent so intermediate symlinks before `..` (e.g. hop/..) cannot fold away.
                var rawTarget = dir.LinkTarget ?? file.LinkTarget;
                if (string.IsNullOrWhiteSpace(rawTarget)
                    || !TryResolveSafeRealDirectoryPathCore(rawTarget, parentDir, true, ref hops, out var resolvedTarget, out var targetForbidden)
                    || targetForbidden
                    || string.IsNullOrWhiteSpace(resolvedTarget)
                    || !new DirectoryInfo(resolvedTarget).Exists)
                {
                    forbidden = true;
                    return false;
                }

                current = resolvedTarget;
                parentMissing = false;
            }

            current = SensitiveDirectoryFilter.TrimTrailingSeparatorsPreservingRoot(current);
            if (SensitiveDirectoryFilter.IsUncOrDevicePath(current) || SensitiveDirectoryFilter.IsSensitivePath(current))
            {
                forbidden = true;
                return false;
            }
            if (!parentMissing && new FileInfo(current).Exists && !new DirectoryInfo(current).Exists)
            {
                forbidden = true;
                return false;
            }

            realPath = current;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            forbidden = true;
            return false;
        }
    }

    private static bool IsReadableDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return false;
            _ = info.EnumerateDirectories().Take(1).Count();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    private static TargetDirectoryListResult Failure(
        string targetId, string currentPath, string? parentPath, IReadOnlyList<string> suggested, string errorCode)
        => new(false, targetId, currentPath, parentPath, suggested, Array.Empty<TargetDirectoryEntry>(), errorCode);
}
