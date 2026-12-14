using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace BotAgent.ArchitectureProbe;

internal static class WorkflowContract
{
    private static readonly string[] Groups = ["Core & Chat (S1-S17)", "Media & Tools (S18-S31)", "Governance & Multi-Platform (S32-S55)"];

    internal static void Verify(string root, Action<string, bool, string?> check)
    {
        var ci = File.ReadAllText(Path.Combine(root, ".github/workflows/ci.yml"));
        var cd = File.ReadAllText(Path.Combine(root, ".github/workflows/cd.yml"));
        var harness = File.ReadAllText(Path.Combine(root, "tests/BotAgent.IntegrationHarness/Program.cs"));
        var expected = File.ReadAllLines(Path.Combine(root, "tests/BotAgent.ArchitectureProbe/scenario-functions.tsv"));
        var projects = Directory.GetFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/obj/") && !path.Contains("/bin/")).ToArray();

        string Inspect(string workflow, string source, string release)
        {
            try
            {
                var ciRoot = Root(workflow);
                var cdRoot = Root(release);
                var jobs = (YamlMappingNode)ciRoot["jobs"];
                var releaseJobs = (YamlMappingNode)cdRoot["jobs"];
                WorkflowSecurityChecks.Verify(ciRoot, cdRoot);
                VerifyJobs(jobs, releaseJobs);
                VerifyScenarios(jobs["integration"], source, expected);
                ProbeCommands.Verify(jobs, projects);
                return "";
            }
            catch (InvalidOperationException error) { return error.Message; }
            catch (Exception error) when (error is YamlDotNet.Core.YamlException or KeyNotFoundException or InvalidCastException)
            { return "workflow_shape"; }
        }

        var failure = Inspect(ci, harness, cd);
        check("CI/CD 结构、安全边界、分片、注册函数与探针执行清单", failure == "", failure == "" ? $"{projects.Length} 工程，{expected.Length} 次注册" : failure);
        if (failure.Length != 0) return;
        void Reject(string label, string before, string after, string reason)
            => check(label, ci.Contains(before) && Inspect(ci.Replace(before, after), harness, cd) == reason, reason);
        void RejectCd(string label, string before, string after, string reason)
            => check(label, cd.Contains(before) && Inspect(ci, harness, cd.Replace(before, after)) == reason, reason);
        check("删除 s4 第二个注册必须拒绝", Inspect(ci, harness.Replace("await Scenario(\"s4\", RunSilencePlaceholderChecksAsync);", ""), cd) == "registrations", null);
        Reject("遗漏真实官方发行验证必须拒绝", "--official-0.1.0", "--no-release", "official_release");
        Reject("同片重复 ID 必须拒绝", "s1,s3,", "s1,s1,s3,", "duplicate_id");
        Reject("跨片重复 ID 必须拒绝", "s18,s19,", "s1,s18,s19,", "duplicate_id");
        Reject("空过滤项必须拒绝", "s1,s3,", "s1,,s3,", "empty_id");
        Reject("只在注释中保留矩阵必须拒绝", "scenarios: \"s1,", "# scenarios: \"s1,", "missing_filter");
        Reject("只在注释中保留探针必须拒绝", "run_dll tests/BotAgent.PipelineEval", "# run_dll tests/BotAgent.PipelineEval", "solo");
        Reject("缺必跑标志必须拒绝", "--default-bundle", "--unused", "parallel");
        Reject("遗漏跨用户回执专项必须拒绝", "\"ReceiptHandoffTests.test_private_receipt_handoff\"", "", "python");
        Reject("不提交探针执行必须拒绝", "for u in units]", "for u in []]", "dispatch");
        Reject("Web 作业遗漏独立类型检查必须拒绝", "run: npm run typecheck", "run: npm run test:unit", "web");
        Reject("集成并行遗漏清单覆盖校验必须拒绝", "--manifest tests/BotAgent.ArchitectureProbe/scenario-functions.tsv ", "", "harness");
        Reject("集成并行非法并发度必须拒绝", "--workers 2", "--workers 0", "harness");
        Reject("Action 未固定完整 40 位 SHA 必须拒绝", "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", "actions/checkout@v7", "unpinned_action");
        Reject("Checkout 放开 persist-credentials 必须拒绝", "persist-credentials: false", "persist-credentials: true", "checkout_credentials");
        Reject("CI 权限提升为写必须拒绝", "permissions:\n  contents: read", "permissions:\n  contents: write", "ci_permissions");
        Reject("CI 作业超时超出预算必须拒绝", "timeout-minutes: 20", "timeout-minutes: 60", "timeout_budget");
        Reject("NuGet 缓存遗漏 global.json 必须拒绝", "            global.json", "            missing.json", "nuget_cache_key");
        Reject("官方插件夹具缓存遗漏转换器摘要必须拒绝", "hashFiles('tests/fixtures/prepare-official-test-releases.py', 'Directory.Build.props')", "static", "fixture_cache_key");
        RejectCd("CD 发布作业不可断开 verify-ci-gate 依赖", "needs: [verify-ci-gate, build-artifacts]", "needs: [build-artifacts]", "cd_gate");
        RejectCd("CD 无权限构建作业不可提升写权限", "    permissions:\n      contents: read\n      packages: read", "    permissions:\n      contents: write\n      packages: read", "cd_permissions");
        RejectCd("CD 发布作业不可混用 packages 写权限", "    permissions:\n      contents: write", "    permissions:\n      contents: write\n      packages: write", "cd_permissions");
        RejectCd("CD Action 未固定完整 40 位 SHA 必须拒绝", "actions/download-artifact@9000827ccba6bdab643e8b6fd33ac0654aef8333", "actions/download-artifact@v8", "unpinned_action");
    }

