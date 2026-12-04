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
                item.SkillId, item.Name, item.Description, item.Scope, item.EntryPath, 0));
        }

        if (string.IsNullOrWhiteSpace(cwd) || allowlistedRoots.Count == 0)
        {
            return new WorkspaceDiscoveryResult(skills, null, string.Empty, true, "cwd_not_allowlisted");
        }

        var canonicalCwd = NormalizeDirectoryPath(cwd);
        var matchedRoot = allowlistedRoots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(NormalizeDirectoryPath)
            .FirstOrDefault(root => IsWithinRoot(canonicalCwd, root));

        if (matchedRoot is null)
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

        var skillsRoot = Path.Combine(canonicalCwd, ".agents", "skills");
        if (Directory.Exists(skillsRoot))
        {
            var resolvedRoot = ResolveRealDirectoryPath(skillsRoot);
            if (IsWithinRoot(resolvedRoot, matchedRoot))
            {
                ScanSkillsTree(skillsRoot, matchedRoot, skills, ref totalBytes, ref partial, ref reasonCode);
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
        if (!info.Exists) return (null, string.Empty, false, null);
        var target = TryResolveFinalTarget(info);
        if (target is not null && !IsWithinRoot(NormalizeDirectoryPath(Path.GetDirectoryName(target) ?? string.Empty), canonicalCwd))
        {
            return (null, string.Empty, true, "agents_md_symlink_escape");
        }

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

            var realDir = ResolveRealDirectoryPath(dir);
            if (!IsWithinRoot(realDir, allowlistRoot))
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
                        SkillId: file.Directory?.Name ?? "skill",
                        Name: MessageMarkers.EscapeExternalControlTags(name),
                        Description: MessageMarkers.EscapeExternalControlTags(desc),
                        Scope: "workspace",
                        EntryPath: file.FullName,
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

    private static string ResolveRealDirectoryPath(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);
            var resolved = dir.LinkTarget is not null ? dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName : null;
            return NormalizeDirectoryPath(resolved ?? dir.FullName);
        }
        catch { return NormalizeDirectoryPath(path); }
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
