using System.Security.Cryptography;
using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Ports;
using BotAgent.Services.Agent;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>
/// Q6 bounded &amp; allowlisted discovery for &lt;cwd&gt;/.agents/skills/**/SKILL.md (metadata only),
/// &lt;cwd&gt;/AGENTS.md (escaped via MessageMarkers), and trusted ISkillProviderContribution items.
/// </summary>
public sealed class SkillDiscoveryAdapter
{
    public const long MaxSingleFileBytes = 1024 * 1024;
    public const long MaxTotalScanBytes = 16L * 1024 * 1024;
    public const int MaxDirectoryDepth = 32;
    public const int MaxEntriesVisited = 8192;

    private readonly Func<IReadOnlyList<SkillContributionItem>> _declaredSkills;

    public SkillDiscoveryAdapter(Func<IReadOnlyList<SkillContributionItem>>? declaredSkills = null)
    {
        _declaredSkills = declaredSkills ?? (() => Array.Empty<SkillContributionItem>());
    }

    public WorkspaceDiscoveryResult Discover(string cwd, IReadOnlyList<string> allowlistedRoots)
    {
        var skills = new List<SkillMetadata>();
        foreach (var item in _declaredSkills())
        {
            skills.Add(new SkillMetadata(
                MessageMarkers.EscapeExternalControlTags(item.SkillId),
                MessageMarkers.EscapeExternalControlTags(item.Name),
                MessageMarkers.EscapeExternalControlTags(item.Description),
                item.Scope,
                MessageMarkers.EscapeExternalControlTags(item.EntryPath),
                0));
        }

        if (string.IsNullOrWhiteSpace(cwd) || allowlistedRoots.Count == 0)
        {
            return new WorkspaceDiscoveryResult(skills, null, string.Empty, true, "cwd_not_allowlisted");
        }

        var canonicalCwd = TryResolveRealDirectoryPath(cwd);
        var matchedRoot = canonicalCwd is null
            ? null
            : allowlistedRoots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(TryResolveRealDirectoryPath)
                .Where(r => r is not null)
                .Cast<string>()
                .FirstOrDefault(root => IsWithinRoot(canonicalCwd, root));

        if (canonicalCwd is null || matchedRoot is null)
        {
            return new WorkspaceDiscoveryResult(skills, null, string.Empty, true, "cwd_not_allowlisted");
        }

        if (!Directory.Exists(canonicalCwd))
        {
            return new WorkspaceDiscoveryResult(skills, null, string.Empty, false, null);
        }

        var partial = false;
        string? reasonCode = null;
        long totalBytes = 0;

        var (agentsMdEscaped, agentsMdHash, agentsPartial, agentsReason) = TryReadAgentsMd(canonicalCwd, ref totalBytes);
        if (agentsPartial)
        {
            partial = true;
            reasonCode ??= agentsReason;
        }

        var dotAgentsDir = new DirectoryInfo(Path.Combine(canonicalCwd, ".agents"));
        var skillsRoot = Path.Combine(canonicalCwd, ".agents", "skills");
        var skillsDir = new DirectoryInfo(skillsRoot);
        if (skillsDir.Exists || dotAgentsDir.LinkTarget is not null || skillsDir.LinkTarget is not null)
        {
            var resolvedRoot = TryResolveRealDirectoryPath(skillsRoot);
            if (resolvedRoot is not null && IsWithinRoot(resolvedRoot, matchedRoot))
            {
                if (Directory.Exists(resolvedRoot))
                {
                    ScanSkillsTree(resolvedRoot, matchedRoot, skills, ref totalBytes, ref partial, ref reasonCode);
                }
            }
            else
            {
                partial = true;
                reasonCode ??= "symlink_outside_allowlist";
            }
        }

        return new WorkspaceDiscoveryResult(skills, agentsMdEscaped, agentsMdHash, partial, reasonCode);
    }

    private static (string? Escaped, string Hash, bool Partial, string? Reason) TryReadAgentsMd(string canonicalCwd, ref long totalBytes)
    {
        var info = new FileInfo(Path.Combine(canonicalCwd, "AGENTS.md"));
        if (!info.Exists && info.LinkTarget is null) return (null, string.Empty, false, null);

        var isLink = info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
        if (isLink)
        {
            var target = TryResolveFinalTarget(info);
            var targetDir = target is null ? null : TryResolveRealDirectoryPath(Path.GetDirectoryName(target) ?? string.Empty);
            if (target is null || targetDir is null || !IsWithinRoot(targetDir, canonicalCwd))
            {
                return (null, string.Empty, true, "agents_md_symlink_escape");
            }
        }

        if (!info.Exists) return (null, string.Empty, false, null);

        try
        {
            if (info.Length > MaxSingleFileBytes)
            {
                return (null, string.Empty, true, "agents_md_size_limit_exceeded");
            }

            var raw = ReadTextBounded(info, (int)MaxSingleFileBytes);
            totalBytes += info.Length;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            var escaped = MessageMarkers.EscapeExternalControlTags(raw);
            return (escaped, hash, false, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, string.Empty, true, "agents_md_io_error");
        }
    }

