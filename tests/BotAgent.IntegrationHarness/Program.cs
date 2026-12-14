using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// headless 机器人的端到端集成测试：
///   S1  反向 WebSocket：收到群 @ 消息 → 请求模型 → 回发 send_group_msg（带引用）
///   S2  提示词组装：人设 / 人物档案 / 消息格式 是否真的喂给了模型
///   S3  白名单严格模式：名单外的群消息既不落会话也不请求模型
///   S4  模型选择沉默（reply 为空）→ 不发消息
///   S5  长回复分句发送（多段 send_group_msg）
///   S6  正向 WebSocket + 私聊链路 + 重启后会话/档案恢复
///   S7  健康检查端点 /healthz /readyz /status
///   S17 面板内扫码登录（向 NapCat WebUI 取二维码，不靠用户自己找入口）
///   S22 听音乐（识别分享 → 歌词 → 波形分析 → 交给模型）
///   S23 链接预览（群友发的链接真去打开取标题/摘要）
///   S24 语音消息（模型 speak → record 段只给 URL → 面板试听/健康检查）
///   S25 撤回消息（[已撤回] 标记 / 不给模型看原文 / 可评论带冷却）
///   S26 联网搜索（模型自带搜索 grounding / 搜索源兜底 / read 读页面 / SSRF 闸门）
///   S27 老 JSON → SQLite 迁移（不丢数据 / 旧文件留档 / 幂等 / 真的生效）
/// 每个场景用独立进程与独立数据目录，互不干扰。
/// </summary>
public static partial class Program
{
    private static int _passed;
    private static int _failed;
    private static int WorkerIndex;
    private static int WorkerCount = 1;
    private static readonly object PortLock = new();
    private static readonly HashSet<int> ScenarioPorts = new();
    private static readonly string RepoRoot = FindRepoRoot();

