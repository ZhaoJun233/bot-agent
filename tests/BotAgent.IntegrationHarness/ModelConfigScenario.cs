using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// S21 模型接口保存与采用（Strict ZBA 端点校验 + 热生效 + 密钥请求级现取，不回滚）。
///
/// 以前通过旧版 /api/settings 可直接覆盖本地回环端点；退役后所有修改走 ZBA Strict 合同：
/// 未在 registered.providers 登记的端点与回环端点一律在校验/保存阶段拒绝，
/// 已生效端点的模型名、API Key、快速档与思考深度变更仍热生效且重启不回滚。
/// </summary>
public static partial class Program
{
    private static async Task RunModelConfigScenarioAsync()
    {
        Section("S21 模型接口保存与采用（ZBA Strict 校验 + 热生效 + 密钥不落库明文配置）");

        var openAiPortA = FreePort(17825);
        var botWsPort = FreePort(13033);
        var panelPort = FreePort(18096);
        const long groupId = 66691;
        var dataDir = NewDataDir("s21");

        using var openAiA = new MockOpenAi(openAiPortA);
        openAiA.Start();

        var env = new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-from-env",
            ["BOTAGENT_BASE_URL"] = openAiA.BaseUrl,
            ["BOTAGENT_MODEL"] = "model-from-env",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = groupId.ToString(),
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
            ["BOTAGENT_ZBA_READ_TOKEN"] = SyntheticZbaReadToken,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var bot = StartBot(env);
        await WaitForPortAsync(botWsPort, cts.Token, bot);
        await WaitForPortAsync(panelPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await WaitUntilAsync(() => bot.OutputLines.Any(l => l.Contains("已启动")), TimeSpan.FromSeconds(20));

        var (retiredGetCode, _) = await HttpGetAsync($"http://127.0.0.1:{panelPort}/api/settings");
        Check("已退役 GET /api/settings 返回 404", retiredGetCode == 404, $"HTTP {retiredGetCode}");
        var (retiredPostCode, _) = await PostJsonAsync($"http://127.0.0.1:{panelPort}/api/settings", "{\"model\":\"must-not-save\"}");
        Check("已退役 POST /api/settings 返回 404", retiredPostCode == 404, $"HTTP {retiredPostCode}");

        var (anonReadCode, _) = await ZbaRequestAsync(panelPort, "POST", "/configuration/read", token: null, jsonBody: """{"kind":1}""");
        Check("未认证读取 ZBA 配置返回 401", anonReadCode == 401, $"HTTP {anonReadCode}");
        var (wrongReadCode, _) = await ZbaRequestAsync(panelPort, "POST", "/configuration/read", token: "synthetic-wrong-zba-token", jsonBody: """{"kind":1}""");
        Check("错误 ZBA 令牌读取配置返回 401", wrongReadCode == 401, $"HTTP {wrongReadCode}");
        var (readOnlyWriteCode, _, _) = await ZbaSaveSectionAsync(panelPort, "model",
            new JsonObject { ["model"] = ZbaFieldSet("must-not-save") }, token: SyntheticZbaReadToken);
        Check("只读 ZBA 令牌禁止保存配置（403）", readOnlyWriteCode == 403, $"HTTP {readOnlyWriteCode}");

        async Task<(int Status, string Body, JsonObject? Node)> ValidateModelUrlAsync(string candidateUrl)
        {
            var (_, readBody) = await ZbaReadConfigAsync(panelPort);
            var readNode = JsonNode.Parse(readBody) as JsonObject
                ?? throw new InvalidOperationException("configuration read returned non-object");
            var payload = new JsonObject
            {
                ["contractRevision"] = readNode["contractRevision"]?.GetValue<string>() ?? "cfg-0.3.3",
                ["expectedVersion"] = readNode["version"]?.DeepClone(),
                ["changes"] = new JsonObject
                {
                    ["model"] = new JsonObject { ["modelBaseUrl"] = ZbaFieldSet(candidateUrl) }
                },
                ["secrets"] = new JsonArray()
            };
            var (status, body) = await ZbaRequestAsync(panelPort, "POST", "/capabilities/validate",
                SyntheticZbaAdminToken, payload.ToJsonString());
            return (status, body, JsonNode.Parse(body) as JsonObject);
        }

        // ---- 1) 起点：环境变量的值与来源都要如实报出来 ----
        var (s0, body0) = await ZbaReadConfigAsync(panelPort);
        Check("初始配置来自环境变量（ZBA 能看见来源与有效状态）",
            s0 == 200
            && !string.IsNullOrWhiteSpace(ZbaReadSettingString(body0, "model", "modelBaseUrl"))
            && ZbaReadSettingSource(body0, "model", "modelBaseUrl") == 4
            && ZbaReadSettingSource(body0, "model", "model") == 4
            && ZbaReadSecretConfigured(body0, 0) == true
            && ZbaReadSecretSource(body0, 0) == 2,
            $"baseUrl={ZbaReadSettingString(body0, "model", "modelBaseUrl") ?? "(null)"} urlSrc={ZbaReadSettingSource(body0, "model", "modelBaseUrl")} modelSrc={ZbaReadSettingSource(body0, "model", "model")} secretCfg={ZbaReadSecretConfigured(body0, 0)} secretSrc={ZbaReadSecretSource(body0, 0)}");

        openAiA.EnqueueReply("""{"suitability": 90, "reply": "旧中转回答"}""");
        await protocol.SendGroupMessageAsync(groupId, 20001, "小明", "会不会走旧中转", 51001, mentionBot: true, ct: cts.Token);
        var usedA = await WaitUntilAsync(() => openAiA.Requests.Count > 0, TimeSpan.FromSeconds(25));
        Check("改之前请求确实发给环境变量里的 A", usedA, $"A 收到 {openAiA.Requests.Count} 次");

        // ---- 2) ZBA Strict 校验：登记受信任公开 HTTPS 端点 vs 未登记 / 回环 / 非法 URL ----
        var regPublic = new JsonObject
        {
            ["plugins"] = new JsonArray(),
            ["policies"] = new JsonArray(),
            ["providers"] = new JsonArray(new JsonObject
            {
                ["key"] = "provider-public",
                ["operation"] = 1,
                ["changes"] = new JsonObject
                {
                    ["nameRaw"] = ZbaFieldSet("provider-public"),
                    ["priority"] = ZbaFieldSet(20),
                    ["baseUrl"] = ZbaFieldSet("https://example.com/v1"),
                    ["modelName"] = ZbaFieldSet("model-from-panel"),
                    ["enabled"] = ZbaFieldSet(false),
                    ["credential"] = new JsonObject { ["kind"] = 1 },
                    ["protocol"] = new JsonObject { ["kind"] = 0 },
                    ["options"] = new JsonObject { ["kind"] = 0 },
                },
            }),
        };
        var (regCode, regBody, _) = await ZbaSaveSectionAsync(panelPort, "registered", regPublic);
        Check("ZBA 登记托管公开 HTTPS 端点成功", regCode == 200, $"HTTP {regCode} {Truncate(regBody, 240)}");

        var (validUrlCode, validUrlBody, validUrlNode) = await ValidateModelUrlAsync("https://example.com/v1");
        Check("★ 已登记公开 HTTPS 端点通过 ZBA capabilities/validate",
            validUrlCode == 200 && validUrlNode?["code"]?.GetValue<int>() == 0,
            $"HTTP {validUrlCode} {Truncate(validUrlBody, 200)}");

        var (unregCode, unregBody, unregNode) = await ValidateModelUrlAsync("https://unregistered.example.com/v1");
        Check("★ 未登记公开 HTTPS 端点被 Strict 门禁拒绝（endpoint_authorization_required）",
            unregCode == 400 && (unregNode?["errors"] as JsonArray)?.OfType<JsonObject>()
                .Any(e => e["code"]?.GetValue<string>() == "endpoint_authorization_required") == true,
            $"HTTP {unregCode} {Truncate(unregBody, 200)}");

        var (badUrlCode, _, _) = await ZbaSetAsync(panelPort, "model", ("modelBaseUrl", "不是个地址"));
        Check("★ 非法 Base URL 返回 400（不会把配置写坏到连不上模型）", badUrlCode == 400, badUrlCode.ToString());
        var (unauthUrlCode, _, _) = await ZbaSetAsync(panelPort, "model", ("modelBaseUrl", "http://127.0.0.1:19999/v1"));
        Check("★ 未授权回环 Base URL 被 Strict 门禁拒绝（400）", unauthUrlCode == 400, unauthUrlCode.ToString());

        // ---- 3) 面板保存新模型名 + 新密钥（保持已授权端点 A）并立即热生效 ----
        var newKey = "sk-panel-123456789";
        var (saveModelCode, saveModelBody, saveModelNode) = await ZbaSaveSectionAsync(
            panelPort,
            "model",
            new JsonObject
            {
                ["model"] = ZbaFieldSet("model-from-panel"),
            },
            new JsonArray(ZbaSecretReplace(0, newKey)));
        Check("面板保存模型接口（200）", saveModelCode == 200, $"HTTP {saveModelCode} {Truncate(saveModelBody, 200)}");
        var modelSteps = (saveModelNode?["receipt"]?["steps"] as JsonArray)?.OfType<JsonObject>().ToList()
            ?? new List<JsonObject>();
        Check("★ 绑定变更后模型投影当场 Applied（不再报需重启）",
            saveModelNode?["receipt"]?["commitState"]?.GetValue<int>() == 1
            && modelSteps.Any(step => step["step"]?.GetValue<int>() == 2 && step["state"]?.GetValue<int>() == 1),
            string.Join(",", modelSteps.Select(step => step["step"]?.ToJsonString() + ":" + step["state"]?.ToJsonString())));

        openAiA.ClearRequests();
        openAiA.EnqueueReply("""{"suitability": 90, "reply": "面板密钥当场生效"}""");
        await protocol.SendGroupMessageAsync(groupId, 20001, "群友A", "synthetic binding switched", 51002, mentionBot: true, ct: cts.Token);
        var switchedToPanel = await WaitUntilAsync(() => openAiA.Requests.Any(request => UserTexts(request)
            .Any(text => text.Contains("synthetic binding switched"))), TimeSpan.FromSeconds(25));
        var switchedIndex = Enumerable.Range(0, openAiA.Requests.Count).LastOrDefault(index => UserTexts(openAiA.Requests[index])
            .Any(text => text.Contains("synthetic binding switched")), -1);
        var switchedModel = switchedIndex >= 0 ? openAiA.Requests[switchedIndex]["model"]?.GetValue<string>() : null;
        var switchedAuthorization = switchedIndex >= 0 ? openAiA.RequestAuthorizations[switchedIndex] : null;
        Check("★ 不重启立刻走面板填的新密钥与新模型",
            switchedToPanel,
            $"requests={openAiA.Requests.Count}");
        Check("★ 新请求带的是面板里填的新密钥",
            switchedAuthorization?.Contains(newKey, StringComparison.Ordinal) == true,
            switchedAuthorization is null ? "no authorization header" : "authorization presence only");
        Check("★ 新请求用的是面板里填的模型名", switchedModel == "model-from-panel", "model equality only");

        // ---- 4) 落库与“密钥不落 settings” ----
        await Task.Delay(700);
        var settingsJson = DbProbe.Text(dataDir, "SELECT json FROM settings WHERE id = 1") ?? string.Empty;
        var secretsValue = DbProbe.Text(dataDir, "SELECT value FROM secrets WHERE name = 'apiKey'") ?? string.Empty;
        Check("面板改的模型名写进了配置（重启不回滚）",
            settingsJson.Contains("model-from-panel"),
            Truncate(settingsJson, 300));
        Check("★ 密钥**没有**写进配置（那份配置会被贴出来排障）",
            !settingsJson.Contains(newKey) && !settingsJson.Contains(oldKeyFromEnvPlaceholder()),
            Truncate(settingsJson, 300));
        Check("★ 密钥单独存在 secrets 表里", secretsValue.Contains(newKey), Truncate(secretsValue, 200));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(DbProbe.DbPath(dataDir));
            Check("库文件权限是 600（里面装着密钥）",
                mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), mode.ToString());
        }