    private static void ScanSkillsTree(
        string rootDir, string allowlistRoot, List<SkillMetadata> skills,
        ref long totalBytes, ref bool partial, ref string? reasonCode)
    {
        var visitedDirs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));
        var entriesVisited = 0;

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            if (depth > MaxDirectoryDepth)
            {
                partial = true;
                reasonCode ??= "skill_depth_limit";
                continue;
            }

            var realDir = TryResolveRealDirectoryPath(dir);
            if (realDir is null || !IsWithinRoot(realDir, allowlistRoot))
            {
                partial = true;
                reasonCode ??= "symlink_outside_allowlist";
                continue;
            }

            if (!visitedDirs.Add(realDir))
            {
                partial = true;
                reasonCode ??= "symlink_loop_detected";
                continue;
            }

            var di = new DirectoryInfo(dir);
            IEnumerable<FileSystemInfo> children;
            try { children = di.EnumerateFileSystemInfos(); }
            catch { partial = true; reasonCode ??= "skill_io_error"; continue; }

            foreach (var entry in children)
            {
                if (++entriesVisited > MaxEntriesVisited)
                {
                    partial = true;
                    reasonCode ??= "skill_entries_limit";
                    return;
                }

                if (entry is DirectoryInfo subDir)
                {
                    if (subDir.LinkTarget is not null)
                    {
                        var resolvedSub = TryResolveFinalTarget(subDir);
                        if (resolvedSub is null || !IsWithinRoot(NormalizeDirectoryPath(resolvedSub), allowlistRoot))
                        {
                            partial = true;
                            reasonCode ??= "symlink_outside_allowlist";
                            continue;
                        }
                    }
                    queue.Enqueue((subDir.FullName, depth + 1));
                }
                else if (entry is FileInfo file && string.Equals(file.Name, "SKILL.md", StringComparison.OrdinalIgnoreCase))
                {
                    if (file.LinkTarget is not null)
                    {
                        var resolvedFile = TryResolveFinalTarget(file);
                        if (resolvedFile is null || !IsWithinRoot(NormalizeDirectoryPath(Path.GetDirectoryName(resolvedFile) ?? string.Empty), allowlistRoot))
                        {
                            partial = true;
                            reasonCode ??= "symlink_outside_allowlist";
                            continue;
                        }
                    }

                    if (file.Length > MaxSingleFileBytes || totalBytes + file.Length > MaxTotalScanBytes)
                    {
                        partial = true;
                        reasonCode ??= "skill_size_limit_exceeded";
                        continue;
                    }

                    totalBytes += file.Length;
                    var prefix = ReadTextBounded(file, 4096);
                    var (name, desc) = ParseSkillMetadataHeader(file, prefix);
                    skills.Add(new SkillMetadata(
                        SkillId: MessageMarkers.EscapeExternalControlTags(file.Directory?.Name ?? "skill"),
                        Name: MessageMarkers.EscapeExternalControlTags(name),
                        Description: MessageMarkers.EscapeExternalControlTags(desc),
                        Scope: "workspace",
                        EntryPath: MessageMarkers.EscapeExternalControlTags(file.FullName),
                        SizeBytes: file.Length));
                }
            }
        }
    }

    private static (string Name, string Description) ParseSkillMetadataHeader(FileInfo file, string prefix)
    {
        var fallbackName = file.Directory?.Name ?? "skill";
        var name = fallbackName;
        var description = string.Empty;
        var lines = prefix.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inFrontmatter = lines.Length > 0 && lines[0].Trim() == "---";

        for (var i = inFrontmatter ? 1 : 0; i < Math.Min(lines.Length, 40); i++)
        {
            var trimmed = lines[i].Trim();
            if (inFrontmatter && trimmed == "---") break;
            if (trimmed.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
            {
                var val = trimmed[5..].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(val)) name = val;
            }
            else if (trimmed.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
            {
                var val = trimmed[12..].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(val)) description = val;
            }
            else if (string.IsNullOrWhiteSpace(description) && trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                description = trimmed[2..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(description)) description = "Workspace skill";
        if (description.Length > 200) description = description[..200] + "…";
        return (name, description);
    }

    private static string ReadTextBounded(FileInfo file, int maxBytes)
    {
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[Math.Min(maxBytes, (int)Math.Min(file.Length, maxBytes))];
        var total = 0;
        while (total < buf.Length)
        {
            var n = stream.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return Encoding.UTF8.GetString(buf, 0, total);
    }

    private static string? TryResolveFinalTarget(FileSystemInfo info)
    {
        try { return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName; }
        catch { return null; }
    }

    private static string? TryResolveRealDirectoryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var current = root;
            var relative = Path.GetRelativePath(root, full);
            if (relative == ".") return NormalizeDirectoryPath(current);

            foreach (var seg in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == "..") return null;
                current = Path.Combine(current, seg);
                var dir = new DirectoryInfo(current);
                var isLink = dir.LinkTarget is not null || (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint));
                if (isLink)
                {
                    var resolved = dir.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is null) return null;
                    current = resolved.FullName;
                    continue;
                }
                if (!dir.Exists) continue;
            }
            return NormalizeDirectoryPath(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NormalizeDirectoryPath(string path)
        => Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsWithinRoot(string candidate, string root)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(candidate, root, cmp)) return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, cmp);
    }
}