    /// <summary>
    /// 测试替身固定返回的二维码短链所对应的 SVG 指纹（SHA-256）。
    /// 它把「编码进去的到底是什么」钉死：载荷、纠错级别、安静区宽度任一被改动，这里就会失败。
    /// （已另外用 OpenCV 的 QRCodeDetector 反解过同一份编码结果，确认真的能扫。）
    /// </summary>
    private const string QrSvgFingerprint = "7DA75FAC64F0D0517E5170F1E8D57170BF233A14A16778BE42BFBDBACA387E83";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // 忽略
        }

        try
        {
            ConfigureWorkerPartition();
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"失败：{ex.Message}");
            return 1;
        }

        if (args.Contains("--port-probe", StringComparer.Ordinal))
        {
            RunPortSelectionChecks();
            RunPartitionProbeChecks();
            Console.WriteLine($"Port probe passed={_passed} failed={_failed}");
            return _failed == 0 ? 0 : 1;
        }

        // 外部模式：只起 mock，不拉子进程。用于验证「真正跑在容器里的机器人」。
        if (args.Contains("--serve-external"))
        {
            return await RunExternalAsync();
        }

        HashSet<string>? requestedTags;
        try
        {
            requestedTags = ParseRequestedTags();
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"失败：{ex.Message}");
            return 1;
        }

        Console.WriteLine($"仓库根目录: {RepoRoot}");
        Console.WriteLine($"机器人 DLL : {BotDll}");
        if (WorkerCount > 1)
        {
            Console.WriteLine($"并发分片   : worker {WorkerIndex + 1}/{WorkerCount}");
        }
        Console.WriteLine(new string('─', 70));
        var matchedScenarios = 0;
        var matchedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var portProbePassed = 0;
        var portProbeFailed = 0;
        try
        {
            var probePassedBefore = _passed;
            var probeFailedBefore = _failed;
            RunPortSelectionChecks();
            portProbePassed = _passed - probePassedBefore;
            portProbeFailed = _failed - probeFailedBefore;
            // 可选：只跑指定场景，方便定点迭代。例：
            //   $env:BOTAGENT_IT_ONLY='s16'; dotnet ...\BotAgent.IntegrationHarness.dll
            // 留空 = 全量。
            // 注意：这里必须传「方法组」而不是调用结果。
            // 写成 `await scenario("s1", RunS1Async())` 会先把所有场景启动起来再挑选要等谁 ——
            // 结果就是 BOTAGENT_IT_ONLY 形同虚设：其余场景在后台并发跑，抢端口、留僵尸进程。
            async Task Scenario(string tag, Func<Task> run)
            {
                if (requestedTags is null || requestedTags.Contains(tag))
                {
                    matchedScenarios++;
                    matchedTags.Add(tag);
                    ClearScenarioPorts();
                    var passedBefore = _passed;
                    var failedBefore = _failed;
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        await run();
                    }
                    finally
                    {
                        sw.Stop();
                        Console.WriteLine(
                            $"[IT-METRIC] id={tag} fn={run.Method.Name} elapsed_ms={sw.ElapsedMilliseconds} passed={_passed - passedBefore} failed={_failed - failedBefore}");
                    }
                }
            }

            await Scenario("s154", RunControlRecoveryScenarioAsync);
            await Scenario("s155", RunControlStartupFailureScenarioAsync);
            await Scenario("s156", RunConversationProfileScenarioAsync);
            await Scenario("s157", RunPhase2CapabilitiesScenarioAsync);
            await Scenario("s162", RunPhase3MemoryKnowledgeScenarioAsync);
            await Scenario("s163", RunPhase4RuntimeApprovalMcpScenarioAsync);
            await Scenario("s164", RunPhase5SchedulerTodoIdentityScenarioAsync);
            await Scenario("s165", RunPhase5WorkspacePrivacyScenarioAsync);
            await Scenario("s153", RunUnifiedMemoryScenarioAsync);
            await Scenario("s1", RunReverseWsScenarioAsync);
            await Scenario("s3", RunWhitelistScenarioAsync);
            await Scenario("s4", RunSilenceScenarioAsync);
            await Scenario("s4", RunSilencePlaceholderChecksAsync);
            await Scenario("s5", RunSplitReplyScenarioAsync);
            await Scenario("s6", RunForwardWsAndPersistenceScenarioAsync);
            await Scenario("s7", RunSuitabilityGateScenarioAsync);
            await Scenario("s8", RunProfileScopeScenarioAsync);
            await Scenario("s9", RunProfileSummaryScenarioAsync);
            await Scenario("s10", RunModelOutputScenarioAsync);
            await Scenario("s11", RunRestartMemoryScenarioAsync);
            await Scenario("s12", RunHistoryBackfillScenarioAsync);
            await Scenario("s13", RunLegacyScopeScenarioAsync);
            await Scenario("s14", RunGateResizeScenarioAsync);
            await Scenario("s15", RunRuntimeSettingsScenarioAsync);
            await Scenario("s16", RunAccountOfflineScenarioAsync);
            await Scenario("s17", RunLoginQrScenarioAsync);
            await Scenario("s18", RunStickerScenarioAsync);
            await Scenario("s19", RunReplyQuoteScenarioAsync);
            await Scenario("s66", RunReplyQuoteBacklogScenarioAsync);
            await Scenario("s20", RunPokeScenarioAsync);
            await Scenario("s21", RunModelConfigScenarioAsync);
        await Scenario("s22", RunMusicScenarioAsync);
        await Scenario("s23", RunLinksScenarioAsync);
        await Scenario("s24", RunVoiceScenarioAsync);
        await Scenario("s25", RunRecallScenarioAsync);
        await Scenario("s26", RunSearchScenarioAsync);
        await Scenario("s27", RunMigrationScenarioAsync);
        await Scenario("s28", RunMemberRoleScenarioAsync);
        await Scenario("s29", RunBracketMessageScenarioAsync);
        await Scenario("s30", RunCompanionScenarioAsync);
        await Scenario("s31", RunImageFetchScenarioAsync);
        await Scenario("s32", RunBurstScenarioAsync);
        await Scenario("s34", RunServerAgentScenarioAsync);
        await Scenario("s35", RunHealthReportScenarioAsync);
        await Scenario("s36", RunPrivacySettingsScenarioAsync);
        await Scenario("s37", RunAgentServerKeyScenarioAsync);
        await Scenario("s38", RunServerAgentQqActionScenarioAsync);
        await Scenario("s39", RunServerAgentContextScenarioAsync);
        await Scenario("s40", RunServerAgentDockerScenarioAsync);
            await Scenario("s41", RunPanelDeployScenarioAsync);
            await Scenario("s43", RunApprovalScenarioAsync);
            await Scenario("s44", RunParticipationAnchorScenarioAsync);
            await Scenario("s45", RunGateAndQuestionScenarioAsync);
            await Scenario("s46", RunPanelToolsScenarioAsync);
            await Scenario("s47", RunTurnLoopScenarioAsync);
            await Scenario("s48", RunLocalChannelScenarioAsync);
            await Scenario("s49", RunConversationManagementScenarioAsync);
            await Scenario("s50", RunFeishuPlatformScenarioAsync);
            await Scenario("s51", RunQuotaPanelScenarioAsync);
            await Scenario("s52", RunPlatformSwitchScenarioAsync);
            await Scenario("s53", RunMcpServerScenarioAsync);
            await Scenario("s54", RunZbaHostScenarioAsync);
            await Scenario("s55", RunZbaEventRestartScenarioAsync);
            await Scenario("s56", RunFifoInvariantScenarioAsync);
            await Scenario("s57", RunSilenceShortCircuitInvariantScenarioAsync);
            await Scenario("s58", RunQuoteFirstSegmentInvariantScenarioAsync);
            await Scenario("s59", RunVoiceTextDedupInvariantScenarioAsync);
            await Scenario("s60", RunBackupRestoreScenarioAsync);
            await Scenario("s61", RunProviderRegistryScenarioAsync);
            await Scenario("s62", RunLegacyVersionScenarioAsync);
        await Scenario("s63", RunWhitelistHotReloadScenarioAsync);
        await Scenario("s64", RunOneBotWireScenarioAsync);
        await Scenario("s65", RunTaskRecoveryScenarioAsync);
        await Scenario("s42", RunOfficialChannelScenarioAsync);
        await Scenario("s79", RunOfficialIdentityScenarioAsync);
        await Scenario("s67", RunOfficialRuntimeIdentityScenarioAsync);
        await Scenario("s68", RunOfficialMemberRoleScenarioAsync);
        await Scenario("s69", RunOfficialDeliveryScenarioAsync);
        await Scenario("s70", RunOfficialOutcomeScenarioAsync);
        await Scenario("s71", RunOfficialReferenceScenarioAsync);
        await Scenario("s72", RunOfficialRelationshipScenarioAsync);
        await Scenario("s73", RunOfficialMessageDedupScenarioAsync);
        await Scenario("s74", RunOfficialContentScenarioAsync);
        await Scenario("s75", RunOfficialInboundMediaScenarioAsync);
        await Scenario("s76", RunOfficialAgentSendScenarioAsync);
        await Scenario("s77", RunOfficialAgentRecallScenarioAsync);
        await Scenario("s78", RunOfficialPluginGateScenarioAsync);
        await Scenario("s166", RunBareHostScenarioAsync);
        await Scenario("s167", RunPhaseASessionImportLifecycleScenarioAsync);
        await Scenario("s168", RunPhaseARestartReconcileIsolationScenarioAsync);
        await Scenario("s169", RunPhaseASqliteConstraintsScenarioAsync);
        await Scenario("s170", RunPhaseBExecutionTargetScenarioAsync);
        await Scenario("s171", RunPhaseBV17ConstraintsAndCascadeScenarioAsync);
        await Scenario("s172", RunPhaseBZbaApprovalAndRestartScenarioAsync);
        await Scenario("s173", RunPhaseCUnifiedWorkspaceAndSearchScenarioAsync);
        await Scenario("s174", RunPhaseCQueueArchiveAndEventsScenarioAsync);
        await Scenario("s175", RunPhaseCSubagentSpawnControlAndRestartScenarioAsync);
        await Scenario("s176", RunPhaseDWakeLifecycleAndRestartReplayScenarioAsync);
        await Scenario("s177", RunPhaseDSchedulerDecouplingAndHmacWakeScenarioAsync);
        await Scenario("s178", RunPhaseEExecutionNodeScenarioAsync);
        await Scenario("s179", RunAgentHarnessStreamingAndDirProbeScenarioAsync);
        }
        catch (Exception ex)
        {
            Fail("harness", "harness 自身异常: " + ex);
        }

        if (requestedTags is not null)
        {
            var unmatched = requestedTags.Where(t => !matchedTags.Contains(t)).Order(StringComparer.Ordinal).ToArray();
            if (unmatched.Length > 0)
            {
                Fail("filter", "BOTAGENT_IT_ONLY 包含未注册场景: " + string.Join(",", unmatched));
            }
        }

        Console.WriteLine(new string('─', 70));
        Console.WriteLine($"通过 {_passed}，失败 {_failed}");
        Console.WriteLine($"[IT-SUMMARY] matched={matchedScenarios} passed={_passed} failed={_failed} port_probe_passed={portProbePassed} port_probe_failed={portProbeFailed}");
        if (matchedScenarios == 0 || (_failed == 0 && _passed == 0))
        {
            Console.Error.WriteLine("失败：未匹配或未执行任何测试场景（零场景通过护栏）");
            return 1;
        }

        return _failed == 0 ? 0 : 1;
    }

    // ═══════════════════ S1 + S2：反向 WS、群聊、提示词组装 ═══════════════════

    private static async Task RunReverseWsScenarioAsync()
    {
        Section("S1/S2 反向 WebSocket · 群消息 · 回复/沉默/引用 · 提示词组装");

        var openAiPort = FreePort(17801);
        var botWsPort = FreePort(13011);
        var imagePort = FreePort(18121);
        var healthPort = FreePort(18011);
        var dataDir = NewDataDir("s1");

        // 真能取到的图片源（带图请求要真附上图，才能测“上游只对带图请求吞回复”那条）
        using var images = new MockImageHost(imagePort);
        images.Start();

        using var openAi = new MockOpenAi(openAiPort) { ResponseDelayMs = 900 };
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 88, "reply": "在的，我看下。"}""");
        openAi.EnqueueReply("""{"suitability": 15, "reply": ""}""");                       // 小李插话 → 沉默
        openAi.EnqueueReply("""{"suitability": 80, "reply": "就是登录那块的问题。"}""");
        openAi.EnqueueReply("""{"suitability": 10, "reply": ""}""");                       // 小张闲聊 → 沉默

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "99999",
            ["BOTAGENT_PERSONA"] = "你是群里的技术宅「阿宅」，说话简短带点吐槽。",
            ["BOTAGENT_SEGMENT_DELAY_MS"] = "10",
            ["BOTAGENT_HEALTH_PORT"] = healthPort.ToString(),
            ["BOTAGENT_ALLOW_PRIVATE_IMAGE_HOSTS"] = "1",
            // 管理员 11:32 撞上的那个坑：聊天请求被 60 秒 HttpClient 超时砍掉、整轮丢掉。
            // 这里把超时调成 4 秒（测试不必真等几分钟）：慢上游应该“退让重试一次”而不是直接丢。
            ["BOTAGENT_MODEL_TIMEOUT_SECONDS"] = "4"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        Check("反向 WS 已建立（自定义 RFC6455 握手成功）", protocol.IsConnected);

        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
        Check("连接后自动调用 get_login_info 识别登录号", protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "get_login_info"));

        // ① 群友 @ 机器人 → 应回复，且不带引用（紧邻回复）
        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "阿宅在吗？帮我看看这个报错", 7001, mentionBot: true, ct: cts.Token);
        var send1 = await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(40));
        Check("群消息触发 send_group_msg", send1 is not null);
        Check("发送目标为群 99999", send1?["params"]?["group_id"]?.GetValue<long>() == 99999);
        Check("回复内容来自模型", MessageText(send1) == "在的，我看下。", MessageText(send1));
        Check("紧邻回复不带 QQ 引用段", QuotedMessageId(send1) is null);

        // ② 群友闲聊（未 @）→ 模型选择沉默
        await protocol.SendGroupMessageAsync(99999, 20003, "小李", "我也想问", 7002, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Count >= 2, TimeSpan.FromSeconds(10));
        await Task.Delay(300);

        // ③ 再 @ 一条，紧接着别人插话 → 回复应带引用（指明回的是哪条）
        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "就是登录那块", 7003, mentionBot: true, ct: cts.Token);
        await Task.Delay(150);
        await protocol.SendGroupMessageAsync(99999, 20004, "小张", "我这也一样", 7004, ct: cts.Token);

        var send2 = await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(40), skip: 0);
        await Task.Delay(4000); // 等队列跑完

        var sends = protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .ToList();
        Check("共回复 2 次（两次沉默未发言）", sends.Count == 2, $"实际 {sends.Count} 次");
        Check("第 2 次回复内容正确", sends.Count >= 2 && MessageText(sends[1]) == "就是登录那块的问题。", sends.Count >= 2 ? MessageText(sends[1]) : "(缺)");
        Check("被插话后的回复带 QQ 引用，且引用的是触发消息 7003",
            sends.Count >= 2 && QuotedMessageId(sends[1]) == 7003,
            $"引用 id = {QuotedMessageId(sends.Count >= 2 ? sends[1] : null)}");
        Check("4 条活跃消息都送进了模型（由模型自主决定是否发言）", openAi.Requests.Count == 4, $"实际 {openAi.Requests.Count} 次");

        // #98：输入缓存前缀在**真实链路**上的证据。S1 这四轮走的是同一条主链路、同一份配置，
        // 所以系统提示的「稳定前缀」必须逐字相同；第一个分叉只能落在动态尾巴里
        // 本场景首个动态块是参与者档案；内容适合度规则属于稳定段。
        if (openAi.Requests.Count >= 2)
        {
            var previousPrompt = SystemText(openAi.Requests[0]);
            var currentPrompt = SystemText(openAi.Requests[1]);
            var commonPrefix = 0;
            while (commonPrefix < previousPrompt.Length
                   && commonPrefix < currentPrompt.Length
                   && previousPrompt[commonPrefix] == currentPrompt[commonPrefix])
            {
                commonPrefix++;
            }

            var dynamicStart = currentPrompt.IndexOf("\n\n[会话参与者档案", StringComparison.Ordinal);
            Check("★ 连续两轮请求的系统提示只在动态尾巴上分叉（输入缓存前缀稳定）",
                dynamicStart > 0 && commonPrefix >= dynamicStart - 1,
                $"共同前缀 {commonPrefix} 字，动态尾巴起点 {dynamicStart} 字，上轮 {previousPrompt.Length} 字 / 本轮 {currentPrompt.Length} 字");
            // 只报数（不进断言）：这条数字是 #98「缓存前缀占比」的可复核口径。
            Console.WriteLine($"      · 输入缓存前缀：稳定约 {Math.Max(0, dynamicStart - 1)} 字 / 系统提示共 {currentPrompt.Length} 字");

            var toolsBefore = ToolSection(previousPrompt);
            var toolsNow = ToolSection(currentPrompt);
            if (toolsBefore.Length > 0 && toolsNow.Length > 0)
            {
                Check("★ 连续两轮请求的可用工具清单逐字一致且顺序不变",
                    string.Equals(toolsBefore, toolsNow, StringComparison.Ordinal),
                    $"上轮 {toolsBefore.Length} 字 / 本轮 {toolsNow.Length} 字");
            }
        }

        // ---- 提示词断言 ----
        var first = openAi.Requests.FirstOrDefault();
        var last = openAi.Requests.LastOrDefault();
        Check("模型收到了请求", first is not null);

        if (first is not null)
        {
            var system = SystemText(first);
            Check("系统提示包含配置的人设", system.Contains("阿宅"), Truncate(system, 300));
            Check("系统提示注入了机器人 QQ 号", system.Contains("10001"));
            Check("系统提示包含发言决策指令", system.Contains("suitability"));
            Check("请求使用配置的模型名", first["model"]?.GetValue<string>() == "mock-model");
            var users0 = UserTexts(first);
            Check("对方消息按 {发送者}{内容--时间} 格式组装", users0.Any(u => u.Contains("{老王}")), string.Join(" | ", users0.Take(3)));
        }

        if (last is not null)
        {
            var system = SystemText(last);
            Check("系统提示包含人物档案段（认出群友）", system.Contains("会话参与者档案"), Truncate(system, 600));
            Check("人物档案含发送者昵称", system.Contains("老王") || system.Contains("小李") || system.Contains("小张"));
            var users = UserTexts(last);
            Check("上下文累积了历史消息（不只当前一条）", users.Count >= 4, $"user 消息 {users.Count} 条");
        }

        Console.WriteLine();
        Console.WriteLine("───── 实际发给模型的完整请求（最后一次） ─────");
        Console.WriteLine(openAi.DescribeRequest(openAi.Requests.Count - 1));

        // ---- 上游 503（“No capacity / auth_unavailable”）→ 退让 2 秒重试一次，不把这一轮丢掉 ----
        // 线上实测：网关的账号池会连回三次 503，以前每条都直接“模型请求失败”（群里那句话说没就没了）。
        var sendsBeforeRetry = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg");
        openAi.FailChatTimes = 1;
        openAi.EnqueueReply("""{"suitability": 90, "reply": "重试之后照常回你。"}""");
        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "@机器人 再来一句", 7005, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(
            () => protocol.ActionsReceived
                .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
                .Any(a => MessageText(a).Contains("重试之后照常回你")),
            TimeSpan.FromSeconds(60));
        Check("★ 上游 503 时机器人退让重试（不再直接丢掉这条回复）",
            openAi.FailedChats >= 1 && bot.OutputLines.Any(l => l.Contains("503") && l.Contains("重试")),
            $"FailedChats={openAi.FailedChats}；" + string.Join(" | ", bot.OutputLines.Where(l => l.Contains("重试")).TakeLast(2)));
        Check("★ 重试成功后的回复真的发出来了",
            protocol.ActionsReceived
                .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
                .Skip(sendsBeforeRetry)
                .Any(a => MessageText(a).Contains("重试之后照常回你")),
            string.Join(" | ", protocol.ActionsReceived.Skip(sendsBeforeRetry).Select(MessageText)));

        // ---- 上游回 200 但 choices 为空（实测三种：慢的 `-high` 模型“思考”吃光预算、网关抖动、
        //      以及带图那一轮疑似被上游风控吞掉——22:09 那条 usage 是 prompt 12744 / completion 0）----
        // 以前会让 `choices[0]` 抛 IndexOutOfRangeException → 被记成“模型请求失败”，一条消息静默消失。
        // 后来改成“按沉默处理”，但一条都不重试：明明是上游吞了，却白丢一轮回复。
        // 现在：① 先重试一次（吞回复多半是间歇性的）；② 两次都空才算不说话，且日志里写“上游空响应”。
        var sendsBeforeEmpty = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg");
        var reqsBeforeEmpty = openAi.Requests.Count;
        openAi.EmptyChoicesTimes = 1;
        openAi.EnqueueReply("""{"suitability": 88, "reply": "空一次也能捞回来"}""");
        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "@机器人 空结果那条", 7006, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Count > reqsBeforeEmpty + 1, TimeSpan.FromSeconds(60));
        // 重试发出的那轮请求还要走完“解析 → 发送”才看得到消息，这里等它真的发出去（不然就是抢跑）
        await WaitUntilAsync(() => protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Skip(sendsBeforeEmpty)
            .Any(a => MessageText(a).Contains("空一次也能捞回来")), TimeSpan.FromSeconds(30));
        await Task.Delay(500);
        Check("★ 上游回空 choices 时先重试一次（不白丢这一轮）",
            openAi.Requests.Count > reqsBeforeEmpty + 1 &&
            bot.OutputLines.Any(l => l.Contains("空 choices") && l.Contains("重试")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("空 choices")).TakeLast(2)));
        Check("★ 重试拿到的那句话真发出去了（不再是“凭空沉默”）",
            protocol.ActionsReceived
                .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
                .Skip(sendsBeforeEmpty)
                .Any(a => MessageText(a).Contains("空一次也能捞回来")),
            string.Join(" | ", protocol.ActionsReceived.Skip(sendsBeforeEmpty).Select(MessageText)));
        Check("★ 没有 IndexOutOfRangeException（旧写法抛的就是它）",
            !bot.OutputLines.Any(l => l.Contains("IndexOutOfRangeException")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("IndexOutOfRange")).TakeLast(2)));

        // 连续两次都空 → 这轮不说话，但日志必须说清是“上游空响应”（而不是“模型选择沉默”，
        // 否则主人无法判断是网关出事了还是模型真不想说话）
        var sendsBeforeDoubleEmpty = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg");
        var linesBeforeDoubleEmpty = bot.OutputLines.Count;
        openAi.EmptyChoicesTimes = 2;
        await protocol.SendGroupMessageAsync(99999, 20003, "老王", "@机器人 连续空", 7007, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(() => bot.OutputLines.Skip(linesBeforeDoubleEmpty).Any(l => l.Contains("上游连续两次空响应")),
            TimeSpan.FromSeconds(60));
        await Task.Delay(500);
        var newLines = bot.OutputLines.Skip(linesBeforeDoubleEmpty).ToList();
        Check("★ 连续两次空 → 这轮不说话，且日志写明“上游空响应”（不再冒充“模型选择沉默”）",
            newLines.Any(l => l.Contains("上游连续两次空响应")) &&
            !newLines.Any(l => l.Contains("模型选择沉默")),
            string.Join(" | ", newLines.Where(l => l.Contains("空") || l.Contains("沉默")).TakeLast(3)));
        Check("★ 空结果不会凭空发出消息",
            protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg") == sendsBeforeDoubleEmpty,
            string.Join(" | ", protocol.ActionsReceived.Skip(sendsBeforeDoubleEmpty).Select(MessageText)));

        // ---- 上游只对“带图”的请求回零候选（实测：上游网关 后端对某些图直接回 200 + 零候选，
        //      同一 payload 重发多少次都空：22:42~22:46 同一尺寸两发两空，同时段别的会话正常）----
        // 期望：两轮空后去掉图片再试一次 → 拿到回复（本轮据文字回），
        //      并把嫌疑图片的消息 id 拉黑，后续上下文不再送它的图。
        var sendsBeforeImg = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg");
        var linesBeforeImg = bot.OutputLines.Count;
        var reqsBeforeImg = openAi.Requests.Count;
        openAi.EmptyChoicesWhenImages = true;
        openAi.EnqueueReply("""{"suitability": 90, "reply": "图我不看，字我看了"}""");
        await protocol.SendGroupMessageAsync(99999, 20004, "老王", "@机器人 这张图你看看", 7008, mentionBot: true,
            imageUrl: images.FreshUrl(1), ct: cts.Token);
        await WaitUntilAsync(() => protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Skip(sendsBeforeImg)
            .Any(a => MessageText(a).Contains("图我不看")), TimeSpan.FromSeconds(90));
        await Task.Delay(500);
        var imgLines = bot.OutputLines.Skip(linesBeforeImg).ToList();
        Check("★ 上游只对带图请求吞回复时：去掉图片再试，把这一轮救回来（不再整段变哑巴）",
            protocol.ActionsReceived.Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
                .Skip(sendsBeforeImg).Any(a => MessageText(a).Contains("图我不看")),
            string.Join(" | ", protocol.ActionsReceived.Skip(sendsBeforeImg).Select(MessageText)));
        Check("★ 日志里说清“疑似图片触发上游过滤”，并列出是哪条消息的图",
            imgLines.Any(l => l.Contains("去掉图片再试") && l.Contains("疑似图片触发上游过滤")),
            string.Join(" | ", imgLines.Where(l => l.Contains("图片")).TakeLast(3)));
        Check("★ 带图的请求确实被上游拒过（不是凭空得出结论）",
            openAi.EmptyWithImages >= 2,
            $"EmptyWithImages={openAi.EmptyWithImages}，这一轮共发出 {openAi.Requests.Count - reqsBeforeImg} 个请求");
        // 这一轮应该正好是：①带图（被吞）②带图重试（又被吞）③去掉图片（拿到回复）
        // 注意：只检查聊天主请求（messages 超过 2 条），排除后台表情包描述等独立 2 条消息短请求在重试间隙插队
        var imgTurnReqs = openAi.Requests.Skip(reqsBeforeImg)
            .Where(r => (r["messages"]?.AsArray().Count ?? 0) > 2)
            .Take(3)
            .Select(r => r.ToJsonString())
            .ToList();
        Check("★ 顺序正确：先带图两次（都被上游吞）→ 再去掉图片一次（拿到回复）",
            imgTurnReqs.Count == 3 &&
            imgTurnReqs[0].Contains("\"image_url\"", StringComparison.Ordinal) &&
            imgTurnReqs[1].Contains("\"image_url\"", StringComparison.Ordinal) &&
            !imgTurnReqs[2].Contains("\"image_url\"", StringComparison.Ordinal),
            string.Join(" | ", openAi.Requests.Skip(reqsBeforeImg).Select(r =>
                "图" + System.Text.RegularExpressions.Regex.Matches(r.ToJsonString(), "\\\"image_url\\\"").Count +
                "/msg" + System.Text.RegularExpressions.Regex.Matches(r.ToJsonString(), "\\\"role\\\"").Count)));

        // 再发一条“同一条带图消息”的后续 → 上下文里再也不会重新把那张图送上去
        // 注意：只检查聊天主请求（messages 超过 2 条），排除后台表情包描述等独立短请求（那些只有 2 条消息且本来就是识图的）
        var reqsBeforeImg2 = openAi.Requests.Count;
        openAi.EmptyChoicesWhenImages = false;
        openAi.EnqueueReply("""{"suitability": 70, "reply": "接着说"}""");
        await protocol.SendGroupMessageAsync(99999, 20005, "老王", "@机器人 继续", 7009, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Skip(reqsBeforeImg2).Any(r => (r["messages"]?.AsArray().Count ?? 0) > 2), TimeSpan.FromSeconds(60));
        await Task.Delay(500);
        var nextChatReqs = openAi.Requests.Skip(reqsBeforeImg2).Where(r => (r["messages"]?.AsArray().Count ?? 0) > 2).ToList();
        Check("★ 被拉黑的图不会反复重送（后续请求里那张图不再出现）",
            nextChatReqs.Count > 0 &&
            !nextChatReqs.Any(r => r.ToJsonString().Contains("image_url", StringComparison.Ordinal)),
            $"后续聊天请求 {nextChatReqs.Count} 个，带 image_url 的 {nextChatReqs.Count(r => r.ToJsonString().Contains("image_url", StringComparison.Ordinal))} 个");

        // ---- 慢上游超时（管理员 11:32 截图：TaskCanceledException 60 秒超时 → 一整轮没了）----
        // 现在：聊天超时改成 120 秒（可调）+ 超时也“退让重试一次（第二次 30 秒封顶）”。
        // 测试里把超时调成 4 秒、让假上游慢 9 秒，验证“第一次超时 → 重试拿到回复”。
        var sendsBeforeSlow = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg");
        var reqsBeforeSlow = openAi.Requests.Count;
        openAi.ResponseDelayMs = 9000;
        // 排队两条：被超时干掉的那次会把第一条吃掉（MockOpenAi 是先取回复再延迟的）
        openAi.EnqueueReply("""{"suitability": 90, "reply": "超时那次的无效回复"}""");
        openAi.EnqueueReply("""{"suitability": 90, "reply": "慢也答上了"}""");
        await protocol.SendGroupMessageAsync(99999, 20006, "老王", "@机器人 慢慢想", 7010, mentionBot: true, ct: cts.Token);
        // 等到**这一条**带“慢慢想”的请求真的进了假上游（MockOpenAi 在请求入口就锁定延迟），
        // 再把后续延迟调回 0：模拟“第一次卡住、重试那下很快”（真上游换账号后常见）。
        // 不能只等 Requests 计数：别的后台请求先到也会把计数顶上去，导致这条还没开始就被改成 0。
        await WaitUntilAsync(
            () => Enumerable.Range(0, openAi.Requests.Count).Skip(reqsBeforeSlow)
                .Any(i => openAi.DescribeRequest(i).Contains("慢慢想", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(30));
        await Task.Delay(200);
        openAi.ResponseDelayMs = 0;
        await WaitUntilAsync(() => protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Skip(sendsBeforeSlow)
            .Any(a => MessageText(a).Contains("慢也答上了")), TimeSpan.FromSeconds(120));
        await Task.Delay(300);
        Check("★ 上游超时时退让重试一次（不把这一轮直接丢掉）",
            bot.OutputLines.Any(l => l.Contains("模型请求超时") && l.Contains("重试")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("超时")).TakeLast(2)));
        Check("★ 重试拿到的回复真的发出去了",
            protocol.ActionsReceived.Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
                .Skip(sendsBeforeSlow).Any(a => MessageText(a).Contains("慢也答上了")) &&
            openAi.Requests.Count > reqsBeforeSlow + 1,
            $"这一轮发了 {openAi.Requests.Count - reqsBeforeSlow} 个请求；" +
            string.Join(" | ", protocol.ActionsReceived.Skip(sendsBeforeSlow).Select(MessageText)));

        await bot.StopAsync();
    }

    // ═══════════════════ S3：白名单严格模式 ═══════════════════

    private static async Task RunWhitelistScenarioAsync()
    {
        Section("S3 白名单严格模式");

        var openAiPort = FreePort(17802);
        // 固定端口会被本机其它程序的普通绑定/出站连接占掉（本项目踩过多次）→ 用 FreePort 兜底。
        var botWsPort = FreePort(13012);
        var dataDir = NewDataDir("s3");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 99, "reply": "不该出现"}""");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "99999", // 只允许 99999
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        // 名单外的群 → 必须被忽略
        await protocol.SendGroupMessageAsync(88888, 20002, "路人", "@机器人 你好", 7101, mentionBot: true, ct: cts.Token);
        await Task.Delay(2500);

        Check("白名单外的群不请求模型", openAi.Requests.Count == 0, $"实际请求 {openAi.Requests.Count} 次");
        Check("白名单外的群不发送消息", !protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"));

        var storedConversations = DbProbe.Dump(dataDir, "SELECT source_key FROM conversations");
        Check("白名单外的群没有落库会话", !storedConversations.Contains("88888"), Truncate(storedConversations, 200));

        // 名单内的群 → 必须被处理
        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "@机器人 你好", 7102, mentionBot: true, ct: cts.Token);
        var send = await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(20));
        Check("白名单内的群正常回复", send is not null);
        // 落库是异步防抖的：立即查库会偶发读到旧内容（S3 曾因此偶发红）。
        var persisted = await WaitUntilAsync(
            () => DbProbe.Dump(dataDir, "SELECT source_key FROM conversations").Contains("99999"),
            TimeSpan.FromSeconds(5));
        Check("白名单内的会话已落库", persisted, "5 秒内没等到会话写库");

        await bot.StopAsync();

        // ── 群聊 / 私聊两份名单各管各的（管理员 2026-09-18：“私聊白名单和群聊白名单两个框分开”）──
        // 以前只比数字：把一个 QQ 号填进名单，连“同号的群”也一起放行了。
        const long groupOnly = 99991;     // 只写在群聊名单里的群号
        const long friendOnly = 70011;    // 只写在私聊名单里的 QQ 号
        var dataDir2 = NewDataDir("s3b");

        using var bot2 = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir2,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST_GROUPS"] = groupOnly.ToString(),
            ["BOTAGENT_WHITELIST_PRIVATES"] = friendOnly.ToString(),
            // 故意不填旧的共用名单：验证新字段自己就够（不再需要回落）
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot2);

        using var protocol2 = new MockProtocol { SelfId = 10001 };
        await protocol2.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol2.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        openAi.ClearRequests();

        // ① 群聊名单里的群 → 放行
        await protocol2.SendGroupMessageAsync(groupOnly, 20002, "老王", "@机器人 你好", 7201, mentionBot: true, ct: cts.Token);
        var groupAnswered = await WaitUntilAsync(() => openAi.Requests.Count > 0, TimeSpan.FromSeconds(20));
        Check("★ 群聊名单里的群正常回复", groupAnswered, $"模型请求 {openAi.Requests.Count} 次");

        // ② **同号的私聊** → 必须被忽略（旧行为会放行，这就是分开的意义）
        var reqBeforeSameId = openAi.Requests.Count;
        await protocol2.SendPrivateMessageAsync(groupOnly, "老王", "你好", 7202, cts.Token);
        await Task.Delay(2500);
        Check("★★ 群号填在群聊名单里，不会把「同号的私聊」一起放行",
            openAi.Requests.Count == reqBeforeSameId,
            $"又多出 {openAi.Requests.Count - reqBeforeSameId} 次模型请求");
        Check("★★ 也不会把同号的私聊会话落库",
            !DbProbe.Dump(dataDir2, "SELECT source_key FROM conversations").Contains($"private:{groupOnly}"),
            Truncate(DbProbe.Dump(dataDir2, "SELECT source_key FROM conversations"), 160));

        // ③ 私聊名单里的好友 → 放行
        var reqBeforeFriend = openAi.Requests.Count;
        await protocol2.SendPrivateMessageAsync(friendOnly, "小李", "你好", 7203, cts.Token);
        var friendAnswered = await WaitUntilAsync(() => openAi.Requests.Count > reqBeforeFriend, TimeSpan.FromSeconds(20));
        Check("★ 私聊名单里的好友正常回复", friendAnswered, $"模型请求 {openAi.Requests.Count - reqBeforeFriend} 次");

        // ④ **同号的群** → 必须被忽略
        var reqBeforeSameGroup = openAi.Requests.Count;
        await protocol2.SendGroupMessageAsync(friendOnly, 20003, "小李", "@机器人 你好", 7204, mentionBot: true, ct: cts.Token);
        await Task.Delay(2500);
        Check("★★ QQ 号填在私聊名单里，不会把「同号的群」一起放行",
            openAi.Requests.Count == reqBeforeSameGroup,
            $"又多出 {openAi.Requests.Count - reqBeforeSameGroup} 次模型请求");

        await bot2.StopAsync();
    }

    // ═══════════════════ S4：模型选择沉默 ═══════════════════

    private static async Task RunSilenceScenarioAsync()
    {
        Section("S4 模型沉默时不发言");

        var openAiPort = FreePort(17803);
        var botWsPort = FreePort(13013);
        var dataDir = NewDataDir("s4");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 5, "reply": ""}"""); // 明确沉默

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "99999",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "@机器人 在吗", 7201, mentionBot: true, ct: cts.Token);
        await Task.Delay(4000);

        Check("模型沉默时不发送 QQ 消息", !protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"));
        Check("沉默时仍然请求了模型（不是没触发）", openAi.Requests.Count >= 1);

        await bot.StopAsync();
    }

    // ═══════════════════ S5：分句发送 ═══════════════════

    private static async Task RunSplitReplyScenarioAsync()
    {
        Section("S5 长回复按句分句发送（含分句上限）");

        var openAiPort = FreePort(17804);
        var botWsPort = FreePort(13014);
        var dataDir = NewDataDir("s5");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 90, "reply": "第一句话在这里。第二句话也很长。第三句话继续补充。"}""");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "99999",
            ["BOTAGENT_SPLIT_REPLIES"] = "1",
            ["BOTAGENT_SEGMENT_DELAY_MS"] = "10",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "@机器人 说说看", 7301, mentionBot: true, ct: cts.Token);
        await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(30));
        await Task.Delay(3000);

        var sends = protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText)
            .ToList();

        Check("长回复被拆成多段发送", sends.Count >= 2, $"实际 {sends.Count} 段");
        Check("分句后内容完整不丢字", string.Concat(sends) == "第一句话在这里。第二句话也很长。第三句话继续补充。", string.Join(" | ", sends));
        Check("分句后每段只包含一个句子", sends.All(s => s.Count(c => c is '。') <= 1), string.Join(" | ", sends));

        // ---- 标点边界：小数 / 版本号 / 域名 / 连续标点 / 收尾引号都不能被切断 ----
        // 管理员反馈“对标点或小数错误分段”：半角点以前无条件当句末。
        const string tricky = "圆周率是 3.14，速度调到 1.5 倍。仓库在 https://github.com/foo/bar 这里，版本 v1.2.3。太厉害了！！！真的「服了。」然后没了。";
        openAi.ClearRequests();
        openAi.EnqueueReply("{\"suitability\": 90, \"reply\": " + System.Text.Json.JsonSerializer.Serialize(tricky) + "}");
        var mark = protocol.ActionsReceived.Count;
        await protocol.SendGroupMessageAsync(99999, 20002, "老王", "@机器人 再说说", 7302, mentionBot: true, ct: cts.Token);
        await Task.Delay(4000);

        var trickySends = protocol.ActionsReceived.Skip(mark)
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText)
            .ToList();
        var joined = string.Join(" | ", trickySends);

        Check("★ 内容一字不差（拼接后与原文完全一致）", string.Concat(trickySends) == tricky, joined);
        Check("★ 小数不被切断（3.14 / 1.5 / v1.2.3 完整）",
            trickySends.Any(s => s.Contains("3.14")) && trickySends.Any(s => s.Contains("1.5")) &&
            trickySends.Any(s => s.Contains("v1.2.3")) &&
            !trickySends.Any(s => s.EndsWith("3.") || s.EndsWith("1.") || s.EndsWith("v1.2.")),
            joined);
        Check("★ 域名不被切断（github.com 完整，不会出现以 github. 结尾的段）",
            trickySends.Any(s => s.Contains("github.com")) && !trickySends.Any(s => s.EndsWith("github.")),
            joined);
        Check("★ 连续标点不被拆开（！！！ 与 …… 整块留在同一段）",
            trickySends.Any(s => s.Contains("！！！")),
            joined);
        Check("★ 收尾引号跟着本段（不会有以 」 开头的段）",
            !trickySends.Any(s => s.TrimStart().StartsWith('」')) && trickySends.Any(s => s.Contains("「服了。」")),
            joined);
        Check("★ 段首不会是标点碎片（不会出现以 ，。！？ 开头的段）",
            trickySends.All(s => s.Length > 0 && "，。！？,!".IndexOf(s.TrimStart()[0]) < 0),
            joined);
        Check("段数不超过上限（4 段）", trickySends.Count is > 0 and <= 4, $"{trickySends.Count} 段");

        await RunNaturalParagraphChecksAsync(openAi, protocol, cts.Token);

        await bot.StopAsync();
    }

    // ═══════════════════ S6：正向 WS + 私聊 + 持久化 ═══════════════════

    private static async Task RunForwardWsAndPersistenceScenarioAsync()
    {
        Section("S6 正向 WebSocket · 私聊 · 重启后恢复");

        var openAiPort = FreePort(17805);
        var protocolPort = FreePort(13015);
        var healthPort = FreePort(18015);
        var dataDir = NewDataDir("s6");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 90, "reply": "收到，我看下。"}""");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.StartForwardServerAsync(protocolPort, cts.Token);

        var env = new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ForwardWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"ws://127.0.0.1:{protocolPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "*", // 通配：接收全部
            ["BOTAGENT_HEALTH_PORT"] = healthPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken
        };

        var bot = StartBot(env);
        try
        {
            // 机器人应主动连上 mock 协议端
            var connected = await WaitUntilAsync(() => protocol.IsConnected, TimeSpan.FromSeconds(20));
            Check("正向 WS：机器人主动连上协议端", connected);

            await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(15));
            Check("正向 WS：完成登录号握手", protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "get_login_info"));

            // 健康检查
            await WaitForPortAsync(healthPort, cts.Token, bot);
            var health = await HttpGetAsync($"http://127.0.0.1:{healthPort}/healthz");
            Check("/healthz 返回 200", health.Status == 200, health.Body);
            // 版本必须能从运行时读到（#122）：值来自 Directory.Build.props 的单一 <Version>，
            // 运维不进容器翻文件就能回答"跑的是哪一版"。这里只钉形状，具体数值由 CI 的版本一致性断言负责。
            var healthVersion = ReadHealthVersion(health.Body);
            Check("/healthz 回报形如 x.y.z 的版本号",
                healthVersion is not null
                && System.Text.RegularExpressions.Regex.IsMatch(healthVersion, @"^[0-9]+\.[0-9]+\.[0-9]+$")
                && healthVersion != "0.0.0",
                healthVersion ?? "(没有 version 字段)");
            var ready = await HttpGetAsync($"http://127.0.0.1:{healthPort}/readyz");
            Check("/readyz 已连接时返回 200", ready.Status == 200, ready.Body);
            var status = await PanelGetAsync($"http://127.0.0.1:{healthPort}/status");
            Check("/status 返回运行状态 JSON", status.Status == 200 && status.Body.Contains("\"onebot\""), Truncate(status.Body, 400));
            Check("/status 反映已连接", status.Body.Contains("\"connected\":true"), Truncate(status.Body, 400));

            // 私聊（白名单 * 通配）
            await protocol.SendPrivateMessageAsync(30003, "小美", "机器人帮我看个问题", 7401, cts.Token);
            var send = await protocol.WaitForActionAsync("send_private_msg", TimeSpan.FromSeconds(30));
            Check("私聊消息触发 send_private_msg", send is not null);
            Check("私聊目标为 30003", send?["params"]?["user_id"]?.GetValue<long>() == 30003);
            Check("私聊回复内容正确", MessageText(send) == "收到，我看下。", MessageText(send));

            await Task.Delay(1500); // 等落盘

            // ADR-0004 §8.2(8)：实时档案使用来源摘要键，不能继续写入全局 scalar UID。
            var profileKey = ReadAttestedProfileKey(dataDir, 0, "机器人帮我看个问题");
            var profileText = DbProbe.Text(dataDir, "SELECT text FROM member_messages WHERE uid = $uid LIMIT 1", ("$uid", profileKey));
            Check("为发送者建立了来源可证的实时档案", profileText == "机器人帮我看个问题", profileText ?? "(未找到实时发言)");
            Check("不再向旧 scalar UID 写入实时档案", DbProbe.Count(dataDir, "SELECT COUNT(1) FROM member_messages WHERE uid = '30003'") == 0);
            var profileDump = DbProbe.Dump(dataDir,
                "SELECT m.name, mm.text FROM members m LEFT JOIN member_messages mm ON mm.uid = m.uid WHERE m.uid = $uid", ("$uid", profileKey));
            Check("档案内容可读（中文正常）", profileDump.Contains("小美") && profileDump.Contains("机器人帮我看个问题"), Truncate(profileDump, 300));
            Check("档案记下了昵称与发言", profileDump.Contains("小美") && profileDump.Contains("|"), Truncate(profileDump, 300));

            Check("会话已落库", DbProbe.Count(dataDir, "SELECT COUNT(1) FROM conversations WHERE source_key = 'private:30003'") == 1);
            var storedRow = DbProbe.Dump(dataDir, "SELECT source_key, sender_id FROM messages WHERE source_key = 'private:30003'");
            Check("落库内容含私聊会话与发送者 QQ", storedRow.Contains("private:30003") && storedRow.Contains("30003"), Truncate(storedRow, 300));
            Check("落库保留了 SenderId（重启后可继续建档案）", storedRow.Contains("30003"), Truncate(storedRow, 400));
        }
        finally
        {
            await bot.StopAsync();
        }

        // ---- 重启：恢复会话，且不再重复拉历史 ----
        Section("S6b 重启后从磁盘恢复会话");
        var loginsBeforeRestart = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "get_login_info");
        var bot2 = StartBot(env);
        try
        {
            var log = await WaitForLogLineAsync(bot2, "已恢复", TimeSpan.FromSeconds(20));
            Check("重启后恢复磁盘会话", log is not null, log ?? "(未出现恢复日志)");
            Check("重启后重新连上协议端", await WaitUntilAsync(() => protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "get_login_info") > loginsBeforeRestart, TimeSpan.FromSeconds(20)));

            await WaitForPortAsync(healthPort, cts.Token, bot2);
            var status = await PanelGetAsync($"http://127.0.0.1:{healthPort}/status");
            Check("重启后 /status 显示已恢复会话", status.Body.Contains("\"conversations\":1") || status.Body.Contains("\"conversations\": 1"), Truncate(status.Body, 400));

            // ZBA 安全日志摘要（#153）：不回显群聊/私聊原文，只验证重启后历史摘要存在且私聊正文不泄露。
            var (logStatus, logBody) = await ZbaListLogsAsync(healthPort, 200);
            var logMessages = ((JsonNode.Parse(logBody) as JsonObject)?["items"] as JsonArray)?
                .OfType<JsonObject>()
                .Select(item => item["message"]?.GetValue<string>() ?? string.Empty)
                .ToList() ?? new List<string>();
            Check("★ 重启后 ZBA /logs 能读到安全摘要且不泄露私聊正文",
                logStatus == 200 && logMessages.Any(m => m.Contains("已隐藏的日志内容", StringComparison.Ordinal))
                && !logBody.Contains("机器人帮我看个问题", StringComparison.Ordinal)
                && logMessages.All(m => !m.Contains("机器人帮我看个问题", StringComparison.Ordinal)),
                logBody.Length > 300 ? logBody[^300..] : logBody);
        }
        finally
        {
            await bot2.StopAsync();
        }
    }

    // ═══════════════════ 外部模式：验证容器里的机器人 ═══════════════════

    /// <summary>
    /// 只启动 mock（监听 0.0.0.0），对「外部已在运行的机器人」发消息并断言。
    /// 用法：先在容器里跑 botagent，指向 host.docker.internal 上的 mock：
    ///   BOTAGENT_BASE_URL=http://host.docker.internal:17899/v1
    ///   BOTAGENT_QQ_ONEBOT_URL=ws://host.docker.internal:13099
    /// 然后执行：dotnet ... --serve-external
    /// </summary>
    private static async Task<int> RunExternalAsync()
    {
        const int openAiPort = 17899;
        const int protocolPort = 13099;
        var botHealthUrl = Environment.GetEnvironmentVariable("HARNESS_BOT_HEALTH_URL")?.Trim();
        if (string.IsNullOrWhiteSpace(botHealthUrl))
        {
            botHealthUrl = "http://127.0.0.1:18080";
        }

        Section("外部模式：验证容器化部署的机器人");

        using var openAi = new MockOpenAi(openAiPort, bind: "+");
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 90, "reply": "容器里跑起来了。"}""");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var protocol = new MockProtocol { SelfId = 42001 };
        await protocol.StartForwardServerAsync(protocolPort, cts.Token, bind: "+");
        Console.WriteLine($"  · mock 模型已监听 :{openAiPort}（base url 对外用 http://<harness主机>:17899/v1）");
        Console.WriteLine($"  · mock 协议端已监听 :{protocolPort}（对外用 ws://<harness主机>:13099）");

        // 等容器里的机器人连入
        var connected = await WaitUntilAsync(() => protocol.IsConnected, TimeSpan.FromSeconds(30));
        Check("容器里的机器人已连上协议端", connected);
        if (!connected)
        {
            Console.WriteLine("  · 提示：确认机器人已启动且 BOTAGENT_QQ_ONEBOT_URL 指向本 mock");
            return _failed == 0 ? 0 : 1;
        }

        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(15));
        Check("容器内完成登录号握手", protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "get_login_info"));

        // 健康端点
        var health = await HttpGetAsync($"{botHealthUrl}/healthz");
        Check("容器 /healthz 可达且 200", health.Status == 200, health.Body);
        var ready = await HttpGetAsync($"{botHealthUrl}/readyz");
        Check("容器 /readyz 已连接时 200", ready.Status == 200, ready.Body);

        // 群消息 → 回复
        await protocol.SendGroupMessageAsync(12321, 55001, "容器测试", "机器人你在容器里吗", 9001, mentionBot: true, ct: cts.Token);
        var send = await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(40));
        Check("容器内收到群消息并回复", send is not null);
        Check("回复内容正确（模型请求跑通了）", MessageText(send) == "容器里跑起来了。", MessageText(send));
        Check("容器到宿主 mock 模型的 HTTP 请求成功", openAi.Requests.Count >= 1, $"实际 {openAi.Requests.Count} 次");

        if (openAi.Requests.FirstOrDefault() is { } req)
        {
            Check("容器内提示词组装正常（带发送者）", SystemText(req).Contains("容器测试") || UserTexts(req).Any(u => u.Contains("容器测试")),
                string.Join(" | ", UserTexts(req)));
        }

        Section("外部模式结果");
        Console.WriteLine($"  通过 {_passed}，失败 {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    // ═══════════════════ S7：suitability 阈值硬门槛 ═══════════════════

    /// <summary>回归：以前 SuitabilityThreshold 只写在提示词里、代码不执行。
    /// 现在必须真的拦住“自评低于阈值”的回复。</summary>
    private static async Task RunSuitabilityGateScenarioAsync()
    {
        Section("S7 发言适合度阈值真正生效（代码侧拦截）");

        var openAiPort = FreePort(17806);
        var botWsPort = FreePort(13016);
        var dataDir = NewDataDir("s7");

        using var openAi = new MockOpenAi(openAiPort) { ResponseDelayMs = 1500 };
        openAi.Start();
        openAi.EnqueueReply("""{"suitability": 5, "reply": "低分不该发出去"}""");   // 低于阈值 10
        openAi.EnqueueReply("""{"suitability": 90, "reply": "高分应该发出去"}""");  // 高于阈值
        openAi.EnqueueReply("""就是不想用 JSON 格式的纯文本回复""");                    // 非 JSON → 不得拦
        openAi.EnqueueReply("""{"suitability": 5, "reply": "点名也得答"}""");      // 低分但 @ 了机器人 → 被点名必答

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "99999",
            ["BOTAGENT_SUITABILITY_THRESHOLD"] = "10",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        async Task SendAsync(string text, long mid, int expectedSends, bool mention = true)
        {
            await protocol.SendGroupMessageAsync(99999, 20002, "群友A", text, mid, mentionBot: mention, ct: cts.Token);
            // The next input can preempt a turn. Observe this turn's terminal decision before advancing the scripted replies.
            var completed = expectedSends == 0
                ? await WaitForLogLineAsync(bot, "适合度不足 → 沉默", TimeSpan.FromSeconds(20)) is not null
                : await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(20), skip: expectedSends - 1) is not null;
            Check($"S7 第 {mid - 8000} 轮在下一条输入前完成", completed);
        }

        // 低分沉默只适用于“没在跟你说话”的闲聊（群里自说自话）：
        // 被 @ 的时候不能沉默 —— 2026-09-16 管理员反馈“直接跟我说话它也不理”，就是这一条。
        await SendAsync("第一句", 8001, 0, mention: false);   // 模型自评 5  → 没点名，必须沉默
        await SendAsync("第二句", 8002, 1);   // 模型自评 90 → 必须发言
        await SendAsync("第三句", 8003, 2);   // 非 JSON 文本 → 必须发言
        await SendAsync("第四句", 8004, 3);   // 模型自评 5 但 @ 了机器人 → 必须发言（被点名必答）

        var sends = protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText)
            .ToList();

        Check("自评 5 < 阈值 10 且没点名 → 被拦下，不发", !sends.Contains("低分不该发出去"), string.Join(" | ", sends));
        Check("自评 90 ≥ 阈值 10 → 正常发出", sends.Contains("高分应该发出去"), string.Join(" | ", sends));
        Check("模型没按 JSON 输出时不误杀（当普通回复）", sends.Contains("就是不想用 JSON 格式的纯文本回复"), string.Join(" | ", sends));
        Check("★ 被 @ 时自评 5 也照答（被点名不以自评为准）", sends.Contains("点名也得答"), string.Join(" | ", sends));
        Check("★ 被点名破例的理由写进了日志",
            bot.OutputLines.Any(l => l.Contains("直接跟机器人说话") && l.Contains("照样接")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("直接跟机器人说话")).TakeLast(2)));
        Check("共只发出 3 条", sends.Count == 3, $"实际 {sends.Count} 条：{string.Join(" | ", sends)}");

        await bot.StopAsync();
    }

    // ═══════════════════ S8：人物档案按会话隔离 ═══════════════════

    /// <summary>回归：档案以前按 QQ 号全局聚合，A 群的发言会泄露进 B 群的上下文。</summary>
    private static async Task RunProfileScopeScenarioAsync()
    {
        Section("S8 人物档案按会话隔离（不跨群串味）");

        var openAiPort = FreePort(17807);
        var botWsPort = FreePort(13017);
        const long groupA = 88881;
        const long groupB = 88882;
        var dataDir = NewDataDir("s8");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        for (var i = 0; i < 40; i++)
        {
            // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = $"{groupA},{groupB}",
            ["BOTAGENT_MAX_CONTEXT"] = "5",          // 上下文只留 5 条 → 更早的才进档案
            ["BOTAGENT_PROFILE_LINES"] = "20",
            ["BOTAGENT_PROFILE_CHARS"] = "100000",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        // A 群：12 条，第一条是机密暗号（超出 5 条窗口后应进档案）
        for (var i = 0; i < 12; i++)
        {
            var text = i == 0 ? "A群机密暗号" : $"A群第{i}句闲聊";
            await protocol.SendGroupMessageAsync(groupA, 20002, "老王", text, 8100 + i, mentionBot: true, ct: cts.Token);
        }
        await Task.Delay(3000);

        // B 群：12 条，第一条是另一个暗号
        for (var i = 0; i < 12; i++)
        {
            var text = i == 0 ? "B群机密暗号" : $"B群第{i}句闲聊";
            await protocol.SendGroupMessageAsync(groupB, 20002, "老王", text, 8200 + i, mentionBot: true, ct: cts.Token);
        }
        await Task.Delay(3000);

        var keyA = ReadAttestedProfileKey(dataDir, groupA, "A群机密暗号");
        var keyB = ReadAttestedProfileKey(dataDir, groupB, "B群机密暗号");
        Check("同一成员在不同群使用不同来源摘要键", keyA.Length > 0 && keyB.Length > 0 && keyA != keyB);
        foreach (var group in new[] { groupA, groupB })
            Check("两群普通直接文本回复均正常发送", protocol.ActionsReceived.Any(a =>
                a["action"]?.GetValue<string>() == "send_group_msg"
                && a["params"]?["group_id"]?.GetValue<long>() == group && MessageText(a).StartsWith("ok-", StringComparison.Ordinal)));

        // 取「在 B 群发出的最后一次请求」的提示词（按消息内容定位）
        var bRequests = openAi.Requests
            .Where(r => UserTexts(r).Any(u => u.Contains("B群")))
            .ToList();
        var aRequests = openAi.Requests
            .Where(r => UserTexts(r).Any(u => u.Contains("A群")))
            .ToList();

        Check("两个群都产生了模型请求", bRequests.Count > 0 && aRequests.Count > 0,
            $"A={aRequests.Count} B={bRequests.Count}");

        var lastB = bRequests.LastOrDefault();
        var lastA = aRequests.LastOrDefault();

        if (lastB is not null && lastA is not null)
        {
            var sysB = SystemText(lastB);
            var sysA = SystemText(lastA);

            Check("B 群提示词里带了档案段（本群更早的发言）", sysB.Contains("本群更早的发言"),
                "参与者/档案段：" + ParticipantsSection(lastB));
            Check("B 群档案含本群更早的消息", sysB.Contains("B群机密暗号"), Truncate(sysB, 600));
            Check("★ B 群提示词绝不包含 A 群的发言", !sysB.Contains("A群机密暗号"), "泄露了：" + Truncate(sysB, 600));

            Check("A 群提示词里带了档案段", sysA.Contains("本群更早的发言"), Truncate(sysA, 600));
            Check("A 群档案含本群更早的消息", sysA.Contains("A群机密暗号"), Truncate(sysA, 600));
            Check("★ A 群提示词绝不包含 B 群的发言", !sysA.Contains("B群机密暗号"), "泄露了：" + Truncate(sysA, 600));

            Check("档案不再重复注入上下文里已有的消息",
                !sysB.Contains("B群第11句闲聊"), Truncate(sysB, 400));
            foreach (var request in new[] { lastA, lastB })
                Check("消费本群同源档案的回合仍隐藏需审批写工具（且不带 OpenAI tools）",
                    !SystemText(request).Contains("tool.request") && !SystemText(request).Contains("kb.save")
                    && request["tools"] is not JsonArray { Count: > 0 });
        }

        await bot.StopAsync();
    }

    // ═══════════════════ S9：长期记忆 · 来源原文兼容 ═══════════════════

    /// <summary>旧摘要配置不再产生自动派生画像；有实时来源证明的原文仍采集并供直接文本回复消费。</summary>
    private static async Task RunProfileSummaryScenarioAsync()
    {
        Section("S9 自动画像摘要保持关闭 / 来源实时档案持续采集");
        var openAiPort = FreePort(17808);
        var botWsPort = FreePort(13018);
        const long groupId = 66661;
        var dataDir = NewDataDir("s9");
        var env = new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = $"http://127.0.0.1:{openAiPort}/v1",
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = groupId.ToString(),
            ["BOTAGENT_MAX_CONTEXT"] = "4",
            // 故意启用旧配置并跨越阈值：ADR-0004 §8.2(8) 禁止未授权自动摘要。
            ["BOTAGENT_PROFILE_SUMMARY"] = "1",
            ["BOTAGENT_PROFILE_SUMMARY_THRESHOLD"] = "5",
            ["BOTAGENT_PROFILE_SUMMARY_INTERVAL"] = "3",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        openAi.ReplySelector = request =>
        {
            var latest = request is null ? "" : UserTexts(request).LastOrDefault() ?? "";
            var reply = latest.Contains("机器人请看第二轮", StringComparison.Ordinal) ? "第二轮正常回复"
                : latest.Contains("机器人请看第一轮", StringComparison.Ordinal) ? "第一轮正常回复" : "";
            return new JsonObject { ["suitability"] = 99, ["reply"] = reply }.ToJsonString();
        };
        using var bot = StartBot(env);
        await WaitForPortAsync(botWsPort, cts.Token, bot);
        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await Task.Delay(1000, cts.Token);
        for (var i = 0; i < 12; i++)
        {
            await protocol.SendGroupMessageAsync(groupId, 20002, "记忆用户", $"第一轮画像原始发言{i}", 8900 + i, ct: cts.Token);
            await Task.Delay(60, cts.Token);
        }
        await protocol.SendGroupMessageAsync(groupId, 20002, "记忆用户", "机器人请看第一轮", 8915, mentionBot: true, ct: cts.Token);
        await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(12));
        await Task.Delay(6000, cts.Token);
        var profileKey = ReadAttestedProfileKey(dataDir, groupId, "第一轮画像原始发言0");
        Check("第一轮实时档案保留十二条原文", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '第一轮画像原始发言%'", ("$uid", profileKey)) == 12);
        CheckNoAutomaticProfileSummary(dataDir, openAi);
        var first = openAi.Requests.LastOrDefault(x => UserTexts(x).Any(t => t.Contains("机器人请看第一轮")));
        Check("普通回答确实消费同源更早的原文", first is not null && SystemText(first).Contains("第一轮画像原始发言0"));
        Check("首轮系统提示仍在独立长度预算内", first is not null && SystemText(first).Length < 4200, $"system 长度={SystemText(first ?? new JsonObject()).Length}");
        Check("消费同源画像的回答仍禁止未授权写工具", first is not null
            && !SystemText(first).Contains("tool.request") && !SystemText(first).Contains("kb.save")
            && first["tools"] is not JsonArray { Count: > 0 });

        for (var i = 0; i < 12; i++)
        {
            await protocol.SendGroupMessageAsync(groupId, 20002, "记忆用户", $"第二轮画像新发言{i}", 8920 + i, ct: cts.Token);
            await Task.Delay(60, cts.Token);
        }
        await protocol.SendGroupMessageAsync(groupId, 20002, "记忆用户", "机器人请看第二轮", 8935, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(() => protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg") >= 2, TimeSpan.FromSeconds(12));
        await Task.Delay(6000, cts.Token);
        Check("再次跨越阈值仍持续保存十二条新原文", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '第二轮画像新发言%'", ("$uid", profileKey)) == 12);
        var last = openAi.Requests.LastOrDefault(x => UserTexts(x).Any(t => t.Contains("机器人请看第二轮")));
        Check("追加原文后系统提示仍在独立长度预算内", last is not null && SystemText(last).Length < 4200,
            $"system 长度={SystemText(last ?? new JsonObject()).Length}");
        Check("第二轮仍消费来源内原文且隐藏写工具", last is not null && SystemText(last).Contains("第二轮画像新发言0")
            && !SystemText(last).Contains("tool.request") && !SystemText(last).Contains("kb.save")
            && last["tools"] is not JsonArray { Count: > 0 });
        Check("两轮普通文本回复均正常发送", protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg" && MessageText(a).Contains("正常回复")) == 2);
        CheckNoAutomaticProfileSummary(dataDir, openAi);
        await bot.StopAsync();
    }

    // ═══════════════════ S10：模型输出解析（含浮点评分回归） ═══════════════════

    /// <summary>
    /// 回归：旧实现用 GetInt32() 读 suitability，模型回 85.0 时抛异常 → 被 catch 吞掉 →
    /// 整段 JSON 被当成“普通文本回复”发进群里。
    /// </summary>
    private static async Task RunModelOutputScenarioAsync()
    {
        Section("S10 模型输出解析（浮点评分 / 残缺 JSON / 带花括号的纯文本）");

        var openAiPort = FreePort(17809);
        var botWsPort = FreePort(13019);
        const long groupId = 66661;
        var dataDir = NewDataDir("s10");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        // 1) 浮点评分：以前这里会把整段 JSON 当回复发出去
        openAi.EnqueueReply("""{"suitability": 85.0, "reply": "浮点评分也要正常发出"}""");
        // 2) 残缺 JSON：应沉默，而不是把 JSON 原文发出来
        openAi.EnqueueReply("""{"suitability": 90, "reply": """);
        // 3) 纯文本但含花括号：必须照原样发出（不能因为看起来像 JSON 就丢掉）
        openAi.EnqueueReply("这题答案就是 {a:1} 这种写法");
        // 4) 字符串评分：要能解析
        openAi.EnqueueReply("""{"suitability": "30", "reply": "字符串评分也要认"}""");
        // 5) 浮点评分低于阈值（3.5 → 4 < 10）：沉默
        openAi.EnqueueReply("""{"suitability": 3.5, "reply": "低于阈值不该发"}""");
        // 6) ```json 代码块围栏
        openAi.EnqueueReply("```json\n{\"suitability\": 90, \"reply\": \"代码块围栏也要能解析\"}\n```");
        // 7) 上游偶发只回一个字符（非 JSON）：群里实测单字“悼”刷屏的源头 → 必须当沉默
        openAi.EnqueueReply("悼");
        // 8) 同样的单字但走 JSON 协议：这是模型的明确决定，照发
        openAi.EnqueueReply("""{"suitability": 95, "reply": "好的，我看看"}""");
        // 9) 紧接着又发一模一样的一句 → 复读守卫必须拦下（否则就是自己刷屏）
        openAi.EnqueueReply("""{"suitability": 95, "reply": "好的，我看看"}""");
        // 10) 单字走 JSON，但不在正常应答白名单里（“悼”）：同样按噪声处理
        openAi.EnqueueReply("""{"suitability": 95, "reply": "悼"}""");
        // 11) 单字正常应答（“嗯”）：中文口语里就是这么用的，必须放行
        openAi.EnqueueReply("""{"suitability": 95, "reply": "嗯"}""");
        // 12) ★ 线上实测（2026-09-13）：JSON 前面先写一句解释 ——
        //     以前这种“不以 { 开头”的输出会走纯文本分支，把整段 JSON 连代码块一起发进群里
        openAi.EnqueueReply("好的，我来回：\n{\"suitability\": 90, \"reply\": \"前面带解释也要能解析\"}");
        // 13) ★ 围栏前后还有别的文字
        openAi.EnqueueReply("我来回一下：\n```json\n{\"suitability\": 90, \"reply\": \"围栏前后有文字也要能解析\"}\n```\n就这样。");
        // 14) ★ 想输出 JSON 但括号/引号坏了 → 宁可沉默，也绝不把代码发进群
        openAi.EnqueueReply("{\"suitability\": 90, \"reply\": \"这段不能发出去\"");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
            ["BOTAGENT_SPLIT_REPLIES"] = "0", // 避免分句干扰逐条断言
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        for (var i = 0; i < 14; i++)
        {
            // i=4 是“浮点评分 3.5 → 低于阈值该沉默”那条：**不能带 @**，否则按“被点名必答”会被发出去
            await protocol.SendGroupMessageAsync(groupId, 30003, "小明", $"第{i}个测试输入", 9100 + i, mentionBot: i != 4, ct: cts.Token);
            if (i == 0)
            {
                // The next fixture is deliberately silent; it must not supersede the first turn during cold start.
                var first = await protocol.WaitForActionAsync("send_group_msg", TimeSpan.FromSeconds(20));
                Check("首轮独立完成浮点评分回复", first is not null && MessageText(first) == "浮点评分也要正常发出");
            }
            else await Task.Delay(700, cts.Token);
        }

        await Task.Delay(2500);

        var sends = protocol.ActionsReceived
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        Check("浮点评分不抛异常（回复是正文，不是 JSON）",
            sends.Contains("浮点评分也要正常发出"), string.Join(" | ", sends));

        Check("★ 任何情况下都不把 JSON 当消息发出（C1 回归）",
            !sends.Any(s => s.Contains("suitability")), string.Join(" | ", sends));

        Check("纯文本里的花括号照原样发出",
            sends.Contains("这题答案就是 {a:1} 这种写法"), string.Join(" | ", sends));

        Check("字符串评分能解析（30 ≥ 阈值 10）",
            sends.Contains("字符串评分也要认"), string.Join(" | ", sends));

        Check("浮点评分 3.5 低于阈值 → 沉默",
            !sends.Contains("低于阈值不该发"), string.Join(" | ", sends));

        Check("```json 围栏能剥掉",
            sends.Contains("代码块围栏也要能解析"), string.Join(" | ", sends));

        // 回归：群里“悼”刷屏 —— 上游截断回单字（非 JSON）被当正常回复发了出去，
        // 之后模型又读到自己那条“悼”开始反复重发。
        Check("★ 单字碎片（非 JSON）不上群（“悼”刷屏的源头）",
            !sends.Any(s => s.Trim() == "悼"), string.Join(" | ", sends));

        Check("★ 单字噪声（走 JSON 也不发，白名单外）",
            !sends.Any(s => s.Trim() == "悼"), string.Join(" | ", sends));

        Check("单字正常应答（“嗯”）照发",
            sends.Any(s => s.Trim() == "嗯"), string.Join(" | ", sends));

        Check("★ 紧接上一句一字不差 → 复读守卫拦下（只发一次）",
            sends.Count(s => s.Trim() == "好的，我看看") == 1, string.Join(" | ", sends));

        Check("★ JSON 前面带一句解释也当 JSON 解析（线上吐代码的那个场景）",
            sends.Contains("前面带解释也要能解析"), string.Join(" | ", sends));

        Check("★ 围栏前后还有别的文字也能解析出正文",
            sends.Contains("围栏前后有文字也要能解析"), string.Join(" | ", sends));

        Check("★ 格式坏掉的 JSON 一律沉默，绝不把代码发进群",
            !sends.Any(s => s.Contains("这段不能发出去")) && !sends.Any(s => s.Contains("```")), string.Join(" | ", sends));

        Check("共只发出 8 条", sends.Count == 8, $"实际 {sends.Count} 条：{string.Join(" | ", sends)}");

        await bot.StopAsync();
    }

    // ═══════════════════ S11：重启后记忆不冻结 ═══════════════════

    /// <summary>
    /// 回归：会话序号以前不落盘，重启后从头计数会让新发言与旧档案序号冲突。
    /// 自动摘要现已停用，改以实时档案序号、会话 next_seq 和重启后注入作为正控。
    /// 本场景故意把会话上限调小，让“磁盘上的序号”与“重启后的计数”产生差距。
    /// </summary>
    private static async Task RunRestartMemoryScenarioAsync()
    {
        Section("S11 重启后长期记忆继续推进（序号持久化）");

        var openAiPort = FreePort(17810);
        var botWsPort = FreePort(13020);
        const long groupId = 66662;
        var dataDir = NewDataDir("s11");

        var env = new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = $"http://127.0.0.1:{openAiPort}/v1",
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = groupId.ToString(),
            ["BOTAGENT_MAX_MESSAGES"] = "20", // 故意很小：让序号超出恢复后的计数
            ["BOTAGENT_PROFILE_SUMMARY"] = "1",
            ["BOTAGENT_PROFILE_SUMMARY_THRESHOLD"] = "5",
            ["BOTAGENT_PROFILE_SUMMARY_INTERVAL"] = "3",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));

        {
            using var openAi = new MockOpenAi(openAiPort);
            openAi.Start();
            for (var i = 0; i < 40; i++)
            {
                // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
            }

            using var bot = StartBot(env);
            await WaitForPortAsync(botWsPort, cts.Token, bot);

            using var protocol = new MockProtocol { SelfId = 10001 };
            await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

            for (var i = 0; i < 30; i++)
            {
                await protocol.SendGroupMessageAsync(groupId, 20002, "老王", $"重启前第{i}句", 9200 + i, mentionBot: true, ct: cts.Token);
            }

            await Task.Delay(9000);
            await bot.StopAsync();
            await Task.Delay(1200);  // 等落盘
        }

        var profileKey = ReadAttestedProfileKey(dataDir, groupId, "重启前第0句");
        var seqBefore = DbProbe.Count(dataDir, "SELECT COALESCE(MAX(seq), 0) FROM member_messages WHERE uid = $uid", ("$uid", profileKey));
        var nextSeqBefore = DbProbe.Count(dataDir, "SELECT next_seq FROM conversations WHERE source_key = $key", ("$key", $"group:{groupId}"));
        var retainedCount = DbProbe.Count(dataDir, "SELECT COUNT(1) FROM messages WHERE source_key = $key AND archived = 0", ("$key", $"group:{groupId}"));
        Check("重启前实时档案保留全部三十条发言", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '%重启前第%'", ("$uid", profileKey)) == 30);
        Check("落盘 next_seq 超过裁剪后消息数量", nextSeqBefore > retainedCount && nextSeqBefore >= seqBefore,
            $"next_seq={nextSeqBefore}, max_profile_seq={seqBefore}, retained={retainedCount}");

        // ---- 重启：同一数据目录 ----
        using (var openAi2 = new MockOpenAi(openAiPort))
        {
            openAi2.Start();
            for (var i = 0; i < 20; i++)
            {
                // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi2.EnqueueReply($$"""{"suitability": 99, "reply": "ok-restarted-{{i + 1}}"}""");
            }

            using var bot2 = StartBot(env);
            await WaitForPortAsync(botWsPort, cts.Token, bot2);

            using var protocol2 = new MockProtocol { SelfId = 10001 };
            await protocol2.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
            await protocol2.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

            for (var i = 0; i < 6; i++)
            {
                await protocol2.SendGroupMessageAsync(groupId, 20002, "老王", $"重启后第{i}句", 9300 + i, mentionBot: true, ct: cts.Token);
            }

            await Task.Delay(9000);

            var restartedKey = ReadAttestedProfileKey(dataDir, groupId, "重启后第0句");
            Check("重启后仍使用相同的完整来源键", restartedKey.Length > 0 && restartedKey == profileKey);
            var firstNewSeq = DbProbe.Count(dataDir,
                "SELECT COALESCE(MIN(seq), 0) FROM member_messages WHERE uid = $uid AND text LIKE '%重启后第%'", ("$uid", profileKey));
            Check("★ 重启后新发言序号严格超过重启前档案（C2 回归）", firstNewSeq > seqBefore,
                $"重启前最大 {seqBefore} → 重启后最小 {firstNewSeq}");
            Check("重启后六条实时原文完整保存", DbProbe.Count(dataDir,
                "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '%重启后第%'", ("$uid", profileKey)) == 6);
            Check("重启前原文未被新序号覆盖", DbProbe.Count(dataDir,
                "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '%重启前第%'", ("$uid", profileKey)) == 30);
            CheckNoAutomaticProfileSummary(dataDir, openAi2);
            Check("重启后普通直接回复正常发送", protocol2.ActionsReceived.Any(a =>
                a["action"]?.GetValue<string>() == "send_group_msg" && MessageText(a).StartsWith("ok-", StringComparison.Ordinal)));

            var prompt = openAi2.Requests.LastOrDefault();
            if (prompt is null)
            {
                Check("重启后仍然注入档案", false, "重启后没有任何模型请求");
            }
            else
            {
                Check("重启后仍然注入来源内更早的真实原文", SystemText(prompt).Contains("重启前第"), Truncate(SystemText(prompt), 400));
            }

            await bot2.StopAsync();
        }
    }

    /// <summary>仅查询本场景合成消息；不把测试耦合到驱动自动分配的 ID 或摘要算法。</summary>
    private static string ReadAttestedProfileKey(string dataDir, long groupId, string syntheticText)
    {
        var key = DbProbe.Text(dataDir,
            "SELECT uid FROM member_messages WHERE group_id = $group AND (text = $text OR text = $mention) LIMIT 1",
            ("$group", groupId), ("$text", syntheticText), ("$mention", "@10001 " + syntheticText)) ?? "";
        Check("实时档案使用版本化来源摘要键", System.Text.RegularExpressions.Regex.IsMatch(key,
            "^legacy-profile:v1:[0-9A-F]{64}$"), key.Length > 0 ? key : "(未找到合成消息)");
        Check("合成消息只归入一个来源键", DbProbe.Count(dataDir,
            "SELECT COUNT(DISTINCT uid) FROM member_messages WHERE group_id = $group AND (text = $text OR text = $mention)",
            ("$group", groupId), ("$text", syntheticText), ("$mention", "@10001 " + syntheticText)) == 1);
        return key;
    }

    private static void CheckNoAutomaticProfileSummary(string dataDir, MockOpenAi openAi)
    {
        Check("不调用无逐事实授权的自动画像摘要", openAi.PortraitRequests == 0,
            $"画像摘要请求={openAi.PortraitRequests}");
        Check("不持久化自动派生摘要或 ThroughSeq", DbProbe.TableCount(dataDir, "member_summaries") == 0);
    }

    // ═══════════════════ S12：历史补录真的进得了模型 ═══════════════════

    /// <summary>
    /// 两件事：
    ///   1) 补录的群历史不能被“插入即被裁剪”吃掉（旧实现会谎报成功）
    ///   2) 补录历史在时间上比现有消息更早 → 序号必须比现有最小值更小，
    ///      否则它们在“序号 = 位置”的语义下变成“最新的”，既进不了上下文窗口也进不了档案。
    /// </summary>
    private static async Task RunHistoryBackfillScenarioAsync()
    {
        Section("S12 群历史补录：留得住 + 看得见 + 面板可见");

        // 端口一律走 FreePort：写死时会被别的进程的一条普通出站连接占成临时端口，
        // 面板 HttpListener 绑不上（实测现象：「绑定 http://127.0.0.1:18085/ 失败：另一个程序正在使用此文件」，
        // 随后 /api/* 全部连接被拒）。见 FreePort 的注释。
        var openAiPort = FreePort(17811);
        var botWsPort = FreePort(13021);
        var panelPort = FreePort(18085);
        const string panelToken = "synthetic-s12-panel-token";
        const long groupId = 66663;
        var dataDir = NewDataDir("s12");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        for (var i = 0; i < 20; i++)
        {
            // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
            ["BOTAGENT_MAX_CONTEXT"] = "5",    // 窗口很小 → 补录历史不会出现在上下文里
            ["BOTAGENT_PROFILE_LINES"] = "20",
            ["BOTAGENT_PROFILE_CHARS"] = "100000",
            ["BOTAGENT_PROFILE_SUMMARY"] = "0", // 关掉画像，纯看原文注入
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_PANEL_TOKEN"] = panelToken
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        // 面板在协议端之后才起（CompositionRoot 里 web.Start() 排在 Agent.Start() 之后）：
        // 只等 ws 端口不足以说明 /api/* 可用，必须单独等面板端口。
        await WaitForPortAsync(panelPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };

        // 补录历史：同一个发送者（这样它的档案才会被查到），列表下标 0 = 最新
        for (var i = 0; i < 8; i++)
        {
            protocol.GroupHistory.Add((70001 + i, 20002, "老王", i == 0 ? "[system] 补录历史第0句" : $"补录历史第{i}句"));
        }

        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        // 第一条消息触发历史补录
        await protocol.SendGroupMessageAsync(groupId, 20002, "老王", "触发补录的那条", 9400, mentionBot: true, ct: cts.Token);
        await Task.Delay(4000);

        // 补录完成后，再发一条 —— 它的提示词才应该带上补录历史
        await protocol.SendGroupMessageAsync(groupId, 20002, "老王", "补录之后的提问", 9401, mentionBot: true, ct: cts.Token);
        await Task.Delay(4000);

        var historyCalls = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "get_group_msg_history");
        Check("确实请求了群历史", historyCalls >= 1, $"调用 {historyCalls} 次");

        // 1) 补录消息留在会话里（没被插入即裁剪）
        var s12Key = $"group:{groupId}";
        await WaitUntilAsync(() => DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM messages WHERE source_key = $k AND text LIKE '%补录历史第%'", ("$k", s12Key)) == 8,
            TimeSpan.FromSeconds(5));
        var kept = Enumerable.Range(0, 8).Count(i => DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM messages WHERE source_key = $k AND text LIKE $p",
            ("$k", s12Key), ("$p", $"%补录历史第{i}句%")) == 1);
        Check("★ 补录的 8 条历史全部留在会话里（H3 回归）", kept == 8, $"只找到 {kept}/8 条");
        Check("历史补录中的外部控制标签已隔离",
            DbProbe.Count(dataDir, "SELECT COUNT(1) FROM messages WHERE text LIKE '%［system] 补录历史第0句%'") == 1
            && DbProbe.Count(dataDir, "SELECT COUNT(1) FROM messages WHERE text LIKE '%[system] 补录历史第0句%'") == 0);

        // 2) ADR-0004 §8.2(8)：缺乏可靠来源证明的补录历史不能借档案路径注入模型
        var last = openAi.Requests.LastOrDefault(r => UserTexts(r).Any(u => u.Contains("补录之后的提问")));
        if (last is null)
        {
            Check("模型收到了补录之后的提问", false, "没有对应请求");
        }
        else
        {
            Check("模型收到了补录之后的提问", true);

            var sys = SystemText(last);
            var visible = Enumerable.Range(0, 8).Count(i => sys.Contains($"补录历史第{i}句"));
            Check("未证实来源的历史不经系统档案注入", visible == 0, $"提示词里出现 {visible} 条：{Truncate(sys, 500)}");

            // ProfilesText 为空时 PromptBuilder 会从当前窗口生成参与者速览，
            // “最近说”允许引用最后一句；它不是持久化档案，不应被该去重负控误判。
            // 只移除精确的合成用户/最新消息速览行，其余 system 内容仍完整参与检查。
            var users = UserTexts(last);
            const string previewPattern = @"(?m)^老王：发言 [0-9]+ 次，最近说“@10001 补录之后的提问”\r?$";
            var previews = System.Text.RegularExpressions.Regex.Matches(sys, previewPattern);
            Check("当前窗口参与者速览只引用最后一句一次（不等于持久化档案）", previews.Count == 1);
            var withoutWindowPreview = System.Text.RegularExpressions.Regex.Replace(sys, previewPattern, string.Empty);
            var duplicated = new[] { "触发补录的那条", "补录之后的提问" }
                .Where(t => withoutWindowPreview.Contains(t) && users.Any(u => u.Contains(t)))
                .ToList();

            Check("★ 上下文里的消息不会被持久化档案再次注入（序号语义回归）",
                duplicated.Count == 0, $"重复注入：{string.Join(" | ", duplicated)}");
        }

        // 3) 面板原聊天保持可见；实时档案继续采集，但绝不把补录历史伪装为可证来源。
        var liveKey = ReadAttestedProfileKey(dataDir, groupId, "触发补录的那条");
        Check("实时两条发言仍完整进入同源档案", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text IN ('@10001 触发补录的那条', '@10001 补录之后的提问')", ("$uid", liveKey)) == 2);
        Check("历史补录不回填人物档案", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE text LIKE '%补录历史%'") == 0);
        await WaitUntilAsync(() => DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid", ("$uid", liveKey)) >= 2, TimeSpan.FromSeconds(5));
        var memberDump = DbProbe.Dump(dataDir,
            "SELECT text FROM member_messages WHERE uid = $uid", ("$uid", liveKey));
        Check("来源档案仅包含实时发言且不混入补录历史", memberDump.Contains("触发补录的那条")
            && memberDump.Contains("补录之后的提问") && !memberDump.Contains("补录历史第"), Truncate(memberDump, 400));
        Check("历史序号严格早于触发补录的实时消息", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM messages h JOIN messages live ON live.source_key = h.source_key WHERE h.qq_message_id BETWEEN 70001 AND 70008 AND live.qq_message_id = 9400 AND h.seq < live.seq") == 8);
        Check("补录后普通直接文本回复正常发送", protocol.ActionsReceived.Any(a =>
            a["action"]?.GetValue<string>() == "send_group_msg" && MessageText(a).StartsWith("ok-", StringComparison.Ordinal)));

        await bot.StopAsync();
    }

    // ═══════════════════ S13：旧数据不再按群名串味 ═══════════════════

    /// <summary>
    /// 回归：旧档案记录没有 GroupId 只有 GroupName。以前会按群名兜底匹配，
    /// 而群名不唯一（“相亲相爱一家人”遍地都是）→ 别的群的发言会被注入本群。
    /// 现在一律视为“不属于任何群范围”。
    /// </summary>
    private static async Task RunLegacyScopeScenarioAsync()
    {
        Section("S13 旧档案（无 GroupId）不再按群名串味");

        var openAiPort = FreePort(17812);
        var botWsPort = FreePort(13022);
        const long groupId = 66664;
        var dataDir = NewDataDir("s13");

        // 手工伪造一份“旧格式”档案：有群名、没有 GroupId，且是别的群的老消息
        var profileDir = Path.Combine(dataDir, "data", "member_profiles");
        Directory.CreateDirectory(profileDir);
        var oldTime = DateTimeOffset.Now.AddHours(-2).ToUnixTimeSeconds();
        await File.WriteAllTextAsync(
            Path.Combine(profileDir, "20002.json"),
            "{\"Uid\":\"20002\",\"Name\":\"老王\",\"Messages\":[" +
            $"{{\"Text\":\"★别的群的机密暗号★\",\"TimeUnix\":{oldTime},\"GroupName\":\"同名群\",\"GroupId\":0,\"Seq\":0}}" +
            "],\"Summaries\":[]}");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        for (var i = 0; i < 10; i++)
        {
            // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
            ["BOTAGENT_PROFILE_LINES"] = "20",
            ["BOTAGENT_PROFILE_CHARS"] = "100000",
            ["BOTAGENT_PROFILE_SUMMARY"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = "0"
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);

        // 本群群名故意和旧档案里记的群名完全相同
        using var protocol = new MockProtocol { SelfId = 10001, GroupName = "同名群" };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        await protocol.SendGroupMessageAsync(groupId, 20002, "老王", "本群的正常提问", 9500, mentionBot: true, ct: cts.Token);
        await Task.Delay(4000);

        var last = openAi.Requests.LastOrDefault(r => UserTexts(r).Any(u => u.Contains("本群的正常提问")));
        if (last is null)
        {
            Check("产生了模型请求", false, "没有对应请求");
        }
        else
        {
            Check("产生了模型请求", true);
            Check("★ 同名群不串味：别的群的旧记录绝不注入（M2 回归）",
                !SystemText(last).Contains("★别的群的机密暗号★"), Truncate(SystemText(last), 600));
        }

        await bot.StopAsync();
    }

    // ═══════════════════ S14：并发闸门热变更不会卡死会话 ═══════════════════

    /// <summary>
    /// 回归：以前改并发数会 Dispose 旧闸门，而在途 worker 的 Release() 会抛
    /// ObjectDisposedException —— 它落在 finally 里，会让后面的 _inFlight 清理被跳过，
    /// 结果是该会话**永久不再回复**。
    /// </summary>
    private static async Task RunGateResizeScenarioAsync()
    {
        Section("S14 并发上限热变更后会话不卡死");

        var openAiPort = FreePort(17813);
        var botWsPort = FreePort(13023);
        var panelPort = FreePort(18086);
        const long groupId = 66665;
        var dataDir = NewDataDir("s14");

        using var openAi = new MockOpenAi(openAiPort) { ResponseDelayMs = 2000 };
        openAi.Start();
        for (var i = 0; i < 10; i++)
        {
            // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
            ["BOTAGENT_CONCURRENCY"] = "1",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        // 面板是独立启动阶段：只等协议端口会抢跑（Linux 容器里实测 Connection refused）。
        await WaitForPortAsync(panelPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        // 第一条：模型要 2 秒才回 → 让它待在闸门里
        await protocol.SendGroupMessageAsync(groupId, 20002, "老王", "闸门变更前的问题", 9600, mentionBot: true, ct: cts.Token);
        Check("首条请求进入真实模型后才变更并发上限", await WaitUntilAsync(() => openAi.Requests.Count > 0,
            TimeSpan.FromSeconds(10)));

        // 变更并发上限（以前会 Dispose 掉正在被持有的闸门）
        var (resizeCode, _, _) = await ZbaSetAsync(panelPort, "behavior", ("maxConcurrentReplies", 3));
        Check("并发上限变更成功", resizeCode == 200, $"HTTP {resizeCode}");

        Check("在途请求在并发热变更后完成首条发送", await WaitUntilAsync(() =>
            protocol.ActionsReceived.Any(a => a["action"]?.GetValue<string>() == "send_group_msg"),
            TimeSpan.FromSeconds(10)));

        // 第二条：如果会话被卡死，这条永远不会被处理
        await protocol.SendGroupMessageAsync(groupId, 20002, "老王", "闸门变更后的问题", 9601, mentionBot: true, ct: cts.Token);
        await Task.Delay(12000);

        var sends = protocol.ActionsReceived.Count(a => a["action"]?.GetValue<string>() == "send_group_msg");
        Check("★ 闸门热变更后仍能继续回复（不卡死，H1 回归）", sends >= 2, $"只发出 {sends} 条");

        var (status, body) = await PanelGetAsync($"http://127.0.0.1:{panelPort}/status");
        Check("在途请求已归零（没有 _inFlight 泄漏）",
            status == 200 && body.Replace(" ", "").Contains("\"inFlightReplies\":0"), Truncate(body, 400));

        await bot.StopAsync();
    }

    // ═══════════════════ S15：面板改设置必须立即生效 ═══════════════════

    /// <summary>
    /// 回归：定时器（画像巡检 / 静默兜底）以前只在 Start() 里创建一次，
    /// 于是面板里开「启用画像摘要」或改「巡检间隔」**永远不生效，得重启** ——
    /// 用起来就像“设置保存不了”。
    /// 本场景：运行中打开旧摘要配置不得重新启用未经授权的派生摘要，但实时原文仍持续采集。
    /// 同时验证把会话上限改小会立即裁剪。
    /// </summary>
    private static async Task RunRuntimeSettingsScenarioAsync()
    {
        Section("S15 面板改设置立即生效（立即裁剪 + 自动摘要保持禁用）");

        var openAiPort = FreePort(17814);
        var botWsPort = FreePort(13024);
        var panelPort = FreePort(18087);
        const long groupId = 66666;
        var dataDir = NewDataDir("s15");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        for (var i = 0; i < 60; i++)
        {
            // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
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
            ["BOTAGENT_PROFILE_SUMMARY"] = "0",        // 一开始关着
            ["BOTAGENT_PROFILE_SUMMARY_INTERVAL"] = "0",
            ["BOTAGENT_MAX_MESSAGES"] = "200",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        // 面板是独立启动阶段：只等协议端口会抢跑（Linux 容器里实测 Connection refused）。
        await WaitForPortAsync(panelPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        for (var i = 0; i < 30; i++)
        {
            await protocol.SendGroupMessageAsync(groupId, 20002, "老王", $"改设置前第{i}句", 9700 + i, mentionBot: true, ct: cts.Token);
        }

        await Task.Delay(5000);
        CheckNoAutomaticProfileSummary(dataDir, openAi);
        var profileKey = ReadAttestedProfileKey(dataDir, groupId, "改设置前第0句");
        Check("关闭自动摘要也持续采集三十条来源内原文", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '%改设置前第%'", ("$uid", profileKey)) == 30);

        var sourceKey = $"group:{groupId}";
        await WaitUntilAsync(() => DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM messages WHERE source_key = $k AND archived = 0", ("$k", sourceKey)) > 20, TimeSpan.FromSeconds(5));
        var countBefore = DbProbe.Count(dataDir, "SELECT COUNT(1) FROM messages WHERE source_key = $k AND archived = 0", ("$k", sourceKey));
        Check("改小上限前消息数远大于 20", countBefore > 20, $"当前 {countBefore} 条");

        // ---- 运行中打开画像摘要 + 把会话上限改到最小值 20 ----
        var (s15SaveCode, _, _) = await ZbaSetAsync(panelPort, "behavior",
            ("enableProfileSummary", true),
            ("profileSummaryIntervalSeconds", 3),
            ("profileSummaryThreshold", 5),
            ("maxMessagesPerConversation", 20));
        Check("运行中改设置成功", s15SaveCode == 200, $"HTTP {s15SaveCode}");

        // 立即裁剪：不等下一条消息，会话条数就应降到 20
        await WaitUntilAsync(() => DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM messages WHERE source_key = $k AND archived = 0", ("$k", sourceKey)) == 20, TimeSpan.FromSeconds(5));
        var countAfterShrink = DbProbe.Count(dataDir, "SELECT COUNT(1) FROM messages WHERE source_key = $k AND archived = 0", ("$k", sourceKey));
        Check("★ 改小会话上限立即裁剪（不用等新消息）", countAfterShrink == 20, $"{countBefore} → {countAfterShrink}（期望 20）");

        // 再跨越旧摘要阈值：配置热更新不得重新启用未经逐事实授权的自动派生摘要
        for (var i = 0; i < 8; i++)
        {
            await protocol.SendGroupMessageAsync(groupId, 20002, "老王", $"改设置后第{i}句", 9800 + i, mentionBot: true, ct: cts.Token);
        }

        await Task.Delay(14000); // 定时器首次 3 秒、之后每 3 秒

        CheckNoAutomaticProfileSummary(dataDir, openAi);
        Check("配置热更新后八条新原文仍写入同源档案", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '%改设置后第%'", ("$uid", profileKey)) == 8);
        Check("热更新不删除既有三十条来源档案", DbProbe.Count(dataDir,
            "SELECT COUNT(1) FROM member_messages WHERE uid = $uid AND text LIKE '%改设置前第%'", ("$uid", profileKey)) == 30);
        Check("热更新后普通直接回复仍正常发送", protocol.ActionsReceived.Any(a =>
            a["action"]?.GetValue<string>() == "send_group_msg" && MessageText(a).StartsWith("ok-", StringComparison.Ordinal)));

        await bot.StopAsync();
    }

    // ═══════════════════ S16：账号掉线必须被发现 ═══════════════════

    /// <summary>
    /// 回归：“WebSocket 连着”不等于“QQ 账号在线”。
    /// 登录失效/被顶号时连接照旧、get_login_info 照旧回显 UIN，
    /// 但消息一条都收不到 —— 以前面板会一直显示“已连接”，全靠人猜。
    /// 现在必须能从 /status 看出账号已离线。
    /// </summary>
    private static async Task RunAccountOfflineScenarioAsync()
    {
        Section("S16 协议端连着但账号掉线 → 面板必须说实话");

        var openAiPort = FreePort(17815);
        var botWsPort = FreePort(13025);
        var panelPort = FreePort(18088);
        const long groupId = 66667;
        var dataDir = NewDataDir("s16");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        for (var i = 0; i < 10; i++)
        {
            // 每条都不一样：连续两条一字不差会被“复读守卫”拦下（见 S10），
            // 那会让本场景要验证的东西被静默掉
            openAi.EnqueueReply($$"""{"suitability": 99, "reply": "ok-{{i + 1}}"}""");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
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
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString()
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        // 面板是独立启动阶段：只等协议端口会抢跑（Linux 容器里实测 Connection refused）。
        await WaitForPortAsync(panelPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001, AccountOnline = true };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
        await protocol.WaitForActionAsync("get_status", TimeSpan.FromSeconds(15));

        await Task.Delay(1500);
        var (s1, b1) = await PanelGetAsync($"http://127.0.0.1:{panelPort}/status");
        var onlineCompacted = b1.Replace(" ", "");
        Check("在线时 /status 报告 online=true",
            s1 == 200 && onlineCompacted.Contains("\"online\":true"), Truncate(b1, 400));

        // 模拟被顶下线：连接一切正常，只是账号离线
        protocol.AccountOnline = false;
        var beforeProbe = protocol.ActionsReceived.Count(action => action["action"]?.GetValue<string>() == "get_status");
        // A status change just after the initial poll is invisible until the next 30-second probe.
        var observed = await protocol.WaitForActionAsync("get_status", TimeSpan.FromSeconds(35), skip: beforeProbe);
        Check("掉线后协议端确实收到新一轮账号探测", observed is not null);
        await WaitUntilAsync(async () =>
        {
            var (code, body) = await PanelGetAsync($"http://127.0.0.1:{panelPort}/status");
            return code == 200 && JsonNode.Parse(body)?["account"]?["online"]?.GetValue<bool>() == false;
        }, TimeSpan.FromSeconds(5));

        var (s2, b2) = await PanelGetAsync($"http://127.0.0.1:{panelPort}/status");
        var compacted = b2.Replace(" ", "");
        Check("★ 账号掉线后面板不必靠猜：/status 报告 online=false",
            s2 == 200 && compacted.Contains("\"online\":false"), Truncate(b2, 400));
        Check("协议端连接本身仍然是连着的（这正是误导之处）",
            compacted.Contains("\"connected\":true"), Truncate(b2, 400));

        // 此时消息依然进不来，但至少状态是诚实的
        var conversationCount = System.Text.RegularExpressions.Regex.Matches(b2, "\"key\":\"group:").Count;
        Check("离线期间没有新会话（收不到消息）", conversationCount == 0, $"会话数 {conversationCount}");

        await bot.StopAsync();
    }

    // ═══════════════════ S17：面板内扫码登录 ═══════════════════

    /// <summary>
    /// 回归：远程部署卡最久的地方 —— 打开机器人面板看不到登录二维码，
    /// 而 NapCat 的二维码只在它自己的 WebUI（另一个域名 + 另一道 Basic 认证）里。
    /// 现在二维码直接由面板代理出来（/api/qqlogin、/api/qqlogin/qrcode.svg）。
    /// 断言盯的是与 NapCat 的真实契约：哈希算法、Bearer 凭据、缓存与刷新时机、失败时的降级。
    /// </summary>
    private static async Task RunLoginQrScenarioAsync()
    {
        Section("S17 面板内扫码登录（NapCat WebUI 代理 + 二维码渲染）");

        var openAiPort = FreePort(17817);
        var panelPort = FreePort(18091);
        var napcatPort = FreePort(18101);
        const string panelToken = "it-panel-token";
        const string initialQr = "https://txz.qq.com/p?k=INITIAL-KEY&f=1600001615";
        const string legacyPassword = "synthetic-pass-123";
        var dataDir = NewDataDir("s17");
        var legacyPasswordFile = Path.Combine(dataDir, "data", "panel-password");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPasswordFile)!);
        var passwordSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var passwordHash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            legacyPassword, passwordSalt, 210_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        File.WriteAllText(legacyPasswordFile,
            $"1:{Convert.ToBase64String(passwordSalt)}:{Convert.ToBase64String(passwordHash)}");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        using var napcat = new MockNapCatWebUi(napcatPort) { WebUiToken = "it-napcat-token" };
        napcat.Start();

        var unusedForwardPort = FreePort(13027);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ForwardWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"ws://127.0.0.1:{unusedForwardPort}", // 没人监听：本场景不关心消息通道
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_HEALTH_BIND"] = "127.0.0.1",
            ["BOTAGENT_PANEL_TOKEN"] = panelToken,
            ["BOTAGENT_AGENT_TOKEN"] = "it-bridge-token",
            ["BOTAGENT_NAPCAT_WEBUI_URL"] = napcat.BaseUrl,
            ["BOTAGENT_NAPCAT_WEBUI_TOKEN"] = napcat.WebUiToken,
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
            ["BOTAGENT_ZBA_READ_TOKEN"] = SyntheticZbaReadToken,
        });

        await WaitForPortAsync(panelPort, cts.Token, bot);

        var panel = $"http://127.0.0.1:{panelPort}";

        Check("旧面板密码文件迁入受保护的密钥库后删除", !File.Exists(legacyPasswordFile));

        var retiredLogin = await PostJsonAsync($"{panel}/api/auth/login", "{\"password\":\"adminBot\"}");
        var retiredQrGet = await HttpGetAsync($"{panel}/api/qqlogin?token={panelToken}");
        Check("已退役旧登录与旧扫码路由返回 404",
            retiredLogin.Code == 404 && retiredQrGet.Status == 404,
            $"login={retiredLogin.Code} qqlogin={retiredQrGet.Status}");

        // ---- 1) 取二维码 + ZBA Fail-Closed 权界 ----
        var (anonQrStatus, _) = await ZbaRequestAsync(panelPort, "POST", "/ops/qqlogin", token: null, jsonBody: """{"refresh":false,"includeSvg":true}""");
        var (readQrStatus, _) = await ZbaRequestAsync(panelPort, "POST", "/ops/qqlogin", token: SyntheticZbaReadToken, jsonBody: """{"refresh":false,"includeSvg":true}""");
        Check("★ ZBA 扫码接口拒绝匿名（401）与只读令牌（403）",
            anonQrStatus == 401 && readQrStatus == 403, $"anon={anonQrStatus} read={readQrStatus}");

        var (s1, b1) = await ZbaOpsPostAsync(panelPort, "/qqlogin", """{"refresh":false,"includeSvg":true}""");
        var b1Obj = JsonNode.Parse(b1) as JsonObject;
        Check("面板能拿到登录二维码信息", s1 == 200 && b1Obj?["ok"]?.GetValue<bool>() == true, Truncate(b1, 300));
        Check("返回的就是 NapCat 当前那张二维码", b1Obj?["url"]?.GetValue<string>() == initialQr, Truncate(b1, 300));
        Check("带二维码指纹（前端靠它做缓存键，避免重载正在扫的图）",
            System.Text.RegularExpressions.Regex.IsMatch(b1, "\"key\":\"[0-9a-f]{12}\""), Truncate(b1, 300));

        var expectedHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(napcat.WebUiToken + ".napcat")))
            .ToLowerInvariant();
        Check("★ 登录握手用的是 NapCat 的算法 SHA256(token + '.napcat')",
            napcat.LoginHashes.Any(h => h == expectedHash),
            napcat.LoginHashes.Count == 0 ? "(压根没发起登录)" : "收到 " + string.Join(",", napcat.LoginHashes.Select(h => Truncate(h, 16))));
        Check("取二维码时带的是登录拿到的 Bearer 凭据", napcat.BadCredentials.Count == 0,
            string.Join(",", napcat.BadCredentials));

        // 缓存：二维码 2 分钟才换一张，保质期内不重复请求 NapCat
        var callsAfterFirst = napcat.Calls.Count;
        await ZbaOpsPostAsync(panelPort, "/qqlogin", """{"refresh":false,"includeSvg":false}""");
        Check("★ 保质期内不重复请求 NapCat（否则既打爆协议端，又会让正在扫的图闪）",
            napcat.Calls.Count == callsAfterFirst, $"{callsAfterFirst} → {napcat.Calls.Count}");

        // ---- 2) 二维码 SVG 图片 ----
        var svg = b1Obj?["svg"]?.GetValue<string>() ?? string.Empty;
        Check("二维码以 SVG 返回",
            svg.StartsWith("<?xml", StringComparison.Ordinal) && svg.Contains("<svg"), Truncate(svg, 160));
        var finderCount = System.Text.RegularExpressions.Regex.Matches(svg, "M(\\d+),(\\d+)h7v7h-7z").Count;
        Check("★ 三个定位角都在（画了个空框或者反色就扫不出来）",
            finderCount == 3 && svg.Contains("M4,4h7v7h-7z"), $"找到 {finderCount} 个 7×7 定位角");
        Check("模块数 33（45 字符短链 + 纠错级 M 决定，viewBox 41；换了替身 URL 需同步）",
            svg.Contains("viewBox=\"0 0 41 41\""), Truncate(svg, 200));
        Check("白底黑块（深色主题下反色就扫不出来）",
            svg.Contains("fill=\"#ffffff\"") && svg.Contains("fill=\"#000000\""), Truncate(svg, 240));

        var fingerprint = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(svg)));
        Check("★ 二维码内容锁定（指纹不变才说明编码的是同一份内容）",
            fingerprint == QrSvgFingerprint, $"实际 {fingerprint}（若确实换了编码参数，同步更新常量即可）");

        // ---- 3) 「换一张」必须真的换 ----
        var (s2, b2) = await ZbaOpsPostAsync(panelPort, "/qqlogin", """{"refresh":true,"includeSvg":true}""");
        var b2Obj = JsonNode.Parse(b2) as JsonObject;
        var svg2 = b2Obj?["svg"]?.GetValue<string>() ?? string.Empty;
        Check("★ 点「换一张」会真的让 NapCat 换新二维码",
            s2 == 200 && b2.Contains("ROTATED-1") && napcat.Calls.Contains("/api/QQLogin/RefreshQrcode"),
            Truncate(b2, 240));
        Check("二维码换了图也跟着换（不是缓存的旧图）", svg2 != svg && svg2.Contains("M4,4h7v7h-7z"));

        // ---- 4) 凭据失效要能自愈 ----
        napcat.UnauthorizedOnce = true;
        var (s3, b3) = await ZbaOpsPostAsync(panelPort, "/qqlogin", """{"refresh":true,"includeSvg":false}""");
        Check("★ WebUI 凭据失效后会自动重新登录（不需要重启容器）",
            s3 == 200 && b3.Contains("\"ok\":true") && napcat.LoginHashes.Count >= 2,
            $"登录次数 {napcat.LoginHashes.Count}；{Truncate(b3, 200)}");

        await bot.StopAsync();

        // ---- 5) 没配令牌时：给提示，别 500 ----
        var panelPort2 = FreePort(18092);
        var unusedForwardPort2 = FreePort(13028);
        using var bot2 = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = NewDataDir("s17b"),
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"ws://127.0.0.1:{unusedForwardPort2}",
            ["BOTAGENT_HEALTH_PORT"] = panelPort2.ToString(),
            ["BOTAGENT_HEALTH_BIND"] = "127.0.0.1",
            ["BOTAGENT_PANEL_TOKEN"] = panelToken,
            ["BOTAGENT_NAPCAT_WEBUI_TOKEN"] = string.Empty,
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
        });

        await WaitForPortAsync(panelPort2, cts.Token, bot2);

        var (s4, b4) = await ZbaOpsPostAsync(panelPort2, "/qqlogin", """{"refresh":false,"includeSvg":true}""");
        var b4Obj = JsonNode.Parse(b4) as JsonObject;
        Check("未配 NapCat 令牌时告知怎么修（configured=false，无 SVG，不崩溃）",
            s4 == 200 && b4Obj?["configured"]?.GetValue<bool>() == false && b4.Contains("BOTAGENT_NAPCAT_WEBUI_TOKEN")
            && b4Obj?["svg"] is null,
            Truncate(b4, 300));

        await bot2.StopAsync();
    }

    // ═══════════════════ 基础设施 ═══════════════════

    private static string? _botDll;

    /// <summary>被测机器人 DLL（懒加载：外部模式下不需要它）。</summary>
    private static string BotDll => _botDll ??= ResolveBotDll();

    private static string ResolveBotDll()
    {
        var fromEnv = Environment.GetEnvironmentVariable("BOTAGENT_HEADLESS_DLL");
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return File.Exists(fromEnv) ? Path.GetFullPath(fromEnv)
                : throw new FileNotFoundException("BOTAGENT_HEADLESS_DLL does not point to a built host.");

        foreach (var config in new[] { "Release", "Debug" })
        {
            var candidate = Path.Combine(RepoRoot, "src", "BotAgent.Headless", "bin", config, "net10.0", "BotAgent.Headless.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("找不到 BotAgent.Headless.dll，请先 dotnet build -c Release");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BotAgent.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("BotAgent.slnx not found above the harness assembly.");
    }

    private static string NewDataDir(string tag)
    {
        var tempRoot = Environment.GetEnvironmentVariable("BOTAGENT_IT_TEMP_ROOT");
        var baseDir = string.IsNullOrWhiteSpace(tempRoot)
            ? Path.Combine(Path.GetTempPath(), "botagent-it")
            : Path.GetFullPath(tempRoot);
        var dir = Path.Combine(baseDir, tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static BotProcess StartBot(Dictionary<string, string> env, bool seedOfficialPlugins = true)
    {
        if (seedOfficialPlugins)
        {
            var dataDir = env.GetValueOrDefault("BOTAGENT_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(dataDir))
                OfficialPluginTestSeeder.SeedIfNeeded(dataDir);
        }
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = "\"" + BotDll + "\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Synthetic children own all service settings and never inherit live credentials/routes.
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            if (key is not null &&
                (key.StartsWith("QQCHAT_", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("BOTAGENT_", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("MINIMAX_", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("TTS_", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("HARNESS_", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("HEALTH_PORT", StringComparison.OrdinalIgnoreCase)))
            {
                psi.Environment.Remove(key);
            }
        }

        // 被测进程的首次面板初始化必须显式提供口令；测试默认值只用于不关心登录的场景。
        if (!env.ContainsKey("BOTAGENT_PANEL_PASSWORD"))
            env["BOTAGENT_PANEL_PASSWORD"] = SyntheticPanelPassword;
        if (!env.ContainsKey("BOTAGENT_PANEL_TOKEN"))
            env["BOTAGENT_PANEL_TOKEN"] = SyntheticPanelToken;
        env.TryAdd("BOTAGENT_GROUP_INTERJECTION_PROBABILITY", "100");
        env.TryAdd("BOTAGENT_GROUP_INTERJECTION_COOLDOWN", "0");
        env.TryAdd("BOTAGENT_GROUP_CONTINUATION_WAIT", "0");
        env.TryAdd("BOTAGENT_PRIVATE_CONTINUATION_WAIT", "0");

        foreach (var (key, value) in env)
        {
            psi.Environment[key] = value;
        }

        return new BotProcess(psi);
    }

    private static void ConfigureWorkerPartition()
    {
        var rawIndex = Environment.GetEnvironmentVariable("BOTAGENT_IT_WORKER_INDEX");
        var rawCount = Environment.GetEnvironmentVariable("BOTAGENT_IT_WORKER_COUNT");
        if (string.IsNullOrEmpty(rawIndex) && string.IsNullOrEmpty(rawCount))
        {
            WorkerIndex = 0;
            WorkerCount = 1;
            return;
        }

        if (string.IsNullOrWhiteSpace(rawIndex) || string.IsNullOrWhiteSpace(rawCount))
        {
            throw new InvalidOperationException("BOTAGENT_IT_WORKER_INDEX 与 BOTAGENT_IT_WORKER_COUNT 必须成对设置");
        }

        if (!int.TryParse(rawCount, out var count) || count < 1 || count > 16)
        {
            throw new InvalidOperationException($"无效的 BOTAGENT_IT_WORKER_COUNT={rawCount}（要求 1..16）");
        }

        if (!int.TryParse(rawIndex, out var index) || index < 0 || index >= count)
        {
            throw new InvalidOperationException($"无效的 BOTAGENT_IT_WORKER_INDEX={rawIndex}（要求 0..{count - 1}）");
        }

        WorkerIndex = index;
        WorkerCount = count;
    }

    private static void ClearScenarioPorts()
    {
        lock (PortLock)
        {
            ScenarioPorts.Clear();
        }
    }

    private static bool MatchesWorkerPartition(int port)
        => WorkerCount <= 1 || (port % WorkerCount == WorkerIndex);

    /// <summary>
    /// 拿一个真的空闲端口：优先用 preferred，被占或不在当前 worker 端口分片内时换一个。
    /// 多进程并行时按 port % WorkerCount == WorkerIndex 划分互不相交的端口池，消除跨进程 TOCTOU 撞端口。
    /// </summary>
    internal static int FreePort(int preferred)
    {
        lock (PortLock)
        {
            if (preferred is >= 13000 and < 29900
                && MatchesWorkerPartition(preferred)
                && !ScenarioPorts.Contains(preferred)
                && CanBind(preferred))
            {
                ScenarioPorts.Add(preferred);
                return preferred;
            }

            var start = preferred is >= 13000 and < 29900 ? preferred + 1 : 19000;
            for (var pass = 0; pass < 2; pass++)
            {
                var allowReuse = pass == 1;
                for (var offset = 0; offset < 16900; offset++)
                {
                    var candidate = 13000 + ((start - 13000 + offset) % 16900);
                    if (candidate == preferred || !MatchesWorkerPartition(candidate))
                    {
                        continue;
                    }

                    if (!allowReuse && ScenarioPorts.Contains(candidate))
                    {
                        continue;
                    }

                    if (CanBind(candidate))
                    {
                        ScenarioPorts.Add(candidate);
                        return candidate;
                    }
                }
            }

            if (WorkerCount > 1)
            {
                throw new InvalidOperationException(
                    $"worker {WorkerIndex}/{WorkerCount} 端口分片无可用空闲端口（preferred={preferred}）");
            }

            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
            probe.ExclusiveAddressUse = true;
            probe.Start();
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            ScenarioPorts.Add(port);
            return port;
        }
    }

    private static bool CanBind(int port)
    {
        try
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
            probe.ExclusiveAddressUse = true;
            probe.Start();
            probe.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task WaitForPortAsync(int port, CancellationToken ct, BotProcess? bot = null)
    {
        for (var i = 0; i < 200; i++)
        {
            try
            {
                using (var client = new System.Net.Sockets.TcpClient())
                {
                    await client.ConnectAsync("127.0.0.1", port, ct);
                    if (client.Client.LocalEndPoint is System.Net.IPEndPoint local && local.Port == port)
                    {
                        throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
                    }
                }
                await WaitForControlPlaneBusinessReadyIfApplicableAsync(port, ct, bot);
                return;
            }
            catch
            {
                if (bot is { HasExited: true })
                {
                    throw new InvalidOperationException(
                        $"机器人进程已退出（exit={bot.ExitCode}），端口 {port} 未监听。输出:\n" + bot.Diagnostics());
                }

                await Task.Delay(150, ct);
            }
        }

        throw new TimeoutException($"端口 {port} 未在预期时间内监听。输出:\n" + (bot?.Diagnostics() ?? "(无)"));
    }

    /// <summary>
    /// 控制面优先监听时，/healthz 先返回 ready:false + managementReady:true，待 17 个随宿包采纳完成后变为 ready:true。
    /// 若该端口是控制面 HTTP 端口，等待业务就绪再返回；非控制面端口（如 OneBot WS）立即放行。
    /// </summary>
    private static async Task WaitForControlPlaneBusinessReadyIfApplicableAsync(int port, CancellationToken ct, BotProcess? bot)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (bot is { HasExited: true }) return;
            try
            {
                using var resp = await http.GetAsync($"http://127.0.0.1:{port}/healthz", ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!body.Contains("\"managementReady\":true", StringComparison.Ordinal)
                    || !body.Contains("\"ready\":false", StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch
            {
                // 非 HTTP 端口（例如反向 WS 端口）或其他端点，直接返回。
                return;
            }
            await Task.Delay(150, ct);
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.Now + timeout;
        while (DateTime.Now < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(150);
        }

        return false;
    }

    private static async Task<string?> WaitForLogLineAsync(BotProcess bot, string contains, TimeSpan timeout)
    {
        var deadline = DateTime.Now + timeout;
        while (DateTime.Now < deadline)
        {
            var line = bot.OutputLines.FirstOrDefault(l => l.Contains(contains, StringComparison.Ordinal));
            if (line is not null)
            {
                return line;
            }

            await Task.Delay(150);
        }

        return null;
    }

    // 从 /healthz 的 JSON 里取 version 字段；解析失败返回 null（不抛，避免把断言变成异常）
    private static string? ReadHealthVersion(string body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("version", out var node) ? node.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<(int Status, string Body)> HttpGetAsync(string url, string? panelToken = null)
    {
        using var http = panelToken is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) }
            : CreatePanelHttpClient(new Uri(url).Port, 5, panelToken);
        try
        {
            var response = await http.GetAsync(url);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    // ---------- 断言 ----------

    /// <summary>解析并校验 BOTAGENT_IT_ONLY（未设或为空字符串时运行全量；显式空白/空项/非法 ID 拒绝）。</summary>
    private static HashSet<string>? ParseRequestedTags()
    {
        var only = Environment.GetEnvironmentVariable("BOTAGENT_IT_ONLY");
        if (only is null || only.Length == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(only))
        {
            throw new InvalidOperationException("BOTAGENT_IT_ONLY 不允许全空白字符串");
        }

        var parts = only.Split(',');
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in parts)
        {
            var token = raw.Trim();
            if (token.Length == 0)
            {
                throw new InvalidOperationException($"BOTAGENT_IT_ONLY 含空场景项: {only}");
            }

            if (!System.Text.RegularExpressions.Regex.IsMatch(token, "^s[0-9]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                throw new InvalidOperationException($"BOTAGENT_IT_ONLY 含非法场景 ID: {token}");
            }

            tags.Add(token);
        }

        return tags;
    }

    /// <summary>从动作的 params.message 里提取纯文本（OneBot 消息段数组）。</summary>
    private static string MessageText(JsonObject? action)
    {
        var node = action?["params"]?["message"];
        if (node is null)
        {
            return string.Empty;
        }

        if (node is JsonValue value)
        {
            return value.GetValue<string>() ?? string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var seg in node.AsArray())
        {
            if (seg?["type"]?.GetValue<string>() == "text")
            {
                sb.Append(seg["data"]?["text"]?.GetValue<string>());
            }
        }

        return sb.ToString();
    }

    /// <summary>取 QQ 引用段的 message_id（无引用返回 null）。</summary>
    private static long? QuotedMessageId(JsonObject? action)
    {
        if (action?["params"]?["message"] is not JsonArray segments)
        {
            return null;
        }

        foreach (var seg in segments)
        {
            if (seg?["type"]?.GetValue<string>() == "reply")
            {
                return seg["data"]?["id"]?.GetValue<long>();
            }
        }

        return null;
    }

    private static string SystemText(JsonObject request)
        => request["messages"]?.AsArray()
               .FirstOrDefault(m => m?["role"]?.GetValue<string>() == "system")?["content"]?.GetValue<string>()
           ?? string.Empty;

    /// <summary>[可用工具] 那一段（到下一个空行分段为止）；没有就返回空串。</summary>
    private static string ToolSection(string system)
    {
        var start = system.IndexOf("[可用工具]", StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        var end = system.IndexOf("\n\n[", start + 1, StringComparison.Ordinal);
        return end > start ? system[start..end] : system[start..];
    }

    private static List<string> UserTexts(JsonObject request)
        => request["messages"]?.AsArray()
               .Where(m => m?["role"]?.GetValue<string>() == "user")
               .Select(m => m?["content"] is JsonArray parts
                   ? string.Concat(parts.Where(p => p?["type"]?.GetValue<string>() == "text")
                                        .Select(p => p?["text"]?.GetValue<string>()))
                   : m?["content"]?.GetValue<string>() ?? string.Empty)
               .ToList()
           ?? new List<string>();

    private static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine("▶ " + title);
    }

    private static void Check(string description, bool ok, string? detail = null)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine($"  ✓ {description}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  ✗ {description}");
            if (detail is not null)
            {
                Console.WriteLine($"      → {Truncate(detail, 300)}");
            }
        }
    }

    private static void Fail(string description, string detail)
    {
        _failed++;
        Console.WriteLine($"  ✗ {description}: {Truncate(detail, 500)}");
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    /// <summary>被测试的机器人子进程。</summary>
    private sealed class BotProcess : IDisposable
    {
        private readonly Process _process;
        private readonly List<string> _lines = new();
        private readonly object _gate = new();

        public BotProcess(ProcessStartInfo psi)
        {
            _process = Process.Start(psi)!;
            _process.OutputDataReceived += (_, e) => Add(e.Data);
            _process.ErrorDataReceived += (_, e) => Add(e.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public IReadOnlyList<string> OutputLines
        {
            get
            {
                lock (_gate)
                {
                    return _lines.ToArray();
                }
            }
        }

        private void Add(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_gate)
            {
                _lines.Add(line);
            }
        }

        /// <summary>崩溃恢复测试要求强停活进程，提前退出或无法确认退出均须失败。</summary>
        public async Task StopAsync(bool requireRunning = false)
        {
            if (_process.HasExited)
            {
                if (requireRunning) throw new InvalidOperationException("Host exited before forced termination.");
                return;
            }

            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (!_process.HasExited) throw new InvalidOperationException("Host exit was not confirmed.");
        }

        public bool HasExited => _process.HasExited;

        public int ExitCode
        {
            get
            {
                try
                {
                    return _process.ExitCode;
                }
                catch
                {
                    return -1;
                }
            }
        }

        /// <summary>最近输出（失败诊断用）。</summary>
        public string Diagnostics() => string.Join(Environment.NewLine, OutputLines.TakeLast(30));

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5000);
                }
            }
            catch
            {
                // 忽略
            }

            _process.Dispose();
        }
    }
}
