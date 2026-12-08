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

        string resolved;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            resolved = suggested.Count > 0
                ? suggested[0]
                : (string.IsNullOrWhiteSpace(defaultWorkingRoot) ? Directory.GetCurrentDirectory() : defaultWorkingRoot.Trim());
        }
        else
        {
            var trimmed = requestedPath.Trim();
            if (SensitiveDirectoryFilter.IsUncOrDevicePath(trimmed))
                return Failure(targetId, string.Empty, null, suggested, "path_forbidden");
            if (!TryGetFullPath(trimmed, out resolved))
                return Failure(targetId, string.Empty, null, suggested, "invalid_path");
        }

        if (SensitiveDirectoryFilter.IsUncOrDevicePath(resolved) || SensitiveDirectoryFilter.IsSensitivePath(resolved))
            return Failure(targetId, string.Empty, null, suggested, "path_forbidden");

        if (!TryResolveSafeRealDirectoryPath(resolved, out var realPath, out var forbidden) || realPath is null)
        {
            if (forbidden)
                return Failure(targetId, string.Empty, null, suggested, "path_forbidden");
            return Failure(targetId, string.Empty, null, suggested, "invalid_path");
        }

        var dirInfo = new DirectoryInfo(realPath);
        if (!dirInfo.Exists)
            return Failure(targetId, resolved, SafeParent(new DirectoryInfo(resolved)), suggested, "directory_not_found");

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

                if (IsReparsePointOrLink(sub))
                {
                    if (!TryResolveSafeRealDirectoryPath(sub.FullName, out var realSub, out var forbidden)
                        || forbidden
                        || string.IsNullOrWhiteSpace(realSub)
                        || (extraReject is not null && extraReject(realSub)))
                    {
                        continue;
                    }
                }

                items.Add(new TargetDirectoryEntry(sub.Name, sub.FullName, HasWorkspaceMarker(sub)));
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
            var trimmed = candidate.Trim();
            if (SensitiveDirectoryFilter.IsUncOrDevicePath(trimmed)) return;
            if (!TryGetFullPath(trimmed, out var full)) return;
            if (SensitiveDirectoryFilter.IsUncOrDevicePath(full) || SensitiveDirectoryFilter.IsSensitivePath(full)) return;
            if (!TryResolveSafeRealDirectoryPath(full, out var realPath, out var forbidden) || forbidden || string.IsNullOrWhiteSpace(realPath)) return;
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

    private static bool IsReparsePointOrLink(DirectoryInfo dir)
    {
        try
        {
            if (dir.LinkTarget is not null) return true;
            return dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return true;
        }
    }

    internal static bool TryResolveSafeRealDirectoryPath(string fullPath, out string? realPath, out bool forbidden)
    {
        var hops = 0;
        return TryResolveSafeRealDirectoryPathCore(fullPath, ref hops, out realPath, out forbidden);
    }

    private static bool TryResolveSafeRealDirectoryPathCore(
        string fullPath,
        ref int hops,
        out string? realPath,
        out bool forbidden)
    {
        realPath = null;
        forbidden = false;
        if (SensitiveDirectoryFilter.IsUncOrDevicePath(fullPath) || SensitiveDirectoryFilter.IsSensitivePath(fullPath))
        {
            forbidden = true;
            return false;
        }

        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return false;

            var current = root;
            var relative = Path.GetRelativePath(root, fullPath);
            if (relative == ".")
            {
                realPath = current;
                return true;
            }

            var parentMissing = false;
            foreach (var seg in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == "..")
                {
                    forbidden = true;
                    return false;
                }

                current = Path.Combine(current, seg);
                if (SensitiveDirectoryFilter.IsSensitivePath(current) || SensitiveDirectoryFilter.IsUncOrDevicePath(current))
                {
                    forbidden = true;
                    return false;
                }

                if (parentMissing)
                    continue;

                var dir = new DirectoryInfo(current);
                if (!IsReparsePointOrLink(dir))
                {
                    if (!dir.Exists)
                        parentMissing = true;
                    continue;
                }

                if (++hops > 16)
                {
                    forbidden = true;
                    return false;
                }

                // Resolve one hop and recursively scan normalizedTarget from its root so Linux intermediate symlinks (e.g. hop/.) cannot bypass.
                var target = dir.ResolveLinkTarget(returnFinalTarget: false);
                if (target is null
                    || !SensitiveDirectoryFilter.TryNormalizeLinkTargetPath(target.FullName, out var normalizedTarget)
                    || !TryResolveSafeRealDirectoryPathCore(normalizedTarget, ref hops, out var resolvedTarget, out var targetForbidden)
                    || targetForbidden
                    || string.IsNullOrWhiteSpace(resolvedTarget)
                    || !new DirectoryInfo(resolvedTarget).Exists)
                {
                    forbidden = true;
                    return false;
                }

                current = resolvedTarget;
            }

            if (SensitiveDirectoryFilter.IsUncOrDevicePath(current) || SensitiveDirectoryFilter.IsSensitivePath(current))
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

    private static bool TryGetFullPath(string raw, out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            fullPath = Path.GetFullPath(raw);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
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
