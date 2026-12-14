using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;
using static BotAgent.ArchitectureProbe.WorkflowContract;

namespace BotAgent.ArchitectureProbe;

/// <summary>
/// Supply-chain pinning, least-privilege permissions, timeout budgets, and cache fingerprint invariants
/// across .github/workflows/ci.yml and .github/workflows/cd.yml (Stage D P1-4 / P2-1..P2-3).
/// </summary>
internal static class WorkflowSecurityChecks
{
    private static readonly Regex PinnedAction = new(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+@[0-9a-f]{40}$", RegexOptions.Compiled);

    private static readonly Dictionary<string, int> CiTimeoutCeilings = new()
    {
        ["verify"] = 20,
        ["official-windows-recovery"] = 10,
        ["web"] = 20,
        ["e2e"] = 25,
        ["e2e-webkit-shard"] = 25,
        ["e2e-webkit"] = 5,
        ["integration"] = 20,
    };

    private static readonly Dictionary<string, int> CdTimeoutCeilings = new()
    {
        ["verify-ci-gate"] = 40,
        ["build-artifacts"] = 25,
        ["publish-release"] = 15,
        ["publish-ghcr"] = 15,
        ["deploy-production"] = 20,
    };

    private static readonly Dictionary<string, Dictionary<string, string>> CdJobPermissions = new()
    {
        ["verify-ci-gate"] = new() { ["contents"] = "read", ["actions"] = "read" },
        ["build-artifacts"] = new() { ["contents"] = "read", ["packages"] = "read" },
        ["publish-release"] = new() { ["contents"] = "write" },
        ["publish-ghcr"] = new() { ["contents"] = "read", ["packages"] = "write" },
        ["deploy-production"] = new() { ["contents"] = "read" },
    };

    internal static void Verify(YamlMappingNode ciRoot, YamlMappingNode cdRoot)
    {
        VerifyPermissions(ciRoot, cdRoot);
        VerifyActionsAndBudgets((YamlMappingNode)ciRoot["jobs"], CiTimeoutCeilings, isCi: true);
        VerifyActionsAndBudgets((YamlMappingNode)cdRoot["jobs"], CdTimeoutCeilings, isCi: false);
    }

    private static void VerifyPermissions(YamlMappingNode ciRoot, YamlMappingNode cdRoot)
    {
        Require(Has(ciRoot, "permissions") && SameMap(PermissionsMap(ciRoot["permissions"]), new() { ["contents"] = "read" }), "ci_permissions");
        var ciJobs = (YamlMappingNode)ciRoot["jobs"];
        foreach (var entry in ciJobs.Children)
            Require(!Has(entry.Value, "permissions"), "ci_permissions");

        Require(Has(cdRoot, "permissions") && SameMap(PermissionsMap(cdRoot["permissions"]), new() { ["contents"] = "read" }), "cd_permissions");
        var cdJobs = (YamlMappingNode)cdRoot["jobs"];
        Require(cdJobs.Children.Count == CdJobPermissions.Count, "cd_permissions");
        foreach (var (jobId, expected) in CdJobPermissions)
        {
            var job = cdJobs[jobId];
            Require(Has(job, "permissions") && SameMap(PermissionsMap(job["permissions"]), expected), "cd_permissions");
        }
    }

    private static void VerifyActionsAndBudgets(YamlMappingNode jobs, Dictionary<string, int> ceilings, bool isCi)
    {
        Require(jobs.Children.Count == ceilings.Count, "timeout_budget");
        foreach (var (jobId, maxMinutes) in ceilings)
        {
            var job = jobs[jobId];
            Require(Has(job, "timeout-minutes")
                && int.TryParse(Value(job["timeout-minutes"]), out var minutes)
                && minutes > 0 && minutes <= maxMinutes, "timeout_budget");

            foreach (var step in Rows(job["steps"]))
            {
                if (!Has(step, "uses")) continue;
                var uses = Value(step["uses"]).Trim();
                Require(PinnedAction.IsMatch(uses), "unpinned_action");

                if (uses.StartsWith("actions/checkout@", StringComparison.Ordinal))
                    Require(Has(step, "with") && Has(step["with"], "persist-credentials")
                        && Value(step["with"]["persist-credentials"]) == "false", "checkout_credentials");

                if (uses.StartsWith("actions/setup-dotnet@", StringComparison.Ordinal))
                {
                    Require(Has(step, "with") && Has(step["with"], "cache-dependency-path"), "nuget_cache_key");
                    var depLines = Value(step["with"]["cache-dependency-path"]).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    Require(depLines.Contains("**/*.csproj") && depLines.Contains("Directory.Build.props") && depLines.Contains("global.json"), "nuget_cache_key");
                }

                if (isCi && uses.StartsWith("actions/cache@", StringComparison.Ordinal) && Has(step, "id"))
                {
                    var id = Value(step["id"]);
                    var key = Has(step, "with") && Has(step["with"], "key") ? Value(step["with"]["key"]) : "";
                    if (id == "official-plugins-cache")
                    {
                        Require(key.Contains("${{ runner.os }}-${{ runner.arch }}", StringComparison.Ordinal)
                            && key.Contains("fa646fdaf5c31725c85f22d996f19a2381d09c6c", StringComparison.Ordinal)
                            && key.Contains("hashFiles('tests/fixtures/prepare-official-test-releases.py', 'Directory.Build.props')", StringComparison.Ordinal),
                            "fixture_cache_key");
                    }
                    else if (id == "playwright-cache")
                    {
                        Require(key.Contains("${{ runner.os }}-${{ runner.arch }}", StringComparison.Ordinal)
                            && key.Contains("hashFiles('src/web/package-lock.json')", StringComparison.Ordinal),
                            "fixture_cache_key");
                    }
                }
            }
        }
    }

    private static Dictionary<string, string> PermissionsMap(YamlNode node)
    {
        var map = (YamlMappingNode)node;
        return map.Children.ToDictionary(kv => Value(kv.Key), kv => Value(kv.Value), StringComparer.Ordinal);
    }

    private static bool SameMap(Dictionary<string, string> actual, Dictionary<string, string> expected)
        => actual.Count == expected.Count && expected.All(kv => actual.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