    private static YamlMappingNode Root(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        return (YamlMappingNode)stream.Documents.Single().RootNode;
    }

    internal static string Value(YamlNode node) => ((YamlScalarNode)node).Value ?? "";
    internal static bool Has(YamlNode node, string key) => ((YamlMappingNode)node).Children.ContainsKey(key);
    internal static void Require(bool valid, string reason)
    {
        if (!valid) throw new InvalidOperationException(reason);
    }

    internal static YamlNode[] Rows(YamlNode node) => ((YamlSequenceNode)node).Children.ToArray();

    internal static YamlNode Step(YamlNode job, string name)
    {
        var step = Rows(job["steps"]).Single(item => Value(item["name"]) == name);
        Require(!Has(step, "if") && !Has(step, "continue-on-error") && Has(step, "run") && !Has(step, "uses"), "disabled_step");
        return step;
    }

    private static void VerifyJobs(YamlMappingNode jobs, YamlMappingNode release)
    {
        var names = new Dictionary<string, string>
        {
            ["verify"] = "Build and synthetic probes", ["official-windows-recovery"] = "Official delivery recovery on Windows",
            ["web"] = "Web build and browser tests", ["e2e"] = "Browser end-to-end (${{ matrix.browser }})",
            ["e2e-webkit-shard"] = "Browser end-to-end (webkit shard ${{ matrix.shard }}/3)",
            ["e2e-webkit"] = "Browser end-to-end (webkit)", ["integration"] = "Synthetic integration test (${{ matrix.name }})"
        };
        Require(jobs.Children.Count == names.Count, "job_count");
        foreach (var (key, name) in names)
        {
            var job = jobs[key];
            Require(Value(job["name"]) == name && !Has(job, "continue-on-error") && (key == "e2e-webkit" || !Has(job, "if")), key);
            Require(Has(job, "strategy") == name.Contains("matrix."), "strategy");
            if (Has(job, "strategy"))
                Require(Value(job["strategy"]["fail-fast"]) == "false" && ((YamlMappingNode)job["strategy"]["matrix"]).Children.Count == 1, "matrix");
        }
        Require(Rows(jobs["e2e"]["strategy"]["matrix"]["include"]).Select(row => Value(row["browser"]) + ":" + Value(row["shards"]))
            .SequenceEqual(["chromium:2", "firefox:2", "chromium-rate-limit:1"]), "browsers");
        Require(Rows(jobs["e2e-webkit-shard"]["strategy"]["matrix"]["shard"]).Select(Value).SequenceEqual(["1", "2", "3"]), "webkit");
        Require(Value(jobs["e2e-webkit"]["needs"]) == "e2e-webkit-shard" && Value(jobs["e2e-webkit"]["if"]) == "always()"
            && Value(Step(jobs["e2e-webkit"], "Verify all webkit shards passed")["run"]).Trim() == "set -euo pipefail\ntest \"${{ needs.e2e-webkit-shard.result }}\" = \"success\"", "webkit_gate");
        var web = jobs["web"];
        Require(Value(Step(web, "Typecheck")["run"]).Trim() == "npm run typecheck"
            && Value(Step(web, "Unit and component tests")["run"]).Trim() == "npm run test:unit"
            && Value(Step(web, "Build static assets")["run"]).Trim() == "npm run build:bundle"
            && Value(Step(jobs["e2e"], "Build static assets")["run"]).Trim() == "npm run build:bundle"
            && Value(Step(jobs["e2e-webkit-shard"], "Build static assets")["run"]).Trim() == "npm run build:bundle", "web");
        var official = Value(Step(jobs["verify"], "Verify official 0.1.0 archives with the current host")["run"]).TrimEnd().Split('\n');
        Require(official.Contains("REV=b29902bb7572c3c8d7d9c1e267876857e2937317")
            && official[^2] == "python3 tests/fixtures/official_010.py \"$MARKET/plugins\" \"$RUNNER_TEMP/official-0.1.0\""
            && official[^1] == "dotnet tests/BotAgent.PluginMarketProbe/bin/Release/net10.0/BotAgent.PluginMarketProbe.dll --official-0.1.0 \"$RUNNER_TEMP/official-0.1.0\"", "official_release");
        var gate = release["verify-ci-gate"];
        var steps = Rows(gate["steps"]);
        Require(steps.Length == 5 && Value(Step(gate, "Validate CD inputs")["run"]).Contains("python3 build/cd_policy.py >> \"$GITHUB_OUTPUT\"")
            && Value(steps[1]["id"]) == "policy" && Value(gate["outputs"]["mode"]) == "${{ steps.policy.outputs.mode }}"
            && Value(gate["outputs"]["ci_run_id"]) == "${{ steps.ci_wait.outputs.ci_run_id }}"
            && Value(gate["outputs"]["ci_run_attempt"]) == "${{ steps.ci_wait.outputs.ci_run_attempt }}", "cd_gate");
        var wait = steps[^1];
        var build = release["build-artifacts"];
        var publishRelease = release["publish-release"];
        var publishGhcr = release["publish-ghcr"];
        Require(!Has(gate, "if") && !Has(gate, "continue-on-error") && !Has(wait, "continue-on-error")
            && Value(wait["id"]) == "ci_wait"
            && Value(wait["if"]) == "${{ !(github.event_name == 'workflow_dispatch' && inputs.action == 'rollback') }}"
            && Value(wait["shell"]) == "bash" && Value(wait["run"]).StartsWith("set -euo pipefail\npython3 - <<'PY'\n", StringComparison.Ordinal)
            && Value(wait["run"]).Split('\n').Contains("        if len(passed) == len(jobs) and expected_jobs.issubset(passed):")
            && !Has(build, "environment")
            && Value(build["if"]) == "${{ !(github.event_name == 'workflow_dispatch' && inputs.action == 'rollback') }}"
            && Value(Step(build, "Validate CD inputs")["run"]).Contains("python3 build/cd_policy.py >> \"$GITHUB_OUTPUT\"")
            && Rows(publishRelease["needs"]).Select(Value).SequenceEqual(["verify-ci-gate", "build-artifacts"])
            && Rows(publishGhcr["needs"]).Select(Value).SequenceEqual(["verify-ci-gate", "build-artifacts"])
            && Rows(release["deploy-production"]["needs"]).Select(Value).SequenceEqual(["verify-ci-gate", "build-artifacts", "publish-release", "publish-ghcr"]), "cd_gate");
    }

