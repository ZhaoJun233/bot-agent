using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BotAgent.ArchitectureProbe;

internal static class RetiredNaming
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Forbidden = new(@"(?i:QQCHAT_)|\bqqchat\b|(?i:qqchat\.(?:db|log)|env:qqchat_api_key|/(?:opt|host)/qqchat\b|\bqqchat-(?:bot|agent|napcat|deploy|tts|panel)\b|\bqqchat6?-net\b|\bqqchat_default\b|\bqqchat_daily_)|(?<![A-Za-z0-9_])(?i:(?:BOTAGENT_)?(?:DISABLE_PANEL_AUTH|TLS_CERT|TLS_KEY|AGENT_TARGET))(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant);
    private static readonly Regex PrivatePath = new(@"(?:^|/)(?:ops/(?:backups|secrets)/|member_profiles/|(?:conversations|agent-sessions)\.json$|\.env(?:\.(?!example$).*|$))|\.(?:db(?:-wal|-shm)?|log)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static void Check(string root, Action<string, bool, string?> check)
    {
        var evidence = ReadEvidence(root);
        var files = TrackedFiles(root);
        var issues = new List<string>();
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var scanned = 0;
        var matches = 0;
        foreach (var relative in files)
        {
            if (PrivatePath.IsMatch(relative)) throw new InvalidOperationException("naming_scan:private_tracked_input");
            var components = relative.Split('/');
            if (Path.IsPathRooted(relative) || components.Any(x => x is "" or "." or ".."))
                throw new InvalidOperationException("naming_scan:invalid_git_path");
            var path = root;
            foreach (var directory in components[..^1])
            {
                path = Path.Combine(path, directory);
                if (directories.Add(path)) RejectLink(path);
            }
            path = Path.Combine(path, components[^1]);
            RejectLink(path);
            var matched = new List<(int Line, string Text)>();
            var line = 0;
            // New binary files must be classified explicitly: Git's binary heuristic can hide source with one NUL.
            foreach (var text in File.ReadLines(path, Utf8))
            {
                line++;
                if (text.Contains('\0')) throw new InvalidOperationException("naming_scan:nontext_input:" + relative);
                if (Forbidden.IsMatch(text)) matched.Add((line, text.Trim()));
            }
            scanned++;
            if (matched.Count == 0) continue;
            matches += matched.Count;
            seen.Add(relative);
            if (!evidence.TryGetValue(relative, out var expected) || !MatchesEvidence(matched.Select(row => row.Text), expected))
                issues.Add(relative + ":" + string.Join(',', matched.Select(row => row.Line)));
        }
        var stale = evidence.Keys.Except(seen, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        check($"ADR-0017: scanned all {files.Length} Git-tracked files", files.Length != 0 && scanned == files.Length, null);
        check($"ADR-0017: {matches} retired-name evidence lines, zero unapproved uses", issues.Count == 0, string.Join("; ", issues));
        check("ADR-0017: no stale evidence entries", stale.Length == 0, string.Join("; ", stale));
    }

    internal static void SelfTest(Action<string, bool, string?> check)
    {
        const string probe = "QQCHAT_CUSTOM";
        var expected = Digest([probe]);
        check("naming scan: mixed case is not an escape", Forbidden.IsMatch(probe.ToLowerInvariant())
            && Forbidden.IsMatch("QqChAt_custom") && Forbidden.IsMatch("botagent_tls_key"), null);
        check("naming scan: retired key and database cannot become ordinary source", Forbidden.IsMatch(probe)
            && Forbidden.IsMatch("qqchat.db-wal") && !Forbidden.IsMatch("BOTAGENT_QQ_ONEBOT_TOKEN"), null);
        check("naming scan: retired settings cannot reappear with the new prefix", Forbidden.IsMatch("BOTAGENT_TLS_KEY")
            && Forbidden.IsMatch("DISABLE_PANEL_AUTH") && !Forbidden.IsMatch("SYNTHETIC_TLS_KEY_COUNT"), null);
        check("naming scan: retired agent connection settings require exact offline evidence",
            new[] { "QQCHAT_AGENT_HOST", "QQCHAT_AGENT_MODEL", "QQCHAT_AGENT_TIMEOUT", "QQCHAT_AGENT_WORKDIR" }.All(Forbidden.IsMatch)
            && !Forbidden.IsMatch("BOTAGENT_AGENT_SERVER_MODEL"), null);
        check("naming scan: retired deployment directories, identifiers, image tags and networks are forbidden",
            new[] { "/opt/qqchat", "/host/qqchat", "-p qqchat", "qqchat-bot", "qqchat-napcat", "qqchat-agent:prev", "qqchat6-net", "qqchat_default" }.All(Forbidden.IsMatch)
            && !Forbidden.IsMatch("botagent-agent:prev IChatChannelSource QQBot"), null);
        check("naming scan: evidence binds the full line and its multiplicity", MatchesEvidence([probe], expected)
            && !MatchesEvidence([probe, probe], expected) && !MatchesEvidence(["unexpected " + probe], expected), null);
        check("naming scan: private inputs are rejected before opening", PrivatePath.IsMatch("runtime/data/conversations.json")
            && PrivatePath.IsMatch(".env.local") && !PrivatePath.IsMatch(".env.example"), null);
    }

    private static Dictionary<string, string> ReadEvidence(string root)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var probeRoot = Path.Combine(root, "tests", "BotAgent.ArchitectureProbe");
        RejectLink(root);
        RejectLink(Path.Combine(root, "tests"));
        RejectLink(probeRoot);
        var file = Path.Combine(probeRoot, "retired-naming-evidence.tsv");
        RejectLink(file);
        foreach (var line in File.ReadLines(file, Utf8))
        {
            if (line.StartsWith('#')) continue;
            var parts = line.Split('\t');
            if (parts.Length != 3 || !Regex.IsMatch(parts[1], "^[0-9A-F]{64}$") || string.IsNullOrWhiteSpace(parts[2])
                || !entries.TryAdd(parts[0], parts[1])) throw new InvalidOperationException("naming_scan:invalid_evidence_row");
        }
        return entries;
    }

    private static bool MatchesEvidence(IEnumerable<string> lines, string expected) => Digest(lines) == expected;
    private static string Digest(IEnumerable<string> lines) => Convert.ToHexString(SHA256.HashData(
        Utf8.GetBytes(string.Join('\n', lines.Order(StringComparer.Ordinal)))));

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("naming_scan:linked_input");
    }

    private static string[] TrackedFiles(string root)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Utf8 };
        foreach (var arg in new[] { "ls-files", "--cached", "--deduplicate", "-z" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("naming_scan:git_missing");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { process.Kill(true); throw new InvalidOperationException("naming_scan:git_timeout"); }
        Task.WaitAll(output, error);
        if (process.ExitCode != 0 || !output.Result.EndsWith('\0')) throw new InvalidOperationException("naming_scan:git_index_unavailable");
        return output.Result.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
