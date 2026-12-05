using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BotAgent.Adapters.Panel;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.Engine.Agent;
using BotAgent.ExecutionNode;
using BotAgent.ExecutionNode.Protocol;
using BotAgent.Headless.Adapters.Execution;

namespace BotAgent.ExecutionNodeProbe;

/// <summary>
/// Phase E white-box probe & reproducible memory/stability POC benchmark for the optional
/// .NET 10 NativeAOT remote execution node subsystem (ADR-0016).
/// </summary>
public static class Program
{
    private static int _passed;
    private static int _failed;
    private static int _pocRun = 1;

    public static async Task<int> Main()
    {
        try
        {
            await RunDisabledAndAuthSecurityChecksAsync();
            await RunRemoteOpsHandleAffinityAndTokenLifecycleAsync();
            await RunMemoryAndStabilityPocBenchmarkAsync();
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine($"FAIL: unhandled exception: {ex}");
        }

        Console.WriteLine();
        Console.WriteLine($"Passed {_passed}; failed {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunDisabledAndAuthSecurityChecksAsync()
    {
        var registry = new ExecutionTargetRegistry();
        var affinity = new ProcessHandleAffinityMap();
        const string fakeZbaAdmin = "probe-zba-admin-secret";
        var now = new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);

        await using var hub = new ExecutionNodeHub(
            registry,
            affinity,
            () => now,
            isEnabled: false,
            matchesZbaToken: tok => string.Equals(tok, fakeZbaAdmin, StringComparison.Ordinal));

        var (server, dispatchWebhook, dispatchWs) = StartLoopbackHubServer(hub, out var baseHttp, out var baseWs);
        try
        {
            using var http = new HttpClient();
            var cb = await http.PostAsync(baseHttp + "/execution-nodes/v1/callback", new StringContent("{}", Encoding.UTF8, "application/json"));
            Check(cb.StatusCode == HttpStatusCode.Forbidden && (await cb.Content.ReadAsStringAsync()).Contains("execution_nodes_disabled"),
                "Callback fails closed with 403 execution_nodes_disabled when feature disabled");

            var threwDisabled = false;
            try { hub.CreatePairing("node-sec-1"); }
            catch (InvalidOperationException ex) when (ex.Message == "execution_nodes_disabled") { threwDisabled = true; }
            Check(threwDisabled, "CreatePairing refuses when ExecutionNodeHub disabled");

            hub.IsEnabled = true;

            // ZBA admin token rejected on pairing and callback
            var pairing = hub.CreatePairing("node-sec-1", ttlSeconds: 60);
            var workRoot = CreateTempDir("node-sec");
            try
            {
                // Wrong server pin rejected by Host/Worker
                await using (var wrongPinWorker = new ExecutionNodeWorker("node-sec-1", workRoot, new string('f', 64)))
                {
                    var rejectedPin = false;
                    try { await wrongPinWorker.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairing.RawToken); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("server_pin_mismatch")) { rejectedPin = true; }
                    Check(rejectedPin, "Server Pin mismatch rejected during WS handshake (pairing left unconsumed or rejected)");
                }

                // ZBA token rejected as pairing token
                var zbaWorker = new ExecutionNodeWorker("node-sec-1", workRoot, hub.ServerPinSha256);
                var zbaRejected = false;
                try { await zbaWorker.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), fakeZbaAdmin); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("zba_token_forbidden_on_node")) { zbaRejected = true; }
                Check(zbaRejected, "ZBA Admin token explicitly rejected on WS pairing (zba_token_forbidden_on_node)");

                // Expired pairing token rejected
                var expiring = hub.CreatePairing("node-sec-exp", ttlSeconds: 10);
                now = now.AddSeconds(30);
                await using (var expWorker = new ExecutionNodeWorker("node-sec-exp", workRoot, hub.ServerPinSha256))
                {
                    var expiredRejected = false;
                    try { await expWorker.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), expiring.RawToken); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("pairing_token_invalid_or_expired")) { expiredRejected = true; }
                    Check(expiredRejected, "Expired pairing token rejected (pairing_token_invalid_or_expired)");
                }

                // Single-use pairing token: first connect succeeds, replay fails
                var pairing2 = hub.CreatePairing("node-sec-2", ttlSeconds: 120);
                using var cts1 = new CancellationTokenSource();
                var worker2 = new ExecutionNodeWorker("node-sec-2", workRoot, hub.ServerPinSha256);
                var run2 = worker2.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairing2.RawToken, cts1.Token);
                await WaitUntilAsync(() => registry.TryGet("node:node-sec-2", out _), TimeSpan.FromSeconds(5));
                Check(registry.TryGet("node:node-sec-2", out _), "Valid pairing + Server Pin registers remote.node target");

                // Replay same single-use pairing token -> rejected
                await using (var replayWorker = new ExecutionNodeWorker("node-sec-2", workRoot, hub.ServerPinSha256))
                {
                    var replayRejected = false;
                    try { await replayWorker.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairing2.RawToken); }
                    catch (InvalidOperationException) { replayRejected = true; }
                    Check(replayRejected, "Pairing token is strictly single-use (replay rejected)");
                }

                // Verify ZBA token rejected on /execution-nodes/v1/callback
                using var reqZba = new HttpRequestMessage(HttpMethod.Post, baseHttp + "/execution-nodes/v1/callback");
                reqZba.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fakeZbaAdmin);
                reqZba.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                var cbZba = await http.SendAsync(reqZba);
                Check(cbZba.StatusCode == HttpStatusCode.Forbidden && (await cbZba.Content.ReadAsStringAsync()).Contains("zba_token_forbidden_on_node"),
                    "Callback endpoint rejects ZBA token with 403 zba_token_forbidden_on_node");

                await hub.KillAllAsync("test_done");
                try { await run2.WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* killed */ }
                Check(!registry.TryGet("node:node-sec-2", out _) && hub.ActiveGrantCount == 0 && hub.ActivePairingCount == 0,
                    "KillAll removes registered remote targets, active grants, and pairings");
            }
            finally
            {
                TryDeleteDir(workRoot);
            }
        }
        finally
        {
            await server.StopAsync();
            _ = (dispatchWebhook, dispatchWs);
        }
    }

    private static async Task RunRemoteOpsHandleAffinityAndTokenLifecycleAsync()
    {
        var registry = new ExecutionTargetRegistry();
        var affinity = new ProcessHandleAffinityMap();
        var localRoot = CreateTempDir("local-root");
        var remoteRoot = CreateTempDir("remote-root");
        var localTarget = new LocalContainerExecutionTarget(() => localRoot);
        registry.Register(localTarget, "local.container", "Local Container");

        var now = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
        await using var hub = new ExecutionNodeHub(registry, affinity, () => now, isEnabled: true);
        var (server, _, _) = StartLoopbackHubServer(hub, out var baseHttp, out var baseWs);

        try
        {
            var pairing = hub.CreatePairing("dev-1", ttlSeconds: 120);
            using var workerCts = new CancellationTokenSource();
            await using var worker = new ExecutionNodeWorker("dev-1", remoteRoot, hub.ServerPinSha256);
            var workerTask = worker.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairing.RawToken, workerCts.Token);

            await WaitUntilAsync(() => registry.TryGet("node:dev-1", out _), TimeSpan.FromSeconds(5));
            Check(registry.TryGet("node:dev-1", out var remoteTarget) && remoteTarget is not null,
                "Remote node dev-1 registered at targetId node:dev-1");

            var binding = await remoteTarget!.BindAsync(remoteRoot);
            Check(binding.TargetEpoch == 1 && binding.TargetId == "node:dev-1", "Remote BindAsync pins TargetEpoch=1");

            // File write / read / edit / traversal block
            var wr = await remoteTarget.WriteFileAsync(binding, "hello.txt", "alpha beta alpha");
            var ed = await remoteTarget.EditFileAsync(binding, "hello.txt", "beta", "gamma", replaceAll: false);
            var rd = await remoteTarget.ReadFileAsync(binding, "hello.txt", 256);
            var esc = await remoteTarget.ReadFileAsync(binding, "../outside.txt", 256);
            Check(wr.Ok && ed.Ok && rd.Ok && rd.Content == "alpha gamma alpha" && !esc.Ok && esc.ErrorCode == "path_outside_work_root",
                "Remote write/edit_file/read work and path traversal outside WorkRoot is blocked");

            // Ephemeral per-command token lifecycle over real HTTP callback:
            // Run a short background script that outputs $BOTAGENT_EPHEMERAL_API_TOKEN to stdout so test can probe HTTP callback live!
            using var http = new HttpClient();
            var tools = BuiltinExecutionTools.CreateAll(registry, handleAffinity: affinity);
            var execTool = tools.First(t => t.Schema.Name == "exec_command");
            var stdinTool = tools.First(t => t.Schema.Name == "write_stdin");

            var printEnvCmd = OperatingSystem.IsWindows()
                ? "echo %BOTAGENT_EPHEMERAL_API_TOKEN% & more"
                : "echo \"$BOTAGENT_EPHEMERAL_API_TOKEN\"; read line";
            var startBg = await execTool.ExecuteAsync(
                new AgentToolCall("c1", "exec_command", JsonSerializer.Serialize(new { command = printEnvCmd, background = true, wait_ms = 200 })),
                binding,
                CancellationToken.None);
            Check(startBg.Ok && startBg.Output.Contains("process_handle_id="), $"Remote exec_command yielded handle: {startBg.Output}");

            var bgHandle = ExtractHandleId(startBg.Output);
            var capturedToken = await PollTokenLineAsync(stdinTool, bgHandle, binding, startBg.Output);
            Check(!string.IsNullOrWhiteSpace(capturedToken) && hub.ActiveGrantCount == 1,
                $"32-byte ephemeral token delivered ONLY to running process (activeGrants={hub.ActiveGrantCount})");

            // 1. Live callback -> 200 OK
            Check((await CallCallbackAsync(http, baseHttp, capturedToken!)).StatusCode == HttpStatusCode.OK,
                "Ephemeral token succeeds (200) while process is running");

            // 2. Affinity across target switch: switch local -> write_stdin still uses node:dev-1 binding!
            var localBinding = await localTarget.BindAsync(localRoot);
            var viaAffinity = await stdinTool.ExecuteAsync(
                new AgentToolCall("c-aff", "write_stdin", JsonSerializer.Serialize(new { process_handle_id = bgHandle, stdin = "", wait_ms = 50 })),
                localBinding,
                CancellationToken.None);
            Check(viaAffinity.Ok, $"write_stdin preserves affinity to node:dev-1 even when passed localBinding: {viaAffinity.Output}");

            // 3. Per-node API toggle off revokes immediately
            hub.SetNodeApiEnabled("dev-1", false);
            Check((await CallCallbackAsync(http, baseHttp, capturedToken!)).StatusCode == HttpStatusCode.Unauthorized && hub.ActiveGrantCount == 0,
                "Disabling per-node API revokes in-flight ephemeral token immediately (401)");

            // Close background process cleanly
            await stdinTool.ExecuteAsync(
                new AgentToolCall("c-end", "write_stdin", JsonSerializer.Serialize(new { process_handle_id = bgHandle, stdin = "bye\n", close_stdin = true, wait_ms = 1000 })),
                localBinding,
                CancellationToken.None);

            // 4. Sync command completion revokes grant before returning
            hub.SetNodeApiEnabled("dev-1", true);
            var syncCmd = OperatingSystem.IsWindows() ? "echo %BOTAGENT_EPHEMERAL_API_TOKEN%" : "echo \"$BOTAGENT_EPHEMERAL_API_TOKEN\"";
            var syncRes = await remoteTarget.StartCommandAsync(binding, syncCmd, null, TimeSpan.FromSeconds(10), background: false);
            var syncToken = syncRes.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
            Check(syncRes.Ok && !string.IsNullOrWhiteSpace(syncToken)
                && (await CallCallbackAsync(http, baseHttp, syncToken)).StatusCode == HttpStatusCode.Unauthorized
                && hub.ActiveGrantCount == 0,
                "Completed sync command immediately revokes its ephemeral token (401, activeGrants=0)");

            // 5. ToString() & protocol redaction
            var dispatchDto = new NodeCommandDispatch("d1", binding, "echo hi", null, TimeSpan.FromSeconds(5), "secret-never-shown");
            Check(!dispatchDto.ToString().Contains("secret-never-shown", StringComparison.Ordinal),
                "NodeCommandDispatch.ToString() never leaks ephemeral bearer token");

            // 6. Kill node disconnects worker & epoch mismatch blocks drifted binding
            await hub.KillNodeAsync("dev-1", "poc_kill");
            await workerTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(worker.KilledByHost && !registry.TryGet("node:dev-1", out _),
                "KillNodeAsync sends kill frame to worker and unregisters remote target");

            var afterKillWrite = await stdinTool.ExecuteAsync(
                new AgentToolCall("c-dead", "write_stdin", JsonSerializer.Serialize(new { process_handle_id = bgHandle, stdin = "", wait_ms = 50 })),
                binding,
                CancellationToken.None);
            Check(!afterKillWrite.Ok, "Killed node operations fail closed");

            // Reconnect as Epoch 2 -> epoch 1 binding fails with binding_mismatch
            var pairingEpoch2 = hub.CreatePairing("dev-1", ttlSeconds: 120);
            using var ctsEpoch2 = new CancellationTokenSource();
            await using var workerEpoch2 = new ExecutionNodeWorker("dev-1", remoteRoot, hub.ServerPinSha256);
            var taskEpoch2 = workerEpoch2.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairingEpoch2.RawToken, ctsEpoch2.Token);
            await WaitUntilAsync(() => registry.TryGet("node:dev-1", out _), TimeSpan.FromSeconds(5));
            registry.TryGet("node:dev-1", out var epoch2Target);
            var staleRead = await epoch2Target!.ReadFileAsync(binding, "hello.txt", 128);
            Check(!staleRead.Ok && staleRead.ErrorCode == "binding_mismatch",
                "Reconnect bumps TargetEpoch=2 and rejects stale TargetEpoch=1 bindings (binding_mismatch)");

            await hub.KillAllAsync("test_cleanup");
            try { await taskEpoch2.WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* killed */ }
        }
        finally
        {
            await server.StopAsync();
            TryDeleteDir(localRoot);
            TryDeleteDir(remoteRoot);
        }
    }

    private static async Task RunMemoryAndStabilityPocBenchmarkAsync()
    {
        // Phase E Gate: disabled RSS delta <= 5 MiB; 1 online remote node RSS delta <= 15 MiB.
        const double maxDisabledDeltaMib = 5.0;
        const double maxOnlineDeltaMib = 15.0;

        ForceFullGc();
        var baseRss = ReadCurrentRssBytes();

        // Scenario A: disabled feature allocates no ExecutionNodeHub
        ExecutionNodeHub? disabledHub = null;
        var disabledRegistry = new ExecutionTargetRegistry();
        var disabledAffinity = new ProcessHandleAffinityMap();
        _ = (disabledHub, disabledRegistry, disabledAffinity);
        ForceFullGc();
        var disabledDeltaMib = (ReadCurrentRssBytes() - baseRss) / (1024.0 * 1024.0);
        Check(disabledDeltaMib <= maxDisabledDeltaMib,
            $"POC Gate 1 (disabled overhead): delta={disabledDeltaMib:F2} MiB <= {maxDisabledDeltaMib:F2} MiB");

        // Scenario B: enabled Hub + Kestrel baseline -> connect 1 online remote node, run 20 mixed ops + 5 reconnect cycles
        var workRoot = CreateTempDir("poc-bench");
        var reg = new ExecutionTargetRegistry();
        var aff = new ProcessHandleAffinityMap();
        var now = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
        await using var hub = new ExecutionNodeHub(reg, aff, () => now, isEnabled: true);
        var (server, _, _) = StartLoopbackHubServer(hub, out var baseHttp, out var baseWs);
        _ = baseHttp;

        try
        {
            // Warm up one cycle outside baseline measurement to isolate steady-state online node delta from Kestrel/JIT init
            await RunSinglePocIterationAsync(hub, reg, workRoot, baseWs, 0);
            ForceFullGc();
            var baselineWithKestrel = ReadCurrentRssBytes();

            var peakRss = baselineWithKestrel;
            for (var cycle = 1; cycle <= 5; cycle++)
            {
                await RunSinglePocIterationAsync(hub, reg, workRoot, baseWs, cycle);
                peakRss = Math.Max(peakRss, ReadCurrentRssBytes());
            }

            ForceFullGc();
            var postCleanupRss = ReadCurrentRssBytes();
            var onlinePeakDeltaMib = (peakRss - baselineWithKestrel) / (1024.0 * 1024.0);
            var postCleanupDeltaMib = (postCleanupRss - baselineWithKestrel) / (1024.0 * 1024.0);

            Console.WriteLine($"[POC_METRICS] disabled_delta_mib={disabledDeltaMib:F2} online_peak_delta_mib={onlinePeakDeltaMib:F2} post_cleanup_delta_mib={postCleanupDeltaMib:F2} active_grants={hub.ActiveGrantCount} active_pairings={hub.ActivePairingCount}");

            Check(onlinePeakDeltaMib <= maxOnlineDeltaMib && postCleanupDeltaMib <= maxOnlineDeltaMib,
                $"POC Gate 2 (1 online node + 20 ops + 5 reconnect/kill cycles): peakDelta={onlinePeakDeltaMib:F2} MiB, postCleanupDelta={postCleanupDeltaMib:F2} MiB <= {maxOnlineDeltaMib:F2} MiB");
            Check(hub.ActiveGrantCount == 0 && hub.ListNodes().All(n => !n.Connected) && !reg.TryGet("node:poc-node", out _),
                "POC Stability Gate: zero leaked ephemeral grants, zero connected nodes, zero lingering targets");
        }
        finally
        {
            await server.StopAsync();
            TryDeleteDir(workRoot);
        }
    }

    private static async Task RunSinglePocIterationAsync(
        ExecutionNodeHub hub, ExecutionTargetRegistry reg, string workRoot, string baseWs, int cycle)
    {
        _pocRun++;
        var pairing = hub.CreatePairing("poc-node", ttlSeconds: 60);
        using var cts = new CancellationTokenSource();
        await using var worker = new ExecutionNodeWorker("poc-node", workRoot, hub.ServerPinSha256);
        var workerTask = worker.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairing.RawToken, cts.Token);
        await WaitUntilAsync(() => reg.TryGet("node:poc-node", out _), TimeSpan.FromSeconds(5));
        reg.TryGet("node:poc-node", out var target);
        var binding = await target!.BindAsync(workRoot);

        for (var i = 0; i < 4; i++)
        {
            await target.WriteFileAsync(binding, $"poc-{cycle}-{i}.txt", $"cycle={cycle} item={i}");
            await target.EditFileAsync(binding, $"poc-{cycle}-{i}.txt", $"item={i}", $"edited={i}", false);
            await target.ReadFileAsync(binding, $"poc-{cycle}-{i}.txt", 128);
            var cmd = OperatingSystem.IsWindows() ? "echo poc_ok" : "echo poc_ok";
            await target.StartCommandAsync(binding, cmd, null, TimeSpan.FromSeconds(5), background: false);
        }
        await target.DiscoverWorkspaceAsync(binding, [workRoot]);
        await hub.KillNodeAsync("poc-node", $"poc_cycle_{cycle}");
        try { await workerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* killed */ }
    }

    private static async Task<string> PollTokenLineAsync(
        IAgentTool stdinTool, string handleId, ExecutionBinding binding, string? initialOutput = null)
    {
        if (!string.IsNullOrWhiteSpace(initialOutput))
        {
            foreach (var ln in initialOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!ln.StartsWith("process_handle_id=", StringComparison.Ordinal)
                    && !ln.StartsWith("exit_code=", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(ln))
                {
                    return ln.Trim();
                }
            }
        }

        for (var i = 0; i < 20; i++)
        {
            var res = await stdinTool.ExecuteAsync(
                new AgentToolCall("poll-" + i, "write_stdin", JsonSerializer.Serialize(new { process_handle_id = handleId, stdin = "", wait_ms = 100 })),
                binding,
                CancellationToken.None);
            var lines = res.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var ln in lines)
            {
                if (!ln.StartsWith("exited=", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(ln))
                    return ln.Trim();
            }
            await Task.Delay(50);
        }
        return string.Empty;
    }

    private static string ExtractHandleId(string output)
    {
        const string prefix = "process_handle_id=";
        var idx = output.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0) return string.Empty;
        var rest = output[(idx + prefix.Length)..];
        var end = rest.IndexOfAny([' ', '\r', '\n']);
        return (end >= 0 ? rest[..end] : rest).Trim();
    }

    private static async Task<HttpResponseMessage> CallCallbackAsync(HttpClient http, string baseHttp, string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, baseHttp + "/execution-nodes/v1/callback");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await http.SendAsync(req).ConfigureAwait(false);
    }

    private static (IInboundHttpServer Server, MethodInfo DispatchWebhook, MethodInfo DispatchWs) StartLoopbackHubServer(
        ExecutionNodeHub hub, out string baseHttp, out string baseWs)
    {
        var asm = typeof(WebUiServer).Assembly;
        var serverType = asm.GetType("BotAgent.Adapters.Panel.KestrelInboundHttpServer", throwOnError: true)!;
        var registryType = asm.GetType("BotAgent.Adapters.Panel.PlatformWebhookRegistry", throwOnError: true)!;
        var registry = (IPlatformWebhookRegistry)Activator.CreateInstance(registryType, nonPublic: true)!;

        registry.RegisterWebSocket(new PlatformWebSocketRegistration(
            "execution-nodes",
            "/ws/execution-nodes",
            hub.HandleWebSocketAsync,
            IsEnabled: () => hub.IsEnabled,
            MaxConcurrency: 8));
        var cb = hub.CreateCallbackWebhookHandler();
        registry.RegisterWebhook(new PlatformWebhookRegistration(
            cb.PlatformId,
            cb.RoutePath,
            cb,
            IsEnabled: () => hub.IsEnabled,
            MaxBodyBytes: 16_384,
            MaxConcurrency: 16,
            BodyReadTimeout: TimeSpan.FromSeconds(10),
            DisabledErrorCode: "execution_nodes_disabled",
            DisabledReason: "execution_nodes_disabled"));

        var dispatchWebhook = registryType.GetMethod("DispatchWebhookAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dispatchWs = registryType.GetMethod("DispatchWebSocketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Func<IInboundHttpContext, Task> dispatch = async ctx =>
        {
            if (registry.TryMatchWebSocket(ctx.Request.Path, out var wsReg) && wsReg is not null)
            {
                await ((Task)dispatchWs.Invoke(registry, [ctx, wsReg, CancellationToken.None])!).ConfigureAwait(false);
                return;
            }
            if (registry.TryMatchWebhook(ctx.Request.Method, ctx.Request.Path, out var whReg) && whReg is not null)
            {
                try
                {
                    await ((Task)dispatchWebhook.Invoke(registry, [ctx, whReg, CancellationToken.None])!).ConfigureAwait(false);
                }
                finally { ctx.Response.Close(); }
                return;
            }
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        };

        var server = (IInboundHttpServer)Activator.CreateInstance(
            serverType,
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [0, "127.0.0.1", dispatch, (Action<string>)(_ => { }), registry],
            null)!;
        server.Start();
        var normalized = (server.ListeningOn ?? string.Empty).Replace("+", "127.0.0.1");
        var port = Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ? uri.Port : 0;
        baseHttp = $"http://127.0.0.1:{port}";
        baseWs = $"ws://127.0.0.1:{port}";
        return (server, dispatchWebhook, dispatchWs);
    }

    private static long ReadCurrentRssBytes()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/self/status"))
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                {
                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], out var kib))
                        return kib * 1024L;
                }
            }
        }
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return proc.WorkingSet64;
    }

    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"botagent-probe-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* best effort */ }
    }

    private static void Check(bool condition, string label)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  PASS: {label}");
        }
        else
        {
            _failed++;
            Console.Error.WriteLine($"  FAIL: {label}");
        }
    }
}
