using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunPhaseEExecutionNodeScenarioAsync()
    {
        Section("S178 Phase E 远端 .NET 10 NativeAOT Execution Node 全链路 · 默认关闭 · 一次配对 · Kill 熔断");

        var openAiPort = FreePort(17978);
        var botWsPort = FreePort(13178);
        var panelPort = FreePort(18378);
        const string adminToken = SyntheticZbaAdminToken;
        var dataDir = NewDataDir("s178");
        var nodeWorkRoot = Path.Combine(dataDir, "remote-work");
        Directory.CreateDirectory(nodeWorkRoot);
        File.WriteAllText(Path.Combine(nodeWorkRoot, "remote.txt"), "S178_REMOTE_PROOF_VALUE");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.RawMessageSelector = payload =>
        {
            var raw = payload?.ToJsonString() ?? string.Empty;
            if (!raw.Contains("S178_REMOTE_PROOF_VALUE", StringComparison.Ordinal))
            {
                return new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.Empty,
                    ["tool_calls"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = "call_s178_1",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "read",
                                ["arguments"] = """{"path":"remote.txt"}""",
                            }
                        }
                    }
                };
            }
            return new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = "S178_REMOTE_VERIFIED",
            };
        };

        Dictionary<string, string> BuildEnv(bool nodesEnabled)
        {
            var env = new Dictionary<string, string>
            {
                ["BOTAGENT_DATA_DIR"] = dataDir,
                ["BOTAGENT_API_KEY"] = "sk-mock",
                ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
                ["BOTAGENT_MODEL"] = "mock-model",
                ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
                ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
                ["BOTAGENT_QQ_UIN"] = "10001",
                ["BOTAGENT_WHITELIST"] = "10005",
                ["BOTAGENT_AGENT_SERVER"] = "1",
                ["BOTAGENT_AGENT_SERVER_TOOLS"] = "read,write,bash",
                ["BOTAGENT_SPLIT_REPLIES"] = "0",
                ["BOTAGENT_STICKERS"] = "0",
                ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
                ["BOTAGENT_ZBA_TOKEN"] = adminToken,
            };
            if (nodesEnabled)
            {
                env["BOTAGENT_EXECUTION_NODES_ENABLED"] = "1";
            }
            return env;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var root = $"http://127.0.0.1:{panelPort}/zba/v1";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        // 1. Default-disabled check (no BOTAGENT_EXECUTION_NODES_ENABLED)
        using (var botDisabled = StartBot(BuildEnv(nodesEnabled: false)))
        {
            await WaitForPortAsync(panelPort, cts.Token, botDisabled);
            var listOff = await ZbaAsync(http, "GET", root + "/execution-nodes", adminToken);
            var pairOff = await ZbaAsync(http, "POST", root + "/execution-nodes/pairings", adminToken,
                """{"nodeId":"s178-node","idempotencyKey":"s178-pair-off"}""");
            Check("★ Phase E 默认关闭时 GET /execution-nodes 返回 enabled=false 且 POST /pairings 拒绝 (403)",
                listOff.Status == 200
                && !JsonDocument.Parse(listOff.Body).RootElement.GetProperty("enabled").GetBoolean()
                && pairOff.Status == 403
                && pairOff.Body.Contains("execution_nodes_disabled", StringComparison.Ordinal),
                $"list={listOff.Body}, pair={pairOff.Body}");
        }

        // 2. Enabled Host + live out-of-process Worker
        var nodeDll = ResolveExecutionNodeDll();
        using var botEnabled = StartBot(BuildEnv(nodesEnabled: true));
        await WaitForPortAsync(panelPort, cts.Token, botEnabled);

        var pairResp = await ZbaAsync(http, "POST", root + "/execution-nodes/pairings", adminToken,
            """{"nodeId":"s178-node","ttlSeconds":120,"idempotencyKey":"s178-pair-on"}""");
        Check("★ 启用状态下签发一次性配对口令与 Server Pin 成功", pairResp.Status == 200, pairResp.Body);
        var pairDoc = JsonDocument.Parse(pairResp.Body).RootElement;
        var pairingToken = pairDoc.GetProperty("pairingToken").GetString()!;
        var serverPin = pairDoc.GetProperty("serverPinSha256").GetString()!;

        using var workerProc = Process.Start(new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList =
            {
                nodeDll,
                "--url", $"ws://127.0.0.1:{panelPort}/ws/execution-nodes",
                "--node-id", "s178-node",
                "--pairing-token", pairingToken,
                "--server-pin", serverPin,
                "--work-root", nodeWorkRoot,
            },
        }) ?? throw new InvalidOperationException("Failed to start BotAgent.ExecutionNode worker process");

        try
        {
            await WaitUntilAsync(async () =>
            {
                var st = await ZbaAsync(http, "GET", root + "/execution-nodes", adminToken);
                if (st.Status != 200) return false;
                var items = JsonDocument.Parse(st.Body).RootElement.GetProperty("items");
                return items.GetArrayLength() == 1 && items[0].GetProperty("connected").GetBoolean();
            }, TimeSpan.FromSeconds(15));

            var nodesNow = await ZbaAsync(http, "GET", root + "/execution-nodes", adminToken);
            Check("★ 独立 Worker 进程通过反向 WS + Server Pin 上线并注册 node:s178-node",
                nodesNow.Status == 200
                && nodesNow.Body.Contains("\"targetId\":\"node:s178-node\"", StringComparison.Ordinal)
                && nodesNow.Body.Contains("\"connected\":true", StringComparison.Ordinal),
                nodesNow.Body);

            // Create WorkConsole session targeting node:s178-node and run tool call end-to-end
            var createSess = await ZbaAsync(http, "POST", root + "/agent/sessions", adminToken,
                """{"title":"S178 Remote Session","targetId":"node:s178-node","idempotencyKey":"s178-sess-1"}""");
            Check("★ 创建绑定 node:s178-node 的 WorkConsole 会话成功", createSess.Status == 200, createSess.Body);
            var sessionId = JsonDocument.Parse(createSess.Body).RootElement.GetProperty("sessionId").GetString()!;

            var promptRes = await ZbaAsync(http, "POST", root + $"/agent/sessions/{sessionId}/prompt", adminToken,
                """{"text":"read remote.txt on remote node","idempotencyKey":"s178-prompt-1"}""");
            Check("★ 向远端目标会话发起 prompt 成功", promptRes.Status == 200, promptRes.Body);

            await WaitUntilAsync(() =>
                DbProbe.Count(dataDir, $"SELECT COUNT(*) FROM agent_rollout_entries WHERE session_id='{sessionId}' AND kind='assistant_message';") >= 1,
                TimeSpan.FromSeconds(25));

            var rollout = await ZbaAsync(http, "GET", root + $"/agent/sessions/{sessionId}/rollout?limit=50", adminToken);
            Check("★ 真宿主经由 RemoteNodeExecutionTarget 读取远端文件并回填 S178_REMOTE_VERIFIED",
                rollout.Status == 200
                && rollout.Body.Contains("S178_REMOTE_PROOF_VALUE", StringComparison.Ordinal)
                && rollout.Body.Contains("S178_REMOTE_VERIFIED", StringComparison.Ordinal),
                rollout.Body);

            // Kill switch
            var killRes = await ZbaAsync(http, "POST", root + "/execution-nodes/s178-node/kill", adminToken,
                """{"idempotencyKey":"s178-kill-1"}""");
            Check("★ POST /execution-nodes/{nodeId}/kill 触发熔断成功",
                killRes.Status == 200 && killRes.Body.Contains("\"ok\":true", StringComparison.Ordinal), killRes.Body);

            var exited = workerProc.WaitForExit(5000);
            Check("★ Worker 进程收到 kill 帧后优雅退出且远端目标下线", exited && workerProc.ExitCode == 0);
        }
        finally
        {
            try { if (!workerProc.HasExited) workerProc.Kill(true); } catch { /* ignore */ }
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(100);
        }
    }

    private static string ResolveExecutionNodeDll()
    {
        foreach (var config in new[] { "Release", "Debug" })
        {
            var candidate = Path.Combine(RepoRoot, "tools", "BotAgent.ExecutionNode", "bin", config, "net10.0", "BotAgent.ExecutionNode.dll");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("找不到 BotAgent.ExecutionNode.dll，请先 dotnet build tools/BotAgent.ExecutionNode -c Release");
    }
}
