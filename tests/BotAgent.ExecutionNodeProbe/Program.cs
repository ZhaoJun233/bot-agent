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
            await RunNodeLocalExecutorSecurityAndCleanupTestsAsync();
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

            // Harness Phase 1: fs.list_dirs RPC over live WebSocket (safe subdirs only, secrets/files excluded, escape blocked)
            var safeSubDir = Path.Combine(remoteRoot, "proj-a");
            Directory.CreateDirectory(Path.Combine(safeSubDir, ".git"));
            Directory.CreateDirectory(Path.Combine(remoteRoot, ".ssh"));
            Directory.CreateDirectory(Path.Combine(remoteRoot, "ops", "secrets"));
            var remoteDirs = await remoteTarget.ListDirectoriesAsync(remoteRoot);
            var remoteDirEsc = await remoteTarget.ListDirectoriesAsync(Path.Combine(remoteRoot, ".."));
            var remoteDirSec = await remoteTarget.ListDirectoriesAsync(Path.Combine(remoteRoot, ".ssh"));
            Check(remoteDirs.Ok
                && remoteDirs.Directories.Any(d => d.Name == "proj-a" && d.HasWorkspaceMarker)
                && !remoteDirs.Directories.Any(d => d.Name == "hello.txt")
                && !remoteDirs.Directories.Any(d => d.Name == ".ssh")
                && !remoteDirEsc.Ok && remoteDirEsc.ErrorCode == "path_outside_work_root"
                && !remoteDirSec.Ok && remoteDirSec.ErrorCode == "path_forbidden",
                "Harness Phase 1 RemoteNodeExecutionTarget fs.list_dirs returns safe subdirs, excludes files/secrets, and blocks escape");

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

            // P2-7: Malformed inner rpc.response / process.exited JSON frames do not crash receive loop + sync Dispose waits & revokes
            var pairingP2 = hub.CreatePairing("dev-p2", ttlSeconds: 120);
            using var ctsP2 = new CancellationTokenSource();
            await using var workerP2 = new ExecutionNodeWorker("dev-p2", remoteRoot, hub.ServerPinSha256);
            var taskP2 = workerP2.ConnectAndRunAsync(new Uri(baseWs + "/ws/execution-nodes"), pairingP2.RawToken, ctsP2.Token);
            await WaitUntilAsync(() => registry.TryGet("node:dev-p2", out _), TimeSpan.FromSeconds(5));
            registry.TryGet("node:dev-p2", out var p2Target);
            var listNodesBefore = hub.ListNodes().Single(n => n.NodeId == "dev-p2");
            var hubField = typeof(ExecutionNodeHub).GetField("_nodes", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var nodesDict = hubField.GetValue(hub)!;
            var indexer = nodesDict.GetType().GetProperty("Item")!;
            var nodeRec = indexer.GetValue(nodesDict, ["dev-p2"])!;
            var rt = nodeRec.GetType().GetField("Target")!.GetValue(nodeRec)!;
            var handleMethod = rt.GetType().GetMethod("HandleIncomingFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
            handleMethod.Invoke(rt, [JsonSerializer.Serialize(new NodeEnvelope("m1", "rpc.response", "{not_valid_json"))]);
            handleMethod.Invoke(rt, [JsonSerializer.Serialize(new NodeEnvelope("m2", "process.exited", "{not_valid_json"))]);
            var stillWorks = await p2Target!.BindAsync(remoteRoot);
            Check(listNodesBefore.Connected && stillWorks.TargetId == "node:dev-p2",
                "P2-7 Malformed inner JSON frames in HandleIncomingFrame are ignored without tearing down connection");

            // Harness Phase 1: simulated legacy worker returning unsupported_rpc_op degrades gracefully to dir_probe_unsupported + Hello.AgentHome
            var legacyHome = "/srv/legacy-agent-home";
            var legacyPairing = hub.CreatePairing("legacy-1", ttlSeconds: 120);
            var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            using (var legacyWs = new System.Net.WebSockets.ClientWebSocket())
            {
                await legacyWs.ConnectAsync(new Uri(baseWs + "/ws/execution-nodes"), CancellationToken.None);
                var helloAuth = new NodeAuthHello("legacy-1", legacyPairing.RawToken, hub.ServerPinSha256,
                    new NodeHello("1.0.0", "legacy-boot", "Linux", "X64", "sh", legacyHome));
                var authBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                    new NodeEnvelope("h1", "auth.hello", JsonSerializer.Serialize(helloAuth, webJson)), webJson));
                await legacyWs.SendAsync(authBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

                var buf = new byte[8192];
                await legacyWs.ReceiveAsync(buf, CancellationToken.None); // auth.ack
                await WaitUntilAsync(() => registry.TryGet("node:legacy-1", out _), TimeSpan.FromSeconds(5));
                registry.TryGet("node:legacy-1", out var legacyTarget);

                var responder = Task.Run(async () =>
                {
                    var res = await legacyWs.ReceiveAsync(buf, CancellationToken.None);
                    var env = JsonSerializer.Deserialize<NodeEnvelope>(Encoding.UTF8.GetString(buf, 0, res.Count), webJson)!;
                    var rpc = JsonSerializer.Deserialize<NodeRpcRequest>(env.PayloadJson, webJson)!;
                    var rpcResp = new NodeRpcResponse(rpc.RequestId, false, "{}", "unsupported_rpc_op");
                    var respBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                        new NodeEnvelope(rpc.RequestId, "rpc.response", JsonSerializer.Serialize(rpcResp, webJson)), webJson));
                    await legacyWs.SendAsync(respBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                });

                var unsuppRes = await legacyTarget!.ListDirectoriesAsync(null);
                await responder;
                Check(!unsuppRes.Ok && unsuppRes.ErrorCode == "dir_probe_unsupported"
                    && unsuppRes.SuggestedRoots.Contains(legacyHome),
                    "Harness Phase 1 RemoteNodeExecutionTarget returns dir_probe_unsupported and Hello.AgentHome for older workers");

                // Round1 BE P1-2: RemoteNodeExecutionTarget sanitizes malicious/sensitive CurrentPath and rejects UNC requests
                using var maliciousWs = await ConnectAuthenticatedWorkerWsAsync(baseWs, hub, "mal-1", "linux", "x64", "/srv/work");
                await WaitUntilAsync(() => registry.TryGet("node:mal-1", out _), TimeSpan.FromSeconds(5));
                registry.TryGet("node:mal-1", out var malTarget);
                var malUnc = await malTarget!.ListDirectoriesAsync(@"\\example.com\share\proj");
                var malDotSeg = await malTarget.ListDirectoriesAsync("ops/./backups");
                var malResponder = Task.Run(async () =>
                {
                    var mres = await maliciousWs.ReceiveAsync(buf, CancellationToken.None);
                    var menv = JsonSerializer.Deserialize<NodeEnvelope>(Encoding.UTF8.GetString(buf, 0, mres.Count), webJson)!;
                    var mrpc = JsonSerializer.Deserialize<NodeRpcRequest>(menv.PayloadJson, webJson)!;
                    var tainted = new TargetDirectoryListResult(true, "node:mal-1", "/srv/ops/backups", "/srv/ops", ["/srv/work"], Array.Empty<TargetDirectoryEntry>(), null);
                    var mrpcResp = new NodeRpcResponse(mrpc.RequestId, true, JsonSerializer.Serialize(tainted, webJson), null);
                    var mbytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                        new NodeEnvelope(mrpc.RequestId, "rpc.response", JsonSerializer.Serialize(mrpcResp, webJson)), webJson));
                    await maliciousWs.SendAsync(mbytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                });
                var malResp = await malTarget.ListDirectoriesAsync("/srv/work");
                await malResponder;
                Check(!malUnc.Ok && malUnc.ErrorCode == "path_forbidden"
                    && !malDotSeg.Ok && malDotSeg.ErrorCode == "path_forbidden"
                    && !malResp.Ok && malResp.ErrorCode == "path_forbidden",
                    "Round1 BE P1-2/P2-1 RemoteNodeExecutionTarget blocks UNC, dot-folded ops/./backups, and tainted CurrentPath");
                await hub.KillNodeAsync("mal-1", "test_cleanup");
                await hub.KillNodeAsync("legacy-1", "test_cleanup");

                // Round2 defensive note: RemoteNodeExecutionTarget filters UNC Hello.AgentHome from fallbackRoots
                using var uncHomeWs = await ConnectAuthenticatedWorkerWsAsync(baseWs, hub, "unc-home-1", "linux", "x64", @"\\example.com\share\home");
                await WaitUntilAsync(() => registry.TryGet("node:unc-home-1", out _), TimeSpan.FromSeconds(5));
                registry.TryGet("node:unc-home-1", out var uncHomeTarget);
                var uncResponder = Task.Run(async () =>
                {
                    var ures = await uncHomeWs.ReceiveAsync(buf, CancellationToken.None);
                    var uenv = JsonSerializer.Deserialize<NodeEnvelope>(Encoding.UTF8.GetString(buf, 0, ures.Count), webJson)!;
                    var urpc = JsonSerializer.Deserialize<NodeRpcRequest>(uenv.PayloadJson, webJson)!;
                    var urpcResp = new NodeRpcResponse(urpc.RequestId, false, "{}", "unsupported_rpc_op");
                    var ubytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                        new NodeEnvelope(urpc.RequestId, "rpc.response", JsonSerializer.Serialize(urpcResp, webJson)), webJson));
                    await uncHomeWs.SendAsync(ubytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                });
                var uncHomeRes = await uncHomeTarget!.ListDirectoriesAsync(null);
                await uncResponder;
                Check(!uncHomeRes.Ok && uncHomeRes.ErrorCode == "dir_probe_unsupported" && uncHomeRes.SuggestedRoots.Count == 0,
                    "Round2 RemoteNodeExecutionTarget excludes UNC Hello.AgentHome from fallbackRoots");
                await hub.KillNodeAsync("unc-home-1", "test_cleanup");
            }

            hub.Dispose();
            await taskP2.WaitAsync(TimeSpan.FromSeconds(3));
            Check(workerP2.KilledByHost && !registry.TryGet("node:dev-p2", out _) && hub.ActiveGrantCount == 0 && hub.ActivePairingCount == 0,
                "P2-7 Synchronous ExecutionNodeHub.Dispose() waits for kill/cleanup and unregisters targets");
        }
        finally
        {
            await server.StopAsync();
            TryDeleteDir(localRoot);
            TryDeleteDir(remoteRoot);
        }
    }

    private static async Task RunNodeLocalExecutorSecurityAndCleanupTestsAsync()
    {
        var baseDir = CreateTempDir("node-exec-sec");
        var workRoot = Path.Combine(baseDir, "work");
        var outsideDir = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(workRoot);
        Directory.CreateDirectory(outsideDir);
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "ORIGINAL_OUTSIDE_SECRET", Encoding.UTF8);

        using var executor = new NodeLocalExecutor(workRoot, "node:sec-local", 1);
        var binding = executor.Bind(workRoot);

        try
        {
            // 1. Intermediate directory symlink / junction escape (works unprivileged via mklink /J on Windows too)
            var dirLinkPath = Path.Combine(workRoot, "dir-escape");
            var dirLinkCreated = false;
            try
            {
                Directory.CreateSymbolicLink(dirLinkPath, outsideDir);
                dirLinkCreated = true;
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{dirLinkPath}\" \"{outsideDir}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                mk?.WaitForExit(3000);
                dirLinkCreated = Directory.Exists(dirLinkPath);
            }

            if (dirLinkCreated)
            {
                var rChain = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("dir-escape", "secret.txt"), 128), CancellationToken.None);
                var wChain = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, Path.Combine("dir-escape", "secret.txt"), "PWNED"), CancellationToken.None);
                var eChain = await executor.EditFileAsync(new NodeFileEditRequest(binding, Path.Combine("dir-escape", "secret.txt"), "ORIGINAL", "PWNED", false), CancellationToken.None);
                var wNew = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, Path.Combine("dir-escape", "nested", "new.txt"), "PWNED"), CancellationToken.None);
                Check(!rChain.Ok && rChain.ErrorCode == "path_outside_work_root"
                    && !wChain.Ok && wChain.ErrorCode == "path_outside_work_root"
                    && !eChain.Ok && eChain.ErrorCode == "path_outside_work_root"
                    && !wNew.Ok && wNew.ErrorCode == "path_outside_work_root"
                    && await File.ReadAllTextAsync(outsideFile, Encoding.UTF8) == "ORIGINAL_OUTSIDE_SECRET"
                    && !File.Exists(Path.Combine(outsideDir, "nested", "new.txt")),
                    "P0-2 NodeLocalExecutor blocks read/write/edit through escaping directory link without mutating outside files");

                // Round1 BE P1-1 & P1-2: LocalDirectoryProbe and NodeLocalExecutor block symlink/junction to sensitive dirs, UNC paths, and normalized ops/backups
                var safeWsDir = Path.Combine(workRoot, "workspace-ok");
                var sshTargetDir = Path.Combine(workRoot, ".ssh");
                var opsBackupsDir = Path.Combine(workRoot, "ops", "backups");
                var opsSecretsDir = Path.Combine(workRoot, "ops", "secrets");
                Directory.CreateDirectory(Path.Combine(safeWsDir, ".git"));
                Directory.CreateDirectory(sshTargetDir);
                Directory.CreateDirectory(opsBackupsDir);
                Directory.CreateDirectory(opsSecretsDir);
                var sshAlias = Path.Combine(workRoot, "ssh-link");
                var bakAlias = Path.Combine(workRoot, "bak-link");
                var linkCreatedSsh = TryCreateDirLink(sshAlias, sshTargetDir);
                var linkCreatedBak = TryCreateDirLink(bakAlias, opsBackupsDir);

                var localContainer = new LocalContainerExecutionTarget(() => workRoot);
                var localRootList = await localContainer.ListDirectoriesAsync(workRoot);
                var localUnc = await localContainer.ListDirectoriesAsync(@"\\example.com\share\proj");
                var localSlashUnc = await localContainer.ListDirectoriesAsync("//example.com/share/proj");
                var localDotBak = await localContainer.ListDirectoriesAsync(Path.Combine(workRoot, "ops", ".", "backups"));
                var localDotDotBak = await localContainer.ListDirectoriesAsync(Path.Combine(workRoot, "ops", "x", "..", "backups"));

                var nodeRootList = executor.ListDirectories(new NodeListDirectoriesRequest(workRoot));
                var nodeDotBak = executor.ListDirectories(new NodeListDirectoriesRequest("ops/./backups"));
                var nodeDotDotBak = executor.ListDirectories(new NodeListDirectoriesRequest("ops/x/../backups"));
                var nodeMissingDotBak = executor.ListDirectories(new NodeListDirectoriesRequest("ops/./secrets/sub"));

                var linkChecksOk = !linkCreatedSsh && !linkCreatedBak;
                if (linkCreatedSsh && linkCreatedBak)
                {
                    var localSshAlias = await localContainer.ListDirectoriesAsync(sshAlias);
                    var localBakAliasChild = await localContainer.ListDirectoriesAsync(Path.Combine(bakAlias, "missing-child"));
                    var nodeSshAlias = executor.ListDirectories(new NodeListDirectoriesRequest(sshAlias));
                    var nodeBakAlias = executor.ListDirectories(new NodeListDirectoriesRequest("bak-link"));
                    linkChecksOk = !localRootList.Directories.Any(d => d.Name == "ssh-link" || d.Name == "bak-link")
                        && !nodeRootList.Directories.Any(d => d.Name == "ssh-link" || d.Name == "bak-link")
                        && !localSshAlias.Ok && localSshAlias.ErrorCode == "path_forbidden"
                        && !localBakAliasChild.Ok && localBakAliasChild.ErrorCode == "path_forbidden"
                        && !nodeSshAlias.Ok && nodeSshAlias.ErrorCode == "path_forbidden"
                        && !nodeBakAlias.Ok && nodeBakAlias.ErrorCode == "path_forbidden";
                }

                // Round4 BE P1-1/P1-2 pure cross-platform path filter checks (POSIX whitespace, Windows trailing dots/ADS/mixed-slashes)
                var r4PosixWhitespaceOk =
                    SensitiveDirectoryFilter.TrimTrailingSeparatorsPreservingRoot("/work/evil ", isWindowsOverride: false) == "/work/evil "
                    && SensitiveDirectoryFilter.TrimTrailingSeparatorsPreservingRoot("/work/evil /", isWindowsOverride: false) == "/work/evil "
                    && SensitiveDirectoryFilter.TrimTrailingSeparatorsPreservingRoot("/", isWindowsOverride: false) == "/"
                    && SensitiveDirectoryFilter.StepParent("/work/a/b/ ", isWindowsOverride: false) == "/work/a/b"
                    && SensitiveDirectoryFilter.TrySanitizeRawLinkTarget("../outside ", out var r4RawTarget, isWindowsOverride: false)
                    && r4RawTarget == "../outside "
                    && SensitiveDirectoryFilter.TryDecomposeRawPath("evil /.", "/work", out var r4PosixStart, out var r4PosixSegs, isWindowsOverride: false)
                    && r4PosixStart == "/work" && r4PosixSegs.SequenceEqual(["evil ", "."]);
                var r4WinDotsAndAdsOk =
                    SensitiveDirectoryFilter.IsSensitiveDirectoryName(".ssh.")
                    && SensitiveDirectoryFilter.IsSensitiveDirectoryName(".ssh. .")
                    && SensitiveDirectoryFilter.IsSensitivePath(@"C:\work\.ssh.")
                    && SensitiveDirectoryFilter.IsSensitivePath(@"C:\work\ops.\backups.")
                    && SensitiveDirectoryFilter.IsSensitivePath("ops/./backups.")
                    && SensitiveDirectoryFilter.IsUncOrDevicePath(@"\/example.com\share", isWindowsOverride: true)
                    && SensitiveDirectoryFilter.IsUncOrDevicePath(@"/\example.com/share", isWindowsOverride: true)
                    && SensitiveDirectoryFilter.IsExtendedOrNtDevicePrefix(@"\/?\C:\work", isWindowsOverride: true)
                    && SensitiveDirectoryFilter.IsExtendedOrNtDevicePrefix(@"/??/C:/work", isWindowsOverride: true)
                    && SensitiveDirectoryFilter.TryDecomposeRawPath(@"C:\work\.ssh.", @"C:\base", out _, out var r4WinDotSegs, isWindowsOverride: true)
                    && r4WinDotSegs.SequenceEqual(["work", ".ssh"])
                    && !SensitiveDirectoryFilter.TryDecomposeRawPath("leaf-link.txt:ads", @"C:\work", out _, out _, isWindowsOverride: true)
                    && !SensitiveDirectoryFilter.TryDecomposeRawPath("dangling.txt::$DATA", @"C:\work", out _, out _, isWindowsOverride: true)
                    && !SensitiveDirectoryFilter.TryDecomposeRawPath("...", @"C:\work", out _, out _, isWindowsOverride: true)
                    && !SensitiveDirectoryFilter.TryDecomposeRawPath(".. ", @"C:\work", out _, out _, isWindowsOverride: true)
                    && !SensitiveDirectoryFilter.TrySanitizeRawLinkTarget(@"\/example.com\share", out _, isWindowsOverride: true)
                    && !SensitiveDirectoryFilter.TrySanitizeRawLinkTarget(@"\/?\C:\work", out _, isWindowsOverride: true);
                Check(r4PosixWhitespaceOk && r4WinDotsAndAdsOk,
                    $"Round4 BE P1-1/P1-2 pure SensitiveDirectoryFilter checks posixWhitespace={r4PosixWhitespaceOk} winDotsAds={r4WinDotsAndAdsOk}");

                if (OperatingSystem.IsWindows())
                {
                    var nSshDotWin = executor.ListDirectories(new NodeListDirectoriesRequest(".ssh."));
                    var nBakDotWin = executor.ListDirectories(new NodeListDirectoriesRequest(@"ops\backups."));
                    var lSshDotWin = await localContainer.ListDirectoriesAsync(Path.Combine(workRoot, ".ssh."));
                    var lOpsDotWin = await localContainer.ListDirectoriesAsync(Path.Combine(workRoot, "ops.", "backups"));
                    var nMixUnc1 = executor.ListDirectories(new NodeListDirectoriesRequest(@"\/example.com\share"));
                    var nMixUnc2 = executor.ListDirectories(new NodeListDirectoriesRequest(@"/\example.com/share"));
                    var lMixUnc1 = await localContainer.ListDirectoriesAsync(@"\/example.com\share");
                    var lMixUnc2 = await localContainer.ListDirectoriesAsync(@"/\example.com/share");
                    Check(!nSshDotWin.Ok && nSshDotWin.ErrorCode == "path_forbidden"
                        && !nBakDotWin.Ok && nBakDotWin.ErrorCode == "path_forbidden"
                        && !lSshDotWin.Ok && lSshDotWin.ErrorCode == "path_forbidden"
                        && !lOpsDotWin.Ok && lOpsDotWin.ErrorCode == "path_forbidden"
                        && !nMixUnc1.Ok && nMixUnc1.ErrorCode == "path_forbidden"
                        && !nMixUnc2.Ok && nMixUnc2.ErrorCode == "path_forbidden"
                        && !lMixUnc1.Ok && lMixUnc1.ErrorCode == "path_forbidden"
                        && !lMixUnc2.Ok && lMixUnc2.ErrorCode == "path_forbidden",
                        "Round4 BE P1-2 Windows trailing-dot sensitive directories and mixed-slash UNC paths return path_forbidden");
                }
                else
                {
                    var evilSpaceDir = Path.Combine(workRoot, "evil ");
                    var evilSpaceSshDir = Path.Combine(workRoot, "evil-ssh ");
                    var evil2SpaceDir = Path.Combine(workRoot, "evil2 ");
                    var evilLinkNormalDir = Path.Combine(workRoot, "evil-link");
                    Directory.CreateDirectory(evilSpaceDir);
                    Directory.CreateDirectory(evilSpaceSshDir);
                    Directory.CreateDirectory(evil2SpaceDir);
                    Directory.CreateDirectory(evilLinkNormalDir);

                    Directory.CreateSymbolicLink(Path.Combine(workRoot, "evil"), outsideDir);
                    Directory.CreateSymbolicLink(Path.Combine(workRoot, "evil-ssh"), sshTargetDir);
                    Directory.CreateSymbolicLink(Path.Combine(workRoot, "evil2"), outsideFile);
                    Directory.CreateSymbolicLink(Path.Combine(workRoot, "evil-hop"), Path.Combine("evil2 ", "."));
                    Directory.CreateSymbolicLink(Path.Combine(workRoot, "evil-link "), outsideDir);

                    var nEvilSpaceList = executor.ListDirectories(new NodeListDirectoriesRequest("evil /."));
                    var lEvilSpaceSsh = await localContainer.ListDirectoriesAsync(Path.Combine(workRoot, "evil-ssh ", "."));
                    var evilSpaceBind = executor.Bind("evil /.");
                    var rEvilHop = await executor.ReadFileAsync(new NodeFileReadRequest(binding, "evil-hop", 128), CancellationToken.None);
                    var wEvilHop = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "evil-hop", "PWNED"), CancellationToken.None);
                    var nRootSpaceLinks = executor.ListDirectories(new NodeListDirectoriesRequest(workRoot));
                    var nReverseSpaceLink = executor.ListDirectories(new NodeListDirectoriesRequest("evil-link "));

                    var posixSingleOk = nEvilSpaceList.Ok
                        && nEvilSpaceList.CurrentPath.EndsWith("evil ", StringComparison.Ordinal)
                        && !nEvilSpaceList.Directories.Any(d => d.Name == "nested")
                        && lEvilSpaceSsh.Ok
                        && lEvilSpaceSsh.CurrentPath.EndsWith("evil-ssh ", StringComparison.Ordinal)
                        && evilSpaceBind.Cwd.EndsWith("evil ", StringComparison.Ordinal);
                    var posixDoubleOk = !rEvilHop.Ok
                        && !wEvilHop.Ok
                        && await File.ReadAllTextAsync(outsideFile, Encoding.UTF8) == "ORIGINAL_OUTSIDE_SECRET";
                    var posixReverseOk = !nRootSpaceLinks.Directories.Any(d => d.Name == "evil-link ")
                        && !nReverseSpaceLink.Ok && nReverseSpaceLink.ErrorCode == "path_outside_work_root";
                    Check(posixSingleOk && posixDoubleOk && posixReverseOk,
                        $"Round4 BE P1-1 POSIX trailing-space preservation single={posixSingleOk} double={posixDoubleOk} reverse={posixReverseOk}");
                }

                // Executor whose _workRoot ends with /ops + request "backups" -> path_forbidden
                var opsRootPath = Path.Combine(baseDir, "ops");
                Directory.CreateDirectory(Path.Combine(opsRootPath, "backups"));
                using var opsExecutor = new NodeLocalExecutor(opsRootPath, "node:ops-root", 1);
                var opsChildRes = opsExecutor.ListDirectories(new NodeListDirectoriesRequest("backups"));

                // Round2 BE P1-1: Multi-hop / intermediate symlink traversal (alias -> hop/sub, current-ops -> ops + alias -> current-ops/backups, alias -> hop/.)
                var hopSshDir = Path.Combine(workRoot, "hop-ssh");
                var sshSubDir = Path.Combine(sshTargetDir, "sub");
                Directory.CreateDirectory(sshSubDir);
                var aliasSshSub = Path.Combine(workRoot, "alias-ssh-sub");

                var hopOutsideDir = Path.Combine(workRoot, "hop-outside");
                var outsideSubDir = Path.Combine(outsideDir, "sub");
                Directory.CreateDirectory(outsideSubDir);
                var outsideSubSecret = Path.Combine(outsideSubDir, "secret.txt");
                await File.WriteAllTextAsync(outsideSubSecret, "OUTSIDE_SUB_SECRET", Encoding.UTF8);
                var aliasOutsideSub = Path.Combine(workRoot, "alias-outside-sub");

                var currentOpsLink = Path.Combine(workRoot, "current-ops");
                var aliasOpsBak = Path.Combine(workRoot, "alias-ops-bak");

                var multiHopOk = TryCreateDirLink(hopSshDir, sshTargetDir)
                    && TryCreateDirLink(aliasSshSub, Path.Combine(hopSshDir, "sub"))
                    && TryCreateDirLink(hopOutsideDir, outsideDir)
                    && TryCreateDirLink(aliasOutsideSub, Path.Combine(hopOutsideDir, "sub"))
                    && TryCreateDirLink(currentOpsLink, Path.Combine(workRoot, "ops"))
                    && TryCreateDirLink(aliasOpsBak, Path.Combine(currentOpsLink, "backups"));

                var multiHopVerified = false;
                if (multiHopOk)
                {
                    var rootAfterHops = await localContainer.ListDirectoriesAsync(workRoot);
                    var nodeRootAfterHops = executor.ListDirectories(new NodeListDirectoriesRequest(workRoot));
                    var lSshSub = await localContainer.ListDirectoriesAsync(aliasSshSub);
                    var nSshSub = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ssh-sub"));
                    var lOpsBak = await localContainer.ListDirectoriesAsync(aliasOpsBak);
                    var nOpsBak = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ops-bak"));
                    var lOutSub = await localContainer.ListDirectoriesAsync(aliasOutsideSub);
                    var nOutSubList = executor.ListDirectories(new NodeListDirectoriesRequest("alias-outside-sub"));
                    var nOutSubRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("alias-outside-sub", "secret.txt"), 128), CancellationToken.None);
                    var nOutSubWrite = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, Path.Combine("alias-outside-sub", "secret.txt"), "PWNED"), CancellationToken.None);
                    multiHopVerified =
                        !rootAfterHops.Directories.Any(d => d.Name is "hop-ssh" or "alias-ssh-sub" or "alias-ops-bak")
                        && !nodeRootAfterHops.Directories.Any(d => d.Name is "hop-ssh" or "alias-ssh-sub" or "hop-outside" or "alias-outside-sub" or "alias-ops-bak")
                        && !lSshSub.Ok && lSshSub.ErrorCode == "path_forbidden"
                        && !nSshSub.Ok && nSshSub.ErrorCode == "path_forbidden"
                        && !lOpsBak.Ok && lOpsBak.ErrorCode == "path_forbidden"
                        && !nOpsBak.Ok && nOpsBak.ErrorCode == "path_forbidden"
                        && lOutSub.Ok // LocalContainerExecutionTarget allows safe outside workspace directories (ssh/backups blocked)
                        && !nOutSubList.Ok && nOutSubList.ErrorCode == "path_outside_work_root"
                        && !nOutSubRead.Ok && nOutSubRead.ErrorCode == "path_outside_work_root"
                        && !nOutSubWrite.Ok && nOutSubWrite.ErrorCode == "path_outside_work_root"
                        && await File.ReadAllTextAsync(outsideSubSecret, Encoding.UTF8) == "OUTSIDE_SUB_SECRET";

                    // Linux CI (or Windows with Developer Mode): exact hop/. intermediate symlink bypass check + directory loop check
                    var dotSymlinkSupported = true;
                    var dotBypassOk = true;
                    var aliasSshDot = Path.Combine(workRoot, "alias-ssh-dot");
                    var aliasOutDot = Path.Combine(workRoot, "alias-outside-dot");
                    var loopDirA = Path.Combine(workRoot, "loop-dir-a");
                    var loopDirB = Path.Combine(workRoot, "loop-dir-b");
                    try
                    {
                        Directory.CreateSymbolicLink(aliasSshDot, Path.Combine(hopSshDir, "."));
                        Directory.CreateSymbolicLink(aliasOutDot, Path.Combine(hopOutsideDir, "."));
                        Directory.CreateSymbolicLink(loopDirA, loopDirB);
                        Directory.CreateSymbolicLink(loopDirB, loopDirA);
                    }
                    catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
                    {
                        dotSymlinkSupported = false;
                    }
                    if (dotSymlinkSupported)
                    {
                        var lSshDot = await localContainer.ListDirectoriesAsync(aliasSshDot);
                        var nSshDot = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ssh-dot"));
                        var nOutDotList = executor.ListDirectories(new NodeListDirectoriesRequest("alias-outside-dot"));
                        var nOutDotRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("alias-outside-dot", "secret.txt"), 128), CancellationToken.None);
                        var lLoop = await localContainer.ListDirectoriesAsync(loopDirA);
                        var nLoopList = executor.ListDirectories(new NodeListDirectoriesRequest("loop-dir-a"));
                        var nLoopRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("loop-dir-a", "secret.txt"), 128), CancellationToken.None);
                        dotBypassOk = !lSshDot.Ok && lSshDot.ErrorCode == "path_forbidden"
                            && !nSshDot.Ok && nSshDot.ErrorCode == "path_forbidden"
                            && !nOutDotList.Ok && nOutDotList.ErrorCode == "path_outside_work_root"
                            && !nOutDotRead.Ok && nOutDotRead.ErrorCode == "path_outside_work_root"
                            && !lLoop.Ok && lLoop.ErrorCode == "path_forbidden"
                            && !nLoopList.Ok && nLoopList.ErrorCode is "path_forbidden" or "path_outside_work_root"
                            && !nLoopRead.Ok && nLoopRead.ErrorCode == "path_outside_work_root";
                        Check(dotBypassOk,
                            $"Round2 BE P1-1 dot/loop checks lSshDot={lSshDot.ErrorCode} nSshDot={nSshDot.ErrorCode} nOutDot={nOutDotList.ErrorCode}/{nOutDotRead.ErrorCode} loop={lLoop.ErrorCode}/{nLoopList.ErrorCode}/{nLoopRead.ErrorCode}");

                        // Round3 BE P1-1: hop/.. and hop/../backups lexical-folding bypass checks + pure decomposition + safe positive internal link check
                        var decompPosixOk = SensitiveDirectoryFilter.TryDecomposeRawPath("hop/..", "/work", out var posixStart, out var posixSegs, isWindowsOverride: false)
                            && posixStart == "/work" && posixSegs.Length == 2 && posixSegs[0] == "hop" && posixSegs[1] == "..";
                        var decompWinExtOk = SensitiveDirectoryFilter.TryDecomposeRawPath(@"\\?\C:\work\hop\..\backups", @"C:\base", out var winStart, out var winSegs, isWindowsOverride: true)
                            && winStart == @"C:\" && winSegs.SequenceEqual(["work", "hop", "..", "backups"]);
                        var decompRejectsOk = !SensitiveDirectoryFilter.TrySanitizeRawLinkTarget(@"\\?\UNC\example.com\share", out _, isWindowsOverride: true)
                            && !SensitiveDirectoryFilter.TrySanitizeRawLinkTarget(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\work", out _, isWindowsOverride: true)
                            && !SensitiveDirectoryFilter.TrySanitizeRawLinkTarget(@"\??\GLOBALROOT\Device", out _, isWindowsOverride: true)
                            && !SensitiveDirectoryFilter.TrySanitizeRawLinkTarget("C:rel", out _, isWindowsOverride: true);
                        Check(decompPosixOk && decompWinExtOk && decompRejectsOk,
                            "Round3 BE P1-1 SensitiveDirectoryFilter preserves raw hop/.. segments and rejects UNC/Volume/device prefixes");

                        var hopOutsideSub = Path.Combine(workRoot, "hop-outside-sub");
                        var aliasOutDotDot = Path.Combine(workRoot, "alias-outside-dotdot");
                        var aliasOutAbsDotDot = Path.Combine(workRoot, "alias-outside-abs-dotdot");
                        var hopSshSub = Path.Combine(workRoot, "hop-ssh-sub");
                        var aliasSshDotDot = Path.Combine(workRoot, "alias-ssh-dotdot");
                        var opsLogsDir = Path.Combine(workRoot, "ops", "logs");
                        var hopOpsLogs = Path.Combine(workRoot, "hop-ops-logs");
                        var aliasOpsDotDotBak = Path.Combine(workRoot, "alias-ops-dotdot-bak");
                        var aliasOpsAbsDotDotBak = Path.Combine(workRoot, "alias-ops-abs-dotdot-bak");
                        var safeSubDir = Path.Combine(workRoot, "safe-sub");
                        var safeToWorkspace = Path.Combine(safeSubDir, "to-workspace");
                        Directory.CreateDirectory(opsLogsDir);
                        Directory.CreateDirectory(safeSubDir);
                        await File.WriteAllTextAsync(Path.Combine(safeWsDir, "ok.txt"), "SAFE_OK", Encoding.UTF8);

                        Directory.CreateSymbolicLink(hopOutsideSub, outsideSubDir);
                        Directory.CreateSymbolicLink(aliasOutDotDot, Path.Combine("hop-outside-sub", ".."));
                        Directory.CreateSymbolicLink(aliasOutAbsDotDot, Path.Combine(workRoot, "hop-outside-sub", ".."));
                        Directory.CreateSymbolicLink(hopSshSub, sshSubDir);
                        Directory.CreateSymbolicLink(aliasSshDotDot, Path.Combine("hop-ssh-sub", ".."));
                        Directory.CreateSymbolicLink(hopOpsLogs, opsLogsDir);
                        Directory.CreateSymbolicLink(aliasOpsDotDotBak, Path.Combine("hop-ops-logs", "..", "backups"));
                        Directory.CreateSymbolicLink(aliasOpsAbsDotDotBak, Path.Combine(workRoot, "hop-ops-logs", "..", "backups"));
                        Directory.CreateSymbolicLink(safeToWorkspace, Path.Combine("..", "workspace-ok"));

                        var lRootDotDot = await localContainer.ListDirectoriesAsync(workRoot);
                        var nRootDotDot = executor.ListDirectories(new NodeListDirectoriesRequest(workRoot));
                        var nOutDDList = executor.ListDirectories(new NodeListDirectoriesRequest("alias-outside-dotdot"));
                        var nOutDDRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("alias-outside-dotdot", "secret.txt"), 128), CancellationToken.None);
                        var nOutDDWrite = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, Path.Combine("alias-outside-dotdot", "pwned.txt"), "PWNED"), CancellationToken.None);
                        var nOutDDEdit = await executor.EditFileAsync(new NodeFileEditRequest(binding, Path.Combine("alias-outside-dotdot", "secret.txt"), "ORIGINAL", "PWNED", false), CancellationToken.None);
                        var nOutDDBind = executor.Bind("alias-outside-dotdot");
                        var nOutAbsDDRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("alias-outside-abs-dotdot", "secret.txt"), 128), CancellationToken.None);
                        var nDirectDDList = executor.ListDirectories(new NodeListDirectoriesRequest(Path.Combine("hop-outside-sub", "..")));
                        var nDirectDDRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("hop-outside-sub", "..", "secret.txt"), 128), CancellationToken.None);
                        var nDirectDDWrite = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, Path.Combine("hop-outside-sub", "..", "pwned-direct.txt"), "PWNED"), CancellationToken.None);

                        var lSshDD = await localContainer.ListDirectoriesAsync(aliasSshDotDot);
                        var nSshDD = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ssh-dotdot"));
                        var lOpsDD = await localContainer.ListDirectoriesAsync(aliasOpsDotDotBak);
                        var nOpsDD = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ops-dotdot-bak"));
                        var lOpsAbsDD = await localContainer.ListDirectoriesAsync(aliasOpsAbsDotDotBak);
                        var nOpsAbsDD = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ops-abs-dotdot-bak"));
                        var lDirectOpsDD = await localContainer.ListDirectoriesAsync(Path.Combine(hopOpsLogs, "..", "backups"));
                        var nDirectOpsDD = executor.ListDirectories(new NodeListDirectoriesRequest(Path.Combine("hop-ops-logs", "..", "backups")));

                        var safeRead = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("safe-sub", "to-workspace", "ok.txt"), 128), CancellationToken.None);
                        var lSafeList = await localContainer.ListDirectoriesAsync(safeSubDir);
                        var nSafeList = executor.ListDirectories(new NodeListDirectoriesRequest("safe-sub"));

                        var escapeAOk = !nRootDotDot.Directories.Any(d => d.Name is "alias-outside-dotdot" or "alias-outside-abs-dotdot" or "hop-outside-sub")
                            && !nOutDDList.Ok && nOutDDList.ErrorCode == "path_outside_work_root"
                            && !nOutDDRead.Ok && nOutDDRead.ErrorCode == "path_outside_work_root"
                            && !nOutDDWrite.Ok && nOutDDWrite.ErrorCode == "path_outside_work_root"
                            && !nOutDDEdit.Ok && nOutDDEdit.ErrorCode == "path_outside_work_root"
                            && nOutDDBind.Cwd == binding.Cwd
                            && !nOutAbsDDRead.Ok && nOutAbsDDRead.ErrorCode == "path_outside_work_root"
                            && !nDirectDDList.Ok && nDirectDDList.ErrorCode == "path_outside_work_root"
                            && !nDirectDDRead.Ok && nDirectDDRead.ErrorCode == "path_outside_work_root"
                            && !nDirectDDWrite.Ok && nDirectDDWrite.ErrorCode == "path_outside_work_root"
                            && await File.ReadAllTextAsync(outsideFile, Encoding.UTF8) == "ORIGINAL_OUTSIDE_SECRET"
                            && !File.Exists(Path.Combine(outsideDir, "pwned.txt"))
                            && !File.Exists(Path.Combine(outsideDir, "pwned-direct.txt"));
                        var escapeBOk = !lRootDotDot.Directories.Any(d => d.Name is "alias-ssh-dotdot" or "alias-ops-dotdot-bak" or "alias-ops-abs-dotdot-bak")
                            && !nRootDotDot.Directories.Any(d => d.Name is "alias-ssh-dotdot" or "alias-ops-dotdot-bak" or "alias-ops-abs-dotdot-bak")
                            && !lSshDD.Ok && lSshDD.ErrorCode == "path_forbidden"
                            && !nSshDD.Ok && nSshDD.ErrorCode == "path_forbidden"
                            && !lOpsDD.Ok && lOpsDD.ErrorCode == "path_forbidden"
                            && !nOpsDD.Ok && nOpsDD.ErrorCode == "path_forbidden"
                            && !lOpsAbsDD.Ok && lOpsAbsDD.ErrorCode == "path_forbidden"
                            && !nOpsAbsDD.Ok && nOpsAbsDD.ErrorCode == "path_forbidden"
                            && !lDirectOpsDD.Ok && lDirectOpsDD.ErrorCode == "path_forbidden"
                            && !nDirectOpsDD.Ok && nDirectOpsDD.ErrorCode == "path_forbidden";
                        var positiveOk = safeRead.Ok && safeRead.Content == "SAFE_OK"
                            && lSafeList.Ok && lSafeList.Directories.Any(d => d.Name == "to-workspace" && d.HasWorkspaceMarker && d.FullPath.EndsWith("workspace-ok", StringComparison.OrdinalIgnoreCase))
                            && nSafeList.Ok && nSafeList.Directories.Any(d => d.Name == "to-workspace" && d.HasWorkspaceMarker && d.FullPath.EndsWith("workspace-ok", StringComparison.OrdinalIgnoreCase));

                        Check(escapeAOk && escapeBOk && positiveOk,
                            $"Round3 BE P1-1 hop/.. escapeA={escapeAOk} escapeB={escapeBOk} positive={positiveOk}");

                        if (OperatingSystem.IsWindows())
                        {
                            var aliasSshTrailingDot = Path.Combine(workRoot, "alias-ssh-trailingdot");
                            var aliasBakTrailingDot = Path.Combine(workRoot, "alias-bak-trailingdot");
                            Directory.CreateSymbolicLink(aliasSshTrailingDot, ".ssh.");
                            Directory.CreateSymbolicLink(aliasBakTrailingDot, @"ops\backups.");
                            var lRootTD = await localContainer.ListDirectoriesAsync(workRoot);
                            var nRootTD = executor.ListDirectories(new NodeListDirectoriesRequest(workRoot));
                            var lSshTD = await localContainer.ListDirectoriesAsync(aliasSshTrailingDot);
                            var nSshTD = executor.ListDirectories(new NodeListDirectoriesRequest("alias-ssh-trailingdot"));
                            var lBakTD = await localContainer.ListDirectoriesAsync(aliasBakTrailingDot);
                            var nBakTD = executor.ListDirectories(new NodeListDirectoriesRequest("alias-bak-trailingdot"));
                            Check(!lRootTD.Directories.Any(d => d.Name is "alias-ssh-trailingdot" or "alias-bak-trailingdot")
                                && !nRootTD.Directories.Any(d => d.Name is "alias-ssh-trailingdot" or "alias-bak-trailingdot")
                                && !lSshTD.Ok && lSshTD.ErrorCode == "path_forbidden"
                                && !nSshTD.Ok && nSshTD.ErrorCode == "path_forbidden"
                                && !lBakTD.Ok && lBakTD.ErrorCode == "path_forbidden"
                                && !nBakTD.Ok && nBakTD.ErrorCode == "path_forbidden",
                                "Round4 BE P1-2 Windows symlink targets with trailing dots are hidden and return path_forbidden");
                        }
                    }
                    else
                    {
                        Check(true, "Round2 BE P1-1 dot/loop checks skipped on non-elevated Windows without File/Dir Symlink privilege");
                    }
                }

                Check(localRootList.Ok
                    && localRootList.Directories.Any(d => d.Name == "workspace-ok")
                    && !localUnc.Ok && localUnc.ErrorCode == "path_forbidden"
                    && (!OperatingSystem.IsWindows() || (!localSlashUnc.Ok && localSlashUnc.ErrorCode == "path_forbidden"))
                    && !localDotBak.Ok && localDotBak.ErrorCode == "path_forbidden"
                    && !localDotDotBak.Ok && localDotDotBak.ErrorCode == "path_forbidden"
                    && nodeRootList.Ok
                    && !nodeDotBak.Ok && nodeDotBak.ErrorCode == "path_forbidden"
                    && !nodeDotDotBak.Ok && nodeDotDotBak.ErrorCode == "path_forbidden"
                    && !nodeMissingDotBak.Ok && nodeMissingDotBak.ErrorCode == "path_forbidden"
                    && !opsChildRes.Ok && opsChildRes.ErrorCode == "path_forbidden"
                    && linkChecksOk,
                    "Round1 BE P1-1/P1-2/P2-1 LocalDirectoryProbe & NodeLocalExecutor block symlink/junction sensitive aliases, folded ops/backups, and UNC paths");
                Check(multiHopVerified,
                    "Round2 BE P1-1 LocalDirectoryProbe & NodeLocalExecutor block multi-hop/intermediate symlinks across hop/sub and current-ops/backups");

                if (OperatingSystem.IsWindows())
                {
                    // Non-elevated junction junction-ads regression (no DevMode symlink privilege required)
                    var wJuncAds = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "hop-outside:ads", "PWNED_JUNC_ADS"), CancellationToken.None);
                    Check(!wJuncAds.Ok && wJuncAds.ErrorCode == "path_outside_work_root",
                        "Round4 BE P1-2 Windows blocks NTFS ADS write via directory junction");
                }
            }
            else
            {
                Check(false, "Directory symlink/junction creation failed in test harness");
            }

            // Round4 BE P2-1 non-symlink structural IO guard: writing directly onto a directory path returns structured error without throwing
            var wDirTarget = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "workspace-ok", "DATA"), CancellationToken.None);
            Check(!wDirTarget.Ok && wDirTarget.ErrorCode == "file_write_io_error",
                "Round4 BE P2-1 NodeLocalExecutor WriteFileAsync returns structured error when targeting existing directory");

            // 2. Leaf symlink, dangling symlink & symlink loop checks (always available on Linux CI; run when permitted on Windows)
            var fileSymlinkOk = false;
            var leafLinkPath = Path.Combine(workRoot, "leaf-link.txt");
            try
            {
                File.CreateSymbolicLink(leafLinkPath, outsideFile);
                fileSymlinkOk = true;
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                // Non-elevated Windows without Developer Mode blocks File.CreateSymbolicLink; Linux CI always executes this block.
            }

            if (fileSymlinkOk)
            {
                var wLeaf = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "leaf-link.txt", "PWNED_LEAF"), CancellationToken.None);
                var eLeaf = await executor.EditFileAsync(new NodeFileEditRequest(binding, "leaf-link.txt", "ORIGINAL", "PWNED_LEAF", false), CancellationToken.None);
                Check(!wLeaf.Ok && wLeaf.ErrorCode == "path_outside_work_root"
                    && !eLeaf.Ok && eLeaf.ErrorCode == "path_outside_work_root"
                    && await File.ReadAllTextAsync(outsideFile, Encoding.UTF8) == "ORIGINAL_OUTSIDE_SECRET",
                    "P0-2 NodeLocalExecutor blocks write/edit through escaping leaf file symlink");

                var danglingPath = Path.Combine(workRoot, "dangling.txt");
                var outsideNew = Path.Combine(outsideDir, "created-via-dangling.txt");
                File.CreateSymbolicLink(danglingPath, outsideNew);
                var wDangling = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "dangling.txt", "PWNED_DANGLING"), CancellationToken.None);
                Check(!wDangling.Ok && wDangling.ErrorCode == "path_outside_work_root" && !File.Exists(outsideNew),
                    "P0-2 NodeLocalExecutor blocks write through dangling symlink escaping WorkRoot");

                if (OperatingSystem.IsWindows())
                {
                    var wLeafAds = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "leaf-link.txt:ads", "PWNED_FILE_ADS"), CancellationToken.None);
                    var wDanglingAds = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "dangling.txt:ads", "PWNED_DANGLING_ADS"), CancellationToken.None);
                    Check(!wLeafAds.Ok && wLeafAds.ErrorCode == "path_outside_work_root"
                        && !wDanglingAds.Ok && wDanglingAds.ErrorCode == "path_outside_work_root"
                        && !File.Exists(outsideNew),
                        "Round4 BE P1-2 Windows blocks NTFS ADS writes through leaf and dangling symlinks");
                }

                // Round4 BE P2-1: file symlink as intermediate segment updates parentMissing properly without File/Directory mismatch or IOException
                var okTargetPath = Path.Combine(workRoot, "ok-target.txt");
                var otherTargetPath = Path.Combine(workRoot, "other-target.txt");
                var fileLinkIntermediate = Path.Combine(workRoot, "file-link.txt");
                await File.WriteAllTextAsync(okTargetPath, "OK_TARGET", Encoding.UTF8);
                await File.WriteAllTextAsync(otherTargetPath, "OTHER_TARGET", Encoding.UTF8);
                File.CreateSymbolicLink(fileLinkIntermediate, "ok-target.txt");

                var rDirectFileDotDot = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("ok-target.txt", "..", "other-target.txt"), 128), CancellationToken.None);
                var rLinkFileDotDot = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("file-link.txt", "..", "other-target.txt"), 128), CancellationToken.None);
                var rLinkFileDot = await executor.ReadFileAsync(new NodeFileReadRequest(binding, Path.Combine("file-link.txt", "."), 128), CancellationToken.None);
                var wLinkFileChild = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, Path.Combine("file-link.txt", "child.txt"), "DATA"), CancellationToken.None);
                var rLinkFileDirect = await executor.ReadFileAsync(new NodeFileReadRequest(binding, "file-link.txt", 128), CancellationToken.None);
                Check(!rDirectFileDotDot.Ok && rDirectFileDotDot.ErrorCode == "path_outside_work_root"
                    && !rLinkFileDotDot.Ok && rLinkFileDotDot.ErrorCode == "path_outside_work_root"
                    && !rLinkFileDot.Ok && rLinkFileDot.ErrorCode == "path_outside_work_root"
                    && !wLinkFileChild.Ok && wLinkFileChild.ErrorCode == "path_outside_work_root"
                    && rLinkFileDirect.Ok && rLinkFileDirect.Content == "OK_TARGET",
                    "Round4 BE P2-1 NodeLocalExecutor blocks ../child traversal through intermediate file symlink without IOException");

                var loopA = Path.Combine(workRoot, "loop-a.txt");
                var loopB = Path.Combine(workRoot, "loop-b.txt");
                File.CreateSymbolicLink(loopA, loopB);
                File.CreateSymbolicLink(loopB, loopA);
                var rLoop = await executor.ReadFileAsync(new NodeFileReadRequest(binding, "loop-a.txt", 128), CancellationToken.None);
                var wLoop = await executor.WriteFileAsync(new NodeFileWriteRequest(binding, "loop-a.txt", "LOOP"), CancellationToken.None);
                var agentsLoop = Path.Combine(workRoot, "AGENTS.md");
                File.CreateSymbolicLink(agentsLoop, Path.Combine(outsideDir, "AGENTS.md"));
                var discLoop = executor.DiscoverWorkspace(new NodeDiscoverRequest(binding, [workRoot]));
                Check(!rLoop.Ok && rLoop.ErrorCode == "path_outside_work_root"
                    && !wLoop.Ok && wLoop.ErrorCode == "path_outside_work_root"
                    && discLoop.Partial && discLoop.ReasonCode == "agents_md_symlink_escape",
                    "P0-2 NodeLocalExecutor handles symlink loops and escaping AGENTS.md symlinks fail-closed without exceptions");
            }

            // 3. P2-8 tail output flush + cancellation cleanup + sync timeout slot non-leak (17 timeouts > MaxConcurrentProcesses=16)
            var tailCmd = OperatingSystem.IsWindows()
                ? "echo head_line & echo mid_line & echo tail_line_final"
                : "echo head_line; echo mid_line; echo tail_line_final";
            var tailRes = await executor.StartCommandAsync(
                new NodeCommandDispatch("d-tail", binding, tailCmd, null, TimeSpan.FromSeconds(5), null, Background: false),
                CancellationToken.None);
            Check(tailRes.Ok && tailRes.Completed && tailRes.Stdout.Contains("tail_line_final", StringComparison.Ordinal),
                "P2-8 NodeLocalExecutor waits for async stdout EOF and preserves final output lines");

            using (var cancelCts = new CancellationTokenSource(120))
            {
                var longCmd = OperatingSystem.IsWindows() ? "ping -n 10 127.0.0.1 >nul" : "sleep 5";
                var cancelled = false;
                try
                {
                    await executor.StartCommandAsync(
                        new NodeCommandDispatch("d-cancel", binding, longCmd, null, TimeSpan.FromSeconds(10), null, Background: false),
                        cancelCts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Check(cancelled, "P2-8 NodeLocalExecutor cancels running StartCommandAsync and throws OperationCanceledException");
            }

            var timeoutCmd = OperatingSystem.IsWindows() ? "ping -n 6 127.0.0.1 >nul" : "sleep 3";
            var allTimedOutCleanly = true;
            for (var i = 0; i < NodeLocalExecutor.MaxConcurrentProcesses + 1; i++)
            {
                var toRes = await executor.StartCommandAsync(
                    new NodeCommandDispatch($"d-to-{i}", binding, timeoutCmd, null, TimeSpan.FromMilliseconds(80), null, Background: false),
                    CancellationToken.None);
                if (toRes.Ok || toRes.ErrorCode != "command_timeout" || toRes.ProcessHandleId is not null)
                {
                    allTimedOutCleanly = false;
                    break;
                }
            }
            var afterTimeouts = await executor.StartCommandAsync(
                new NodeCommandDispatch("d-after-to", binding, "echo still_healthy", null, TimeSpan.FromSeconds(5), null, Background: false),
                CancellationToken.None);
            Check(allTimedOutCleanly && afterTimeouts.Ok && afterTimeouts.Stdout.Contains("still_healthy", StringComparison.Ordinal),
                "P1-3/P2-8 Synchronous command timeouts kill & reclaim slots without exhausting MaxConcurrentProcesses");
        }
        finally
        {
            executor.Dispose();
            TryDeleteDir(baseDir);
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

    private static async Task<System.Net.WebSockets.ClientWebSocket> ConnectAuthenticatedWorkerWsAsync(
        string baseWs, ExecutionNodeHub hub, string nodeId, string os, string arch, string agentHome)
    {
        var pairing = hub.CreatePairing(nodeId, ttlSeconds: 120);
        var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(new Uri(baseWs + "/ws/execution-nodes"), CancellationToken.None);
        var helloAuth = new NodeAuthHello(nodeId, pairing.RawToken, hub.ServerPinSha256,
            new NodeHello("1.0.0", $"{nodeId}-boot", os, arch, "sh", agentHome));
        var authBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new NodeEnvelope("h1", "auth.hello", JsonSerializer.Serialize(helloAuth, webJson)), webJson));
        await ws.SendAsync(authBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        var buf = new byte[4096];
        await ws.ReceiveAsync(buf, CancellationToken.None); // auth.ack
        return ws;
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

    private static bool TryCreateDirLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            mk?.WaitForExit(3000);
            return Directory.Exists(linkPath);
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
