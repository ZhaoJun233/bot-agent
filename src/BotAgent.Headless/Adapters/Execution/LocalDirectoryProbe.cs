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
        else if (!TryGetFullPath(requestedPath.Trim(), out resolved))
        {
            return Failure(targetId, string.Empty, null, suggested, "invalid_path");
        }

        if (SensitiveDirectoryFilter.IsSensitivePath(resolved))
            return Failure(targetId, string.Empty, null, suggested, "path_forbidden");

        var dirInfo = new DirectoryInfo(resolved);
        if (!dirInfo.Exists)
            return Failure(targetId, resolved, SafeParent(dirInfo), suggested, "directory_not_found");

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
                    || SensitiveDirectoryFilter.IsSensitivePath(sub.FullName)
                    || (extraReject is not null && extraReject(sub.FullName)))
                {
                    continue;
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
            if (!TryGetFullPath(candidate.Trim(), out var full)) return;
            if (SensitiveDirectoryFilter.IsSensitivePath(full)) return;
            if (!IsReadableDirectory(full)) return;
            if (seen.Add(full)) roots.Add(full);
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
                    if (drive.DriveType is DriveType.Fixed or DriveType.Network && drive.IsReady)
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
        return string.IsNullOrWhiteSpace(parent) || SensitiveDirectoryFilter.IsSensitivePath(parent)
            ? null
            : parent;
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
