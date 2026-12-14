using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;
using static BotAgent.ArchitectureProbe.WorkflowContract;

namespace BotAgent.ArchitectureProbe;

internal static class ProbeCommands
{
    private static readonly string[] Solo = ["ArchitectureProbe", "PipelineEval", "ConcurrencyStressProbe", "ChaosFaultProbe"];
    private static readonly Dictionary<string, string[]> Modes = new()
    {
        ["PluginMarketProbe"] = ["--default-bundle", "--d2-delivery-combo", "--d3-d5-acceptance", "--dynamic-configuration"],
        ["ReviewRemediationProbe"] = ["--memory-scheduler"],
        ["PluginPackageProbe"] = ["--deployment-preflight"],
        ["ConfigurationProbe"] = ["--legacy-schema"],
        ["SettingsScopeProbe"] = ["--configuration-startup"]
    };

    private static string Project(string name) => $"tests/BotAgent.{name}/BotAgent.{name}.csproj";
    private static string Dll(string name) => $"dotnet tests/BotAgent.{name}/bin/Release/net10.0/BotAgent.{name}.dll";

    internal static void Verify(YamlNode jobs, string[] projects)
    {
        var verify = jobs["verify"];
        string Bash(string name)
        {
            var step = Step(verify, name);
            var script = Value(step["run"]);
            Require(Value(step["shell"]) == "bash" && script.StartsWith("set -euo pipefail\n", StringComparison.Ordinal), "bash");
            return script;
        }
        var solo = Bash("Architecture, pipeline baseline and stress/fault probes (solo)").TrimEnd().Split('\n');
        Require(solo.Contains("  dotnet \"$dir/bin/Release/net10.0/$name.dll\" \"$@\"")
            && solo.TakeLast(Solo.Length).SequenceEqual(Solo.Select(name => "run_dll " + Project(name))), "solo");
        Require(Bash("Version ownership and host tag consistency").Split('\n')[1] == Dll("ArchitectureProbe") + " --versions", "versions");
        var aot = Bash("Phase E NativeAOT publish & self-check POC (linux-x64)").TrimEnd().Split('\n');
        Require(aot.Contains("dotnet publish tools/BotAgent.ExecutionNode/BotAgent.ExecutionNode.csproj -c Release -r linux-x64 -p:BotAgentEnableNativeAot=true -o \"$OUT\"")
            && aot[^1] == "\"$BIN\" --self-check", "aot");
        var windows = jobs["official-windows-recovery"];
        Require(Value(windows["runs-on"]) == "windows-latest"
            && Value(Step(windows, "Verify bounded exclusive ownership recovery")["run"]) == Dll("OfficialIdentityProbe") + " --windows-recovery-only"
            && Value(Step(windows, "Verify all nine process termination phases")["run"]) == Dll("OfficialIdentityProbe") + " --crash-only", "windows");
        Parallel(Bash("Synthetic probes suite (bounded parallel, 3 workers)"), projects);
    }

    private static void Parallel(string script, string[] projects)
    {
        var lines = script.TrimEnd().Split('\n');
        Require(lines[1] == "python3 - <<'PY'" && lines[^1] == "PY"
            && lines.Contains("    return [\"dotnet\", str(dll), *args]")
            && lines.Contains("    for cmd in cmds:") && lines.Any(line => line.StartsWith("        proc = subprocess.run(cmd, ", StringComparison.Ordinal))
            && lines.Contains("        if proc.returncode != 0:")
            && lines.Contains("with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:")
            && lines.Contains("    futs = [pool.submit(run_unit, u) for u in units]")
            && lines.Contains("        name, rc, dt, out = fut.result()") && lines.Contains("            failed.append((name, rc, dt, out))")
            && lines.Contains("if failed:") && lines[^2] == "    sys.exit(1)", "dispatch");
        var start = Array.IndexOf(lines, "units: list[tuple[str, list[list[str]]]] = [");
        var end = Array.IndexOf(lines, "]");
        Require(start > 0 && end > start, "units");
        var body = string.Concat(lines[(start + 1)..end].Select(line => line.Trim()));
        var units = Regex.Matches(body, "\\(\"(\\w+)\", \\[(.*?)\\]\\),");
        Require(units.Count >= 37 && string.Concat(units.Select(match => match.Value)) == body, "units");
        var names = units.Select(match => match.Groups[1].Value).ToArray();
        Require(names.Count(name => name == "ServerFilesProbe") == 1 && names.Distinct().Count() == names.Length
            && names.Where(name => name != "ServerFilesProbe").Concat(Solo).Append("IntegrationHarness").Select(Project)
                .Order(StringComparer.Ordinal).SequenceEqual(projects.Order(StringComparer.Ordinal)), "project_coverage");
        foreach (Match unit in units)
        {
            var name = unit.Groups[1].Value;
            var commands = unit.Groups[2].Value;
            if (name == "ServerFilesProbe")
            {
                VerifyPython(commands);
                continue;
            }
            var prefix = $"probe_cmd(\"{Project(name)}\"";
            var expected = prefix + (name.StartsWith("Python", StringComparison.Ordinal) ? ", py)" : ")");
            foreach (var mode in Modes.GetValueOrDefault(name, [])) expected += $",{prefix}, \"{mode}\")";
            Require(commands == expected || commands == expected + ",", "parallel");
        }
    }

    private static void VerifyPython(string commands)
    {
        string[] files = ["server_files", "cd_pipeline", "deployment_transition", "compose_topology", "conversation_key_migration", "migrate_env_to_botagent", "official_test_fixtures", "integration_parallel"];
        var expected = files.Select(name => $"[py, \"tests/BotAgent.ServerFilesProbe/test_{name}.py\"],").ToList();
        expected.Insert(3, "[\"sudo\", \"-n\", \"env\", \"-i\", \"PATH=/usr/local/bin:/usr/bin:/bin\", \"HOME=/tmp\","
            + "\"DOCKER_HOST=unix:///tmp/botagent-no-daemon.sock\", \"PYTHONDONTWRITEBYTECODE=1\", py,"
            + "\"tests/BotAgent.ServerFilesProbe/test_deployment_transition.py\", \"TransitionTests.test_full_window_and_verified_rollback\","
            + "\"ReceiptHandoffTests.test_private_receipt_handoff\"],");
        Require(commands == string.Concat(expected), "python");
    }
}