        var (_, body1) = await ZbaReadConfigAsync(panelPort);
        Check("面板只回显来源元数据（不回显明文密钥）",
            !body1.Contains(newKey)
            && ZbaReadSecretConfigured(body1, 0) == true
            && ZbaReadSecretSource(body1, 0) == 1
            && ZbaReadSettingSource(body1, "model", "model") == 1,
            Truncate(body1, 400));

        await bot.StopAsync();
        await Task.Delay(1200);

        // ---- 5) 重启：面板的值必须压过环境变量（同一份环境变量仍指着 model-from-env + sk-from-env） ----
        openAiA.ClearRequests();
        using (var bot2 = StartBot(env))
        {
            await WaitForPortAsync(botWsPort, cts.Token, bot2);
            await WaitForPortAsync(panelPort, cts.Token, bot2);
            using var protocol2 = new MockProtocol { SelfId = 10001 };
            await protocol2.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await WaitUntilAsync(() => bot2.OutputLines.Any(l => l.Contains("已启动")), TimeSpan.FromSeconds(20));

            openAiA.EnqueueReply("""{"suitability": 90, "reply": "重启后还在面板模型"}""");
            await protocol2.SendGroupMessageAsync(groupId, 20001, "小明", "重启后走哪", 51003, mentionBot: true, ct: cts.Token);
            var stillPanelModel = await WaitUntilAsync(() => openAiA.Requests.Any(r => UserTexts(r).Any(t => t.Contains("重启后走哪"))), TimeSpan.FromSeconds(30));
            var restartIdx = Enumerable.Range(0, openAiA.Requests.Count).LastOrDefault(i => UserTexts(openAiA.Requests[i]).Any(t => t.Contains("重启后走哪")), -1);
            var bootLines = string.Join(" ｜ ", bot2.OutputLines.Where(l => l.Contains("覆盖") || l.Contains("模型")).TakeLast(3));
            Check("★ 重启后依然用面板里的模型与密钥（环境变量不再回滚）",
                stillPanelModel
                && restartIdx >= 0
                && openAiA.Requests[restartIdx]["model"]?.GetValue<string>() == "model-from-panel"
                && openAiA.RequestAuthorizations[restartIdx]?.Contains(newKey, StringComparison.Ordinal) == true,
                $"启动日志：{Truncate(bootLines, 240)}");

            var (hotCode, _, hotNode) = await ZbaSetAsync(panelPort, "model",
                ("model", "model-hot-stable-ref"));
            Check("稳定 DB 引用的模型热更新报告真实 Applied", hotCode == 200
                && (hotNode?["receipt"]?["steps"] as JsonArray)?.OfType<JsonObject>()
                    .Any(step => step["step"]?.GetValue<int>() == 2 && step["state"]?.GetValue<int>() == 1) == true,
                "HTTP/model step flags only");

            openAiA.ClearRequests();
            openAiA.EnqueueReply("""{"suitability":90,"reply":"synthetic stable reply"}""");
            await protocol2.SendGroupMessageAsync(groupId, 20001, "群友A", "synthetic stable model route", 51006, mentionBot: true, ct: cts.Token);
            var usedNewModel = await WaitUntilAsync(() => openAiA.Requests.Any(request => UserTexts(request)
                .Any(text => text.Contains("synthetic stable model route"))), TimeSpan.FromSeconds(25));
            var modelInRequest = openAiA.Requests.LastOrDefault(request => UserTexts(request)
                .Any(text => text.Contains("synthetic stable model route")))?["model"]?.GetValue<string>();
            Check("★ 改完立刻生效：请求里带的是面板里填的新模型名（不用重启）",
                usedNewModel && modelInRequest == "model-hot-stable-ref",
                $"model={modelInRequest ?? "(null)"}");

            var (restoreCode, _, _) = await ZbaSetAsync(panelPort, "model",
                ("model", "model-from-panel"));
            Check("稳定引用恢复原模型后继续原快速档保护", restoreCode == 200, "HTTP status only");

            // ---- 6) 思考档位（快速回复）：开关换轻量模型，且主模型与快速档思考预算独立配置 ----
            var (fastCode, fastBody, _) = await ZbaSetAsync(panelPort, "model",
                ("fastReply", true),
                ("fastModel", "model-fast-x"),
                ("thinkingBudget", "high"),
                ("thinkingCustomBudget", "16384"),
                ("fastThinkingBudget", "custom"),
                ("fastThinkingCustomBudget", "2048"));
            Check("快速档开关能存进面板", fastCode == 200, $"HTTP {fastCode} {Truncate(fastBody, 160)}");

            await Task.Delay(500);
            var (_, settingsFast) = await ZbaReadConfigAsync(panelPort);
            Check("★ 面板回读里有快速档与独立思考档位",
                ZbaReadSettingBool(settingsFast, "model", "fastReply") == true
                && ZbaReadSettingString(settingsFast, "model", "fastModel") == "model-fast-x"
                && ZbaReadSettingString(settingsFast, "model", "thinkingBudget") == "high"
                && ZbaReadSettingString(settingsFast, "model", "fastThinkingBudget") == "custom",
                Truncate(settingsFast, 200));

            openAiA.EnqueueReply("""{"suitability": 90, "reply": "快速档回一句"}""");
            openAiA.ClearRequests();
            await protocol2.SendGroupMessageAsync(groupId, 20001, "小明", "快速档回一句", 51004, mentionBot: true, ct: cts.Token);
            await WaitUntilAsync(() => openAiA.Requests.Any(r => UserTexts(r).Any(t => t.Contains("快速档回一句"))), TimeSpan.FromSeconds(60));
            var fastHit = openAiA.Requests.LastOrDefault(r => UserTexts(r).Any(t => t.Contains("快速档回一句")));
            var fastModelInReq = fastHit?["model"]?.GetValue<string>();
            Check("★★ 快速档开着时聊天请求用的是快速模型（而不是主模型）",
                fastModelInReq == "model-fast-x", $"请求里的 model = {fastModelInReq ?? "(无)"}");
            var fastThinkingTokens = fastHit?["max_thinking_tokens"]?.GetValue<int>();
            Check("★★ 快速档使用独立思考预算（自定义 2048 tokens）",
                fastThinkingTokens == 2048, $"快速档 max_thinking_tokens = {fastThinkingTokens?.ToString() ?? "(无)"}");

            var (offCode, _, _) = await ZbaSetAsync(panelPort, "model", ("fastReply", false));
            Check("关掉快速档返回 200", offCode == 200, offCode.ToString());

            await Task.Delay(500);
            openAiA.EnqueueReply("""{"suitability": 90, "reply": "关掉之后再回一句"}""");
            openAiA.ClearRequests();
            await protocol2.SendGroupMessageAsync(groupId, 20001, "小明", "关掉之后再回一句", 51005, mentionBot: true, ct: cts.Token);
            await WaitUntilAsync(() => openAiA.Requests.Any(r => UserTexts(r).Any(t => t.Contains("关掉之后再回一句"))), TimeSpan.FromSeconds(60));
            var backHit = openAiA.Requests.LastOrDefault(r => UserTexts(r).Any(t => t.Contains("关掉之后再回一句")));
            var backModelInReq = backHit?["model"]?.GetValue<string>();
            Check("★★ 关掉快速档后回到主模型（开关不是单程票）",
                backModelInReq == "model-from-panel", $"请求里的 model = {backModelInReq ?? "(无)"}");
            var backThinkingEffort = backHit?["reasoning_effort"]?.GetValue<string>();
            var backThinkingTokens = backHit?["max_thinking_tokens"]?.GetValue<int>();
            Check("主模型使用 High 思考深度，不附加固定 Token 预算",
                backThinkingEffort == "high" && backThinkingTokens is null,
                $"主模型 effort={backThinkingEffort ?? "(无)"}, tokens={backThinkingTokens?.ToString() ?? "(无)"}");

            var depths = new[] { "off", "low", "medium", "high", "xhigh" };
            foreach (var depth in depths)
            {
                var (depthCode, _, _) = await ZbaSetAsync(panelPort, "model", ("thinkingBudget", depth));
                var (_, savedBody) = await ZbaReadConfigAsync(panelPort);
                Check($"思考深度 {depth} 保存并回显",
                    depthCode == 200 && ZbaReadSettingString(savedBody, "model", "thinkingBudget") == depth);

                var marker = "synthetic-depth-" + depth;
                openAiA.ClearRequests();
                openAiA.EnqueueReply("""{"suitability":90,"reply":"synthetic reply"}""");
                await protocol2.SendGroupMessageAsync(groupId, 20001, "群友A", marker,
                    51100 + Array.IndexOf(depths, depth),
                    mentionBot: true, ct: cts.Token);
                await WaitUntilAsync(() => openAiA.Requests.Any(r => UserTexts(r).Any(t => t.Contains(marker))),
                    TimeSpan.FromSeconds(25));
                var depthHit = openAiA.Requests.LastOrDefault(r => UserTexts(r).Any(t => t.Contains(marker)));
                Check($"思考深度 {depth} 生效于主模型请求",
                    depthHit?["reasoning_effort"]?.GetValue<string>() == (depth == "off" ? "none" : depth)
                    && depthHit?["max_thinking_tokens"] is null);
            }

            // ---- 7) 清空密钥 → 回退环境变量 ----
            var (clearCode, _, _) = await ZbaSaveConfigAsync(panelPort, new JsonObject(),
                new JsonArray(ZbaSecretDelete(0)));
            Check("清空密钥返回 200", clearCode == 200, clearCode.ToString());

            await Task.Delay(700);
            var secretsAfter = DbProbe.Text(dataDir, "SELECT value FROM secrets WHERE name = 'apiKey'") ?? string.Empty;
            var (_, body2) = await ZbaReadConfigAsync(panelPort);
            Check("★ 清空后密钥不再存在库里，且来源回到环境变量",
                !secretsAfter.Contains(newKey) && ZbaReadSecretSource(body2, 0) == 2,
                Truncate(body2, 300));

            await bot2.StopAsync();
        }

        using var bot3 = StartBot(env);
        await WaitForPortAsync(panelPort, cts.Token, bot3);
        var (_, persistedDepth) = await ZbaReadConfigAsync(panelPort);
        Check("重启后保留 xHigh 思考深度",
            ZbaReadSettingString(persistedDepth, "model", "thinkingBudget") == "xhigh");
        await bot3.StopAsync();
    }

    private static string oldKeyFromEnvPlaceholder() => "sk-from-env";
}
