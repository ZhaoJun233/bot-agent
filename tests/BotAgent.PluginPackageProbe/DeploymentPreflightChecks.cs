using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using BotAgent.Adapters.Plugins;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Plugins;

internal static class DeploymentPreflightChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var shell = Environment.GetEnvironmentVariable("BOTAGENT_TEST_SH") ?? "/bin/sh";
        if (!File.Exists(shell)) throw new InvalidOperationException("Set BOTAGENT_TEST_SH to a POSIX sh interpreter.");
        var plan = typeof(PluginPackageService).Assembly.GetType("BotAgent.Adapters.Panel.PanelDeploymentPlan")!;
        var helper = plan.GetMethod("HelperScript", BindingFlags.NonPublic | BindingFlags.Static)!;
        var currentImage = "sha256:" + new string('a', 64);
        var candidateImage = "sha256:" + new string('b', 64);
        var currentAssembly = typeof(PluginPackageService).Assembly.Location;
        var root = Path.Combine(Path.GetTempPath(), "deploy-preflight-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var scenario in new[] { "deploy", "rollback", "incompatible", "build-failure", "copy-failure",
                "stop-failure", "source-changed", "restore-failure", "backup-failure", "tag-failure", "compose-failure",
                "wrong-owner", "changed-config", "changed-protected", "missing-network" })
            {
                var work = Path.Combine(root, scenario);
                var packages = Path.Combine(work, "plugins");
                var directory = Path.Combine(packages, "test.deployment");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "installed.json");
                var manifest = new PluginPackageManifest("test.deployment", "1.0.0", "probe.dll", "SyntheticPlugin",
                    new string('a', 64), "https://example.com/plugin.zip");
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new InstalledPluginPackage(manifest.Id, Active: manifest)));
                await new PluginPackageService(packages, new FakeHttp()).StageUninstallAsync(manifest.Id);
                var original = File.ReadAllBytes(path);
                var candidate = scenario is "incompatible" or "restore-failure" ? typeof(IBotPlugin).Assembly.Location : currentAssembly;
                var target = DeploymentTopology.Read(_ => null);
                if (scenario is "rollback" or "wrong-owner") target = target with { HostDir = "/srv/fixture's stack",
                    Project = "fixture", Service = "worker", AppContainer = "fixture-worker", NapcatContainer = "fixture-protected", ImageRepository = "fixture/image" };
                var config = JsonSerializer.Serialize(new { name = target.Project, services = new Dictionary<string, object> {
                    [target.Service] = new { container_name = target.AppContainer, image = target.ImageRepository + ":latest" } } }) + "\n";
                var digest = (string)plan.GetMethod("VerifyCompose", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [target, config])!;
                check(digest == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(config))), scenario + " binds rendered configuration");
                var script = (string)helper.Invoke(null, [target, scenario != "rollback", candidateImage, currentImage, "/data/data/plugins", digest])!;
                // Only relocate the helper's deployment workspace; execute the real generated control flow.
                script = script.Replace("work=" + Quote(target.HostDir), "work=" + Quote(work.Replace('\\', '/')));
                var file = Path.Combine(work, "helper.sh");
                await File.WriteAllTextAsync(file, MockDocker.Replace("\r\n", "\n") + "\n" + script.Replace("\r\n", "\n"));
                var start = new ProcessStartInfo(shell)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                if (OperatingSystem.IsWindows())
                    start.Environment["PATH"] = Path.GetDirectoryName(Path.GetFullPath(shell))
                        + Path.PathSeparator + start.Environment["PATH"];
                start.ArgumentList.Add(file);
                start.Environment["TEST_SCENARIO"] = scenario;
                start.Environment["TEST_CONFIG"] = config.TrimEnd('\n');
                start.Environment["TEST_OWNER"] = $"/{target.AppContainer} {target.Project} {target.Service}";
                start.Environment["TEST_REPO"] = target.ImageRepository;
                start.Environment["TEST_CURRENT_IMAGE"] = currentImage;
                start.Environment["TEST_CANDIDATE_IMAGE"] = candidateImage;
                start.Environment["TEST_CANDIDATE"] = candidate;
                start.Environment["TEST_CURRENT_ASSEMBLY"] = currentAssembly;
                start.Environment["TEST_PLUGIN_ROOT"] = packages;
                start.Environment["BOTAGENT_DATA_DIR"] = Path.Combine(work, "forbidden-runtime");
                using var process = Process.Start(start)!;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                try { await process.WaitForExitAsync(timeout.Token); }
                catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
                await stdout;
                var error = await stderr;
                var expected = scenario switch
                {
                    "deploy" or "rollback" => 0, "incompatible" => 3, "source-changed" or "wrong-owner" or "changed-config" => 4,
                    "changed-protected" => 1,
                    "restore-failure" => 70, _ => 41
                };
                var diagnostic = process.ExitCode == expected ? "" : File.ReadAllText(Path.Combine(work, "deploy.last.log"));
                check(process.ExitCode == expected, $"{scenario} exit={process.ExitCode}, expected={expected}; {error}; {diagnostic}");
                var calls = File.ReadAllLines(Path.Combine(work, "calls.log"));
                bool Called(string prefix) => calls.Any(line => line.StartsWith(prefix, StringComparison.Ordinal));
                var stopped = Array.FindIndex(calls, line => line.StartsWith("stop\t", StringComparison.Ordinal));
                var inspected = Array.FindIndex(calls, line => line.StartsWith("run\t", StringComparison.Ordinal));
                var switched = Array.FindIndex(calls, line => line.StartsWith("compose\t", StringComparison.Ordinal) && line.Contains("\tup\t"));
                check(inspected < 0 || stopped >= 0 && stopped < inspected, scenario + " freezes writer before inspection");
                check(switched < 0 || inspected >= 0 && inspected < switched, scenario + " gates adoption on inspection");
                check(!Called("start\tsynthetic-candidate"), scenario + " never starts extracted candidate");
                if (inspected >= 0)
                    check(calls[inspected].Contains("--entrypoint\tdotnet\t" + currentImage + "\t", StringComparison.Ordinal)
                        && calls[inspected].Contains("--volumes-from\t" + target.AppContainer + ":ro", StringComparison.Ordinal)
                        && calls[inspected].Contains("/candidate.dll,dst=/candidate.dll,readonly\t", StringComparison.Ordinal)
                        && calls[inspected].EndsWith("\t--candidate\t/candidate.dll", StringComparison.Ordinal)
                        && calls[inspected].Contains("--network\tnone\t--read-only", StringComparison.Ordinal),
                        scenario + " uses current reader with isolated read-only mounts");
                if (scenario is "incompatible" or "restore-failure")
                    check(!Called("tag\t") && switched < 0 && Called("start\t" + target.AppContainer),
                        scenario + " refuses before tag changes and attempts original container recovery");
                if (scenario == "compose-failure")
                    check(!Called("start\t"), "failed adoption cannot blindly restart an older reader");
                if (scenario is "deploy" or "rollback")
                {
                    check(Called("tag\t" + candidateImage + "\t" + target.ImageRepository + ":latest"), scenario + " publishes inspected immutable image");
                    check(Called("tag\t" + currentImage + "\t" + target.ImageRepository + (scenario == "deploy" ? ":prev" : ":rollback-current")),
                        scenario + " preserves the correct recovery image");
                    check(!Called("start\t"), scenario + " does not start old and new owners together");
                    check(calls[switched].EndsWith("\tup\t-d\t--no-deps\t--no-build\t--pull\tnever\t" + target.Service)
                        && Called("network\tconnect\tfixture-v6\t" + target.AppContainer), scenario + " selects only application and restores both networks");
                }
                if (scenario is "wrong-owner" or "changed-config") check(stopped < 0 && switched < 0, scenario + " refuses before stop");
                if (scenario == "stop-failure") check(!Called("start\t") && inspected < 0, "failed stop never resumes an unconfirmed writer");
                check(!calls.Any(line => line.EndsWith("\t" + target.NapcatContainer) && !line.StartsWith("container\tinspect\t")), scenario + " protected target is inspect-only");
                check(File.ReadAllText(Path.Combine(work, "deploy.last.exit")).Trim() == "EXIT=" + expected,
                    scenario + " persists helper result");
                check(File.ReadAllBytes(path).SequenceEqual(original) && !Directory.Exists(Path.Combine(work, "forbidden-runtime")),
                    scenario + " preserves plugin state without business bootstrap");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    // Function shadowing makes every Docker interaction synthetic, including unexpected commands.
    private const string MockDocker = """
        docker() {
            first=1
            for argument in "$@"; do
                if [ "$first" = 0 ]; then printf '\t' >> "$work/calls.log"; fi
                printf '%s' "$argument" >> "$work/calls.log"
                first=0
            done
            printf '\n' >> "$work/calls.log"
            case "$1" in
                build)
                    [ "$TEST_SCENARIO" != build-failure ] || return 41
                    while [ "$1" != --iidfile ]; do shift; done
                    printf '%s' "$TEST_CANDIDATE_IMAGE" > "$2" ;;
                create) printf 'synthetic-candidate' ;;
                cp)
                    [ "$TEST_SCENARIO" != copy-failure ] || return 41
                    cp "$TEST_CANDIDATE" "$3" ;;
                inspect)
                    if [ "$TEST_SCENARIO" = source-changed ]; then printf 'different-image'
                    else printf '%s' "$TEST_CURRENT_IMAGE"; fi ;;
                container)
                    case "$4" in
                        *RestartCount*) printf '/%s synthetic time ' "$protected"; if [ "$TEST_SCENARIO" = changed-protected ] && [ -f "$work/up" ]; then echo 1; else echo 0; fi ;;
                        *Labels*) if [ "$TEST_SCENARIO" = wrong-owner ]; then echo 'wrong'; else echo "$TEST_OWNER"; fi ;;
                        *Networks*) echo fixture-v4; if [ ! -f "$work/up" ]; then echo fixture-v6; fi ;;
                        *) return 91 ;;
                    esac ;;
                stop) [ "$TEST_SCENARIO" != stop-failure ] || return 41 ;;
                run)
                    for candidate in "$work"/.deploy-preflight.*/candidate.dll; do
                        dotnet "$TEST_CURRENT_ASSEMBLY" --check-plugin-state "$TEST_PLUGIN_ROOT" --candidate "$candidate"
                    done ;;
                tag)
                    if [ "$TEST_SCENARIO" = backup-failure ] && [ "$3" = "$TEST_REPO:prev" ]; then return 41; fi
                    if [ "$TEST_SCENARIO" = tag-failure ] && [ "$2" = "$TEST_CANDIDATE_IMAGE" ]; then return 41; fi ;;
                start) [ "$TEST_SCENARIO" != restore-failure ] || return 41 ;;
                compose)
                    case " $* " in
                        *' config '*) if [ "$TEST_SCENARIO" = changed-config ]; then echo '{}'; else printf '%s\n' "$TEST_CONFIG"; fi ;;
                        *' up '*) [ "$TEST_SCENARIO" != compose-failure ] || return 41; touch "$work/up" ;;
                        *) return 91 ;;
                    esac ;;
                network) [ "$TEST_SCENARIO" != missing-network ] || return 41 ;;
                rm) return 0 ;;
                *) return 91 ;;
            esac
        }
        """;
}
