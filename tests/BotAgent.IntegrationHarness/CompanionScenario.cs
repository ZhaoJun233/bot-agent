using System.Text;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// S30 情绪陪伴 + 主动发言：先读懂群里的气氛，再决定“闭嘴还是说句合适的”；
/// 以及没人叫它时，它能不能自己开一句（主动）。
///
/// 管理员要求：『更需要人性化陪伴，根据语境精准分析群内成员的情绪选择沉默或者合适的发言』
///           『让其能够主动或者被动自然发言』
///
/// 代码侧的介入（不只是写提示词）：
///   • 吵架 → 门槛抬到 60（不插嘴）；低落/求助 → 门槛降 10（更愿意陪一句）；
///   • 气氛“沉”时不给表情包候选、不发语音；
///   • 读到的气氛记下来，下一轮当底色（有 TTL）；
///   • 群里安静 + 有由头（情绪低落 或 刚聊得热）→ 允许主动开口，同会话还有冷却。
///
/// 巡检只观察尚未处理的机会，不能把已经沉默的消息重新激活。
/// </summary>
public static partial class Program
{
    private static async Task RunCompanionScenarioAsync()
    {
        Section("S30 情绪陪伴：读气氛决定沉默/发言 + 主动开口");

        var openAiPort = FreePort(17837);
        var botWsPort = FreePort(13046);
        var panelPort = FreePort(18111);
        const long groupId = 66721;

        var dataDir = NewDataDir("s30");
        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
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
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_PROACTIVE"] = "0",
            // 背景模型调用（画像总结 / 表情包巡检）也会去抢 mock 的脚本文案（FIFO），本场景不需要它们
            ["BOTAGENT_PROFILE_SUMMARY"] = "0",
            ["BOTAGENT_STICKERS"] = "0",
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        // 面板是独立启动阶段：只等协议端口会抢跑（Linux 容器里实测 Connection refused）。
        await WaitForPortAsync(panelPort, cts.Token, bot);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        async Task PatchSettingsAsync(params (string Field, JsonNode? Value)[] entries)
        {
            var (status, _, _) = await ZbaSetAsync(panelPort, "behavior", entries);
            Check("合成场景配置保存成功", status == 200, $"status={status}");
            await Task.Delay(300);
        }

        // ---- 1) 有人在倾诉：自评只有 5（低于阈值 10），情绪政策应让它开口 ----
        openAi.ClearRequests();
        openAi.ResponseDelayMs = 3600;
        openAi.EnqueueReply("""{"suitability": 5, "vibe": "低落", "vibeNote": "在说今天被领导骂了，情绪很低", "reply": "咋了，谁惹你了？"}""");
        var mark1 = protocol.ActionsReceived.Count;
        await protocol.SendGroupMessageAsync(groupId, 30031, "小美", "@10001 今天好烦啊", 9931, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Count > 0, TimeSpan.FromSeconds(30));
        openAi.ResponseDelayMs = 0;
        await WaitUntilAsync(() => protocol.ActionsReceived.Skip(mark1).Any(a =>
            a["action"]?.GetValue<string>() == "send_group_msg" && MessageText(a).Contains("谁惹你了")), TimeSpan.FromSeconds(30));

        var caringSends = protocol.ActionsReceived.Skip(mark1)
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText).ToList();
        Check("★ 有人在低落时，即便自评 5 也会轻轻接一句（门槛为情绪让步）",
            caringSends.Any(t => t.Contains("谁惹你了")),
            string.Join(" | ", caringSends) + "　｜首轮请求：" + (openAi.Requests.Count > 0 ? Snippet(openAi.DescribeRequest(0), "suitability") : "(没有请求)"));
        Check("★ 日志里能看到它读到气氛与采用的策略",
            bot.OutputLines.Any(l => l.Contains("[Vibe]") && l.Contains("低落")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("[Vibe]")).TakeLast(2)));

        // ---- 2) 读到的气氛进下一轮提示词（且低落时不给表情包候选）----
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 80, "vibe": "低落", "vibeNote": "还是有点丧", "reply": "想吃点啥不？我请。"}""");
        var mark2 = protocol.ActionsReceived.Count;
        await protocol.SendGroupMessageAsync(groupId, 30031, "小美", "@10001 算了，没事", 9932, mentionBot: true, ct: cts.Token);
        var withHint = await WaitForRequestAsync(openAi, r => r.Contains("你上一条消息时的感觉"), TimeSpan.FromSeconds(30));
        Check("★ 气氛作为“底色”带进下一轮（像人一样记得刚才什么心情）",
            withHint is not null && withHint.Contains("低落"),
            withHint is null ? "(没有气氛底色)" : Snippet(withHint, "你上一条消息时的感觉"));
        Check("★ 低落时不再给表情包候选（不给它发表情包的机会）",
            withHint is not null && !withHint.Contains("表情包候选"),
            withHint is null ? "(无)" : "已抑制");
        Check("第二轮发送完成后才推进到沉默场景", await WaitUntilAsync(() => protocol.ActionsReceived.Skip(mark2).Any(a =>
            a["action"]?.GetValue<string>() == "send_group_msg" && MessageText(a).Contains("想吃点啥")), TimeSpan.FromSeconds(30)));

        // ---- 3) 群里在对线：自评 30（高于基线 10）也该闭嘴 ----
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 30, "vibe": "吵架", "vibeNote": "两个人在对喷，气氛紧张", "reply": "大家都消消气？"}""");
        var mark3 = protocol.ActionsReceived.Count;
        await protocol.SendGroupMessageAsync(groupId, 30032, "老王", "@10001 你说说谁有道理", 9933, mentionBot: true, ct: cts.Token);
        await WaitUntilAsync(() => bot.OutputLines.Any(l => l.Contains("适合度不足") && l.Contains("气氛 吵架")), TimeSpan.FromSeconds(30));
        var conflictSends = protocol.ActionsReceived.Skip(mark3)
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText).ToList();
        Check("★ 群里在对线时不插嘴（门槛被抬到 60，30 分不够）",
            conflictSends.All(t => !t.Contains("消消气")), string.Join(" | ", conflictSends));
        Check("★ 沉默理由写清楚了（气氛 + 评分 + 阈值）",
            bot.OutputLines.Any(l => l.Contains("适合度不足") && l.Contains("气氛 吵架")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("适合度不足")).TakeLast(2)));

        // ---- 4) A previously considered opportunity cannot be replayed by proactive maintenance. ----
        await PatchSettingsAsync(("enableProactive", true), ("proactiveQuietSeconds", 1), ("groupInterjectionCooldownSeconds", 60));

        // 先制造“由头”：一条情绪低落的消息（它的回复是沉默，不影响后面的主动轮）
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 5, "vibe": "低落", "vibeNote": "还有点难受", "reply": ""}""");
        await protocol.SendGroupMessageAsync(groupId, 30033, "小美", "还是有点难受", 9934, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Count > 0, TimeSpan.FromSeconds(20));

        var requestsAfterSilent = openAi.Requests.Count;
        Check("新普通消息完成一次评估", requestsAfterSilent == 1, $"requests={requestsAfterSilent}");
        // Cross the real 60-second maintenance interval without introducing new input.
        var mark4 = protocol.ActionsReceived.Count;
        await Task.Delay(65000);
        var proactiveSends = protocol.ActionsReceived.Skip(mark4)
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText).ToList();
        Check("后台巡检不会重复评估已经沉默的机会", openAi.Requests.Count == requestsAfterSilent,
            $"requestDelta={openAi.Requests.Count - requestsAfterSilent}");
        Check("后台巡检不会重新发送已经沉默的机会", proactiveSends.Count == 0, $"sends={proactiveSends.Count}");
        Check("普通机会不会被转换成主动请求", openAi.Requests.Select((_, i) => openAi.DescribeRequest(i))
            .All(r => !r.Contains("[这次是你自己想说话]")), $"requests={openAi.Requests.Count}");

        // ---- 5) New input may still choose silence. ----
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 20, "vibe": "中性", "vibeNote": "没什么可说的", "reply": ""}""");
        var mark5 = protocol.ActionsReceived.Count;
        await protocol.SendGroupMessageAsync(groupId, 30033, "群友A", "合成的新话题", 9935, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Count == 1, TimeSpan.FromSeconds(20));
        await Task.Delay(2000);
        var quietSends = protocol.ActionsReceived.Skip(mark5)
            .Where(a => a["action"]?.GetValue<string>() == "send_group_msg")
            .Select(MessageText).ToList();
        Check("新机会选择沉默时仍然不发送",
            quietSends.Count == 0, string.Join(" | ", quietSends));

        // ---- 6) The panel retains proactive enablement and quiet detection, with unified cooldown. ----
        await PatchSettingsAsync(("enableProactive", false));
        var (readStatus, settings) = await ZbaReadConfigAsync(panelPort);
        Check("★ 面板能关掉主动开口，且能读到安静/冷却两个参数",
            readStatus == 200
            && ZbaReadSettingBool(settings, "behavior", "enableProactive") == false
            && ZbaReadSettingInt(settings, "behavior", "proactiveQuietSeconds") == 1
            && ZbaReadSettingInt(settings, "behavior", "groupInterjectionCooldownSeconds") == 60
            && !settings.Contains("\"proactiveCooldownSeconds\""),
            Snippet(settings, "enableProactive"));

        bot.Dispose();
    }
}