    private static void VerifyScenarios(YamlNode job, string source, string[] expected)
    {
        var file = SourceFile.FromText("Program.cs", source);
        var calls = Regex.Matches(file.NoComments, "(?m)^[ \\t]*await Scenario\\(\"(s[0-9]+)\", (\\w+)\\);[ \\t]*\\r?$")
            .Where(match => file.CodeOnly.AsSpan(match.Index, match.Length).TrimStart().StartsWith("await Scenario("))
            .Select(match => match.Groups[1].Value + "\t" + match.Groups[2].Value).ToArray();
        Require(calls.Length >= 101 && calls.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal))
            && calls.Length == Regex.Matches(file.CodeOnly, @"\bawait\s+Scenario\s*\(").Count, "registrations");
        var all = new HashSet<string>(StringComparer.Ordinal);
        var groups = Rows(job["strategy"]["matrix"]["include"]);
        Require(groups.Select(group => Value(group["name"])).SequenceEqual(Groups), "groups");
        foreach (var group in groups)
        {
            Require(Has(group, "scenarios"), "missing_filter");
            foreach (var id in Value(group["scenarios"]).Split(','))
            {
                Require(!string.IsNullOrWhiteSpace(id), "empty_id");
                Require(all.Add(id), "duplicate_id");
            }
        }
        var planned = all.SelectMany(id => expected.Where(row => row.StartsWith(id + "\t", StringComparison.Ordinal)));
        Require(all.SetEquals(calls.Select(row => row.Split('\t')[0])) && planned.Order().SequenceEqual(calls.Order()), "coverage");
        var step = Step(job, "Run synthetic integration suite");
        Require(Value(step["env"]["BOTAGENT_IT_ONLY"]) == "${{ matrix.scenarios }}"
            && Value(step["env"]["BOTAGENT_IT_GROUP"]) == "${{ matrix.name }}"
            && Value(step["env"]["BOTAGENT_HEADLESS_DLL"]) == "${{ github.workspace }}/src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll"
            && Value(step["run"]).Trim() == "python3 tests/BotAgent.IntegrationHarness/run_parallel.py --harness-dll tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll --manifest tests/BotAgent.ArchitectureProbe/scenario-functions.tsv --weights tests/BotAgent.IntegrationHarness/scenario-weights.json --workers 2 --step-summary \"$GITHUB_STEP_SUMMARY\"", "harness");
    }
}
