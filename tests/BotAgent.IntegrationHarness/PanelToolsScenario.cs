using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// S46 面板「工具目录」只读端点（通用 Agent 平台 · 批次 A5）。
///
/// 钉三件事：
///   · 端点**只读**（POST 打不中它 —— 它不在任何写路径上）；
///   · 形状对得上（26 条 = 聊天 10 + QQ 动作 10 + 服务器 6；执行者四家；高风险带例外标注）；
///   · 它读的是**当前策略**而不是写死的表 —— 面板上改一个开关，allowed/needsApproval 跟着变，
///     否则这一页会变成又一份会过期的清单。
/// </summary>
public static partial class Program
{
    private static async Task RunPanelToolsScenarioAsync()
    {
        Section("S46 面板工具目录（只读端点 / 策略跟随 / 高风险例外）");

        var openAiPort = FreePort(17886);
        var botWsPort = FreePort(13106);
        var healthPort = FreePort(18156);
        const long groupId = 66846;

        var dataDir = NewDataDir("s46");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = groupId.ToString(),
            ["BOTAGENT_HEALTH_PORT"] = healthPort.ToString(),
            ["BOTAGENT_PANEL_TOKEN"] = "",
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
            ["BOTAGENT_ZBA_READ_TOKEN"] = SyntheticZbaReadToken,
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WaitForBusinessReadyAsync(healthPort, cts.Token, bot);

        var panel = $"http://127.0.0.1:{healthPort}";

        // Verify retired legacy panel auth & routes all return 404.
        foreach (var (method, legacyPath) in new (string Method, string Path)[]
        {
            ("POST", "/api/auth/login"),
            ("POST", "/api/auth/change-password"),
            ("GET", "/api/tools"),
            ("GET", "/api/dashboard"),
            ("GET", "/api/settings"),
        })
        {
            var retired = method == "POST"
                ? (await PostJsonAsync(panel + legacyPath, "{}")).Code
                : (await HttpGetAsync(panel + legacyPath)).Status;
            Check($"已退役旧路由返回 404（{method} {legacyPath}）", retired == 404, $"HTTP {retired}");
        }

        var (anonymousCode, _) = await ZbaRequestAsync(healthPort, "GET", "/ops/tools", token: null);
        Check("未认证读取 ZBA 工具目录返回 401", anonymousCode == 401, $"HTTP {anonymousCode}");

        var (code, body) = await ZbaOpsGetAsync(healthPort, "/tools", SyntheticZbaReadToken);
        var root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        var tools = root["tools"] as JsonArray ?? new JsonArray();
        Check("GET /zba/v1/ops/tools 可读（只读端点）", code == 200 && root["count"] is not null, $"HTTP {code} {body[..Math.Min(80, body.Length)]}");

        Check("★ 目录条数 = 40（聊天 24 / QQ 动作 10 / 服务器 6）",
            root["count"]?.GetValue<int>() == 40 && tools.Count == 40
            && root["chatCount"]?.GetValue<int>() == 24 && root["qqCount"]?.GetValue<int>() == 10
            && root["serverCount"]?.GetValue<int>() == 6,
            $"count={root["count"]} tools={tools.Count} chat={root["chatCount"]} qq={root["qqCount"]} server={root["serverCount"]}");

        Check("★ 目录自检全绿（缺执行者 / 孤儿执行者 / 缺例外说明 / 重名 四张表都空）",
            root["healthy"]?.GetValue<bool>() == true
            && (root["missingExecutors"] as JsonArray)?.Count == 0
            && (root["unusedExecutors"] as JsonArray)?.Count == 0
            && (root["missingExceptions"] as JsonArray)?.Count == 0
            && (root["duplicateIds"] as JsonArray)?.Count == 0,
            $"healthy={root["healthy"]} 缺执行者={root["missingExecutors"]} 孤儿={root["unusedExecutors"]}"
            + $" 缺例外={root["missingExceptions"]} 重名={root["duplicateIds"]}");

        Check("执行者登记 = 10 家（含已采用研究、文档、纪要、知识库、定时、待办包）", (root["executors"] as JsonArray)?.Count == 10,
            (root["executors"] as JsonArray)?.ToJsonString() ?? "(没有 executors)");

        // #115：统一查询面（内建 + MCP 同表）。count 仍是内建 40 —— MCP 单列，
        // 否则“发现到一个 MCP 服务器”看起来会像“内建能力目录多了一条”。
        var inventory = root["inventory"] as JsonObject;
        var inventoryEntries = inventory?["entries"] as JsonArray;
        Check("★ /zba/v1/ops/tools 带统一查询面（内建 40 + MCP 分列，无重名）",
            inventory is not null
            && inventory["builtin"]?.GetValue<int>() == 40
            && inventory["host"]?.GetValue<int>() == 24
            && inventory["plugin"]?.GetValue<int>() == 16
            && inventory["mcp"]?.GetValue<int>() == 0
            && inventory["total"]?.GetValue<int>() == 40
            && (inventory["duplicates"] as JsonArray)?.Count == 0
            && inventoryEntries?.Count == 40
            && inventoryEntries.Count(entry => entry?["origin"]?.GetValue<string>() == "Builtin") == 24
            && inventoryEntries.Count(entry => entry?["origin"]?.GetValue<string>() == "Plugin") == 16,
            inventory?.ToJsonString() ?? "(没有 inventory)");

        JsonObject? Find(string id) => tools.FirstOrDefault(n => n?["id"]?.GetValue<string>() == id) as JsonObject;

        Check("研究工具来自同一个已采用插件执行者，不走聊天占位路径",
            new[] { "web.search", "web.read" }.All(id => Find(id) is { } tool
                && tool["origin"]?.GetValue<string>() == "Plugin"
                && tool["providerId"]?.GetValue<string>() == "preset.feature.websearch"
                && tool["executor"]?.GetValue<string>() == "research.actions")
            && (root["executors"] as JsonArray)?.SingleOrDefault(item => item?["id"]?.GetValue<string>() == "research.actions")
                ?["legacyPath"]?.GetValue<bool>() == false);

        Check("qq.like 在目录里（SendMessage / 安全档 / 非聊天族不在这页复述放行口径）",
            Find("qq.like") is { } like
            && like["category"]?.GetValue<string>() == "SendMessage"
            && like["defaultPolicy"]?.GetValue<string>() == "SafeTierWhenEmpty"
            && like["allowlisted"] is null,
            Find("qq.like")?.ToJsonString() ?? "(没有 qq.like)");

        Check("★ bash 是高风险类别（FileOrShell）且带**显式例外标注**（不靠“没人发现”）",
            Find("bash") is { } bash
            && bash["category"]?.GetValue<string>() == "FileOrShell"
            && bash["highRisk"]?.GetValue<bool>() == true
            && !string.IsNullOrWhiteSpace(bash["exception"]?.GetValue<string>()),
            Find("bash")?.ToJsonString() ?? "(没有 bash)");

        Check("★ 聊天那 10 条都在（含 chat.reply / web.search / voice.speak / demo.echo / ask.question）",
            new[] { "chat.reply", "web.search", "web.read", "music.listen", "music.share", "voice.speak", "sticker.send", "poke.send", "demo.echo", "ask.question" }
                .All(id => Find(id) is not null && Find(id)!["allowlisted"] is not null),
            string.Join(",", tools.Select(t => t?["id"]?.GetValue<string>())));

        // ── 策略跟随（这一页必须读**当前**策略，而不是写死的表）──
        Check("默认：语音关 → voice.speak 未放行",
            Find("voice.speak")?["allowlisted"]?.GetValue<bool>() == false,
            Find("voice.speak")?.ToJsonString() ?? "(没有 voice.speak)");

        var (setCode, _, _) = await ZbaSetAsync(healthPort, "voice", ("enableVoice", true));
        Check("面板能打开「语音」开关", setCode == 200, $"HTTP {setCode}");

        var (_, afterBody) = await ZbaOpsGetAsync(healthPort, "/tools", SyntheticZbaReadToken);
        var after = JsonNode.Parse(afterBody) as JsonObject ?? new JsonObject();
        var afterTools = after["tools"] as JsonArray ?? new JsonArray();
        JsonObject? FindAfter(string id) => afterTools.FirstOrDefault(n => n?["id"]?.GetValue<string>() == id) as JsonObject;
        Check("★ 开关打开后 voice.speak 变放行（读的是当前策略，不是写死的表）",
            FindAfter("voice.speak")?["allowlisted"]?.GetValue<bool>() == true,
            FindAfter("voice.speak")?.ToJsonString() ?? "(没有 voice.speak)");

        var (apprCode, _, _) = await ZbaSetAsync(healthPort, "behavior", ("enableApprovals", true));
        Check("面板能打开「人工审批」开关", apprCode == 200, $"HTTP {apprCode}");

        var (_, apprBody) = await ZbaOpsGetAsync(healthPort, "/tools", SyntheticZbaReadToken);
        var apprTools = (JsonNode.Parse(apprBody) as JsonObject)?["tools"] as JsonArray ?? new JsonArray();
        // ── 批次 I（面板审批卡）：ZBA 只读令牌拒批 + 只读形状 ──
        var (readOnlyDecideCode, _) = await ZbaDecideApprovalAsync(healthPort, "ABC234", true, SyntheticZbaReadToken);
        Check("★★ 只读 ZBA 令牌禁止裁决审批（403）",
            readOnlyDecideCode == 403,
            $"HTTP {readOnlyDecideCode}");

        var (listCode, listBody) = await ZbaListApprovalsAsync(healthPort, SyntheticZbaReadToken);
        var listArr = JsonNode.Parse(listBody) as JsonArray;
        Check("★ GET /zba/v1/approvals 可读",
            listCode == 200 && listArr is not null,
            $"HTTP {listCode} {listBody[..Math.Min(160, listBody.Length)]}");

        // 审批关着 → 也不许批（403 approvals_disabled）
        var (offCode, _, _) = await ZbaSetAsync(healthPort, "behavior", ("enableApprovals", false));
        Check("面板能关掉人工审批", offCode == 200, $"HTTP {offCode}");
        var (offDecideCode, offDecideBody) = await ZbaDecideApprovalAsync(healthPort, "ABC234", true);
        Check("★★ 审批关着 → 面板审批被拒（403 approvals_disabled）",
            offDecideCode == 403 && offDecideBody.Contains("approvals_disabled"),
            $"HTTP {offDecideCode} {offDecideBody[..Math.Min(120, offDecideBody.Length)]}");

        Check("★ 打开审批后 demo.echo 变成“需审批且已放行”（固定假工具那一路）",
            apprTools.FirstOrDefault(n => n?["id"]?.GetValue<string>() == "demo.echo") is JsonObject echo
            && echo["needsApproval"]?.GetValue<bool>() == true && echo["allowlisted"]?.GetValue<bool>() == true,
            apprTools.FirstOrDefault(n => n?["id"]?.GetValue<string>() == "demo.echo")?.ToJsonString() ?? "(没有 demo.echo)");

        // ── 只读性：POST 打不中这条路由（它只注册了 GET）──
        var sessionPolicy = (JsonNode.Parse(apprBody) as JsonObject)?["sessionPolicy"] as JsonObject;
        Check("★ /zba/v1/ops/tools 带了会话级权限元数据（计数，不含 key）",
            sessionPolicy?["available"]?.GetValue<bool>() == true
            && sessionPolicy["sessions"] is not null
            && sessionPolicy["official"]?.GetValue<int>() + sessionPolicy["private"]?.GetValue<int>()
               == sessionPolicy["sessions"]?.GetValue<int>(),
            sessionPolicy?.ToJsonString() ?? "(没有 sessionPolicy)");

        var (postCode, _) = await ZbaOpsPostAsync(healthPort, "/tools", "{}");
        Check("★ 这个端点只读：POST 打不中（405），面板改不了任何东西",
            postCode == 405, $"HTTP {postCode}");

        var (healthCode, _) = await HttpGetAsync($"{panel}/healthz");
        var (traceJsCode, _) = await HttpGetAsync($"{panel}/trace.js");
        Check("★ 旧追踪页脚本已移除（S6）", traceJsCode == 404, $"HTTP {traceJsCode}");
        var (traceCssCode, _) = await HttpGetAsync($"{panel}/trace.css");
        Check("旧追踪页样式已移除（S6）", traceCssCode == 404, $"HTTP {traceCssCode}");
        var (dashCode, dashBody) = await ZbaOpsGetAsync(healthPort, "/dashboard", SyntheticZbaReadToken);
        var dashRoot = JsonNode.Parse(dashBody) as JsonObject ?? new JsonObject();
        Check("★ /zba/v1/ops/dashboard 一屏给全（运行 / 延迟 / 内存 / 工具 / 权限 / 轨迹，全是只读汇总）",
            dashCode == 200 && dashRoot["uptimeSeconds"] is not null && dashRoot["latencyMs"] is not null
            && (dashRoot["tools"] as JsonObject)?["total"]?.GetValue<int>() == 40
            && (dashRoot["memory"] as JsonObject)?["usedBytes"] is not null
            && (dashRoot["traces"] as JsonObject)?["capacity"]?.GetValue<int>() == 50,
            $"HTTP {dashCode} {dashBody[..Math.Min(160, dashBody.Length)]}");
        var (dashJsCode, _) = await HttpGetAsync($"{panel}/dash.js");
        Check("旧仪表盘脚本已移除（S6）", dashJsCode == 404, $"HTTP {dashJsCode}");

        var (tracesCode, tracesBody) = await ZbaListTracesAsync(healthPort, 20, SyntheticZbaReadToken);
        var tracesRoot = JsonNode.Parse(tracesBody) as JsonObject ?? new JsonObject();
        Check("★ /zba/v1/traces 可读（一轮一条轨迹，容量 50，可空）",
            tracesCode == 200 && (tracesRoot["cache"] as JsonObject)?["capacity"]?.GetValue<int>() == 50,
            $"HTTP {tracesCode} {tracesBody[..Math.Min(120, tracesBody.Length)]}");

        Check("全程没把机器人搞崩（还能正常应答）", healthCode == 200, $"healthz HTTP {healthCode}");
    }
}
