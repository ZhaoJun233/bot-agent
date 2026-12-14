using System.Text;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// S26 联网搜索：模型填 <c>search</c> → 机器人真去查（优先走模型自带搜索 = Gemini 的 google_search 工具，
/// 不可用时回退到可插拔搜索源）→ 把结果作为**事实**交给下一轮 → 模型再开口；
/// 另外覆盖 <c>read</c>（读某个网页正文）、冷却、开关、SSRF 闸门、面板自测入口。
///
/// 为什么这层的断言要分两条路：搜索能不能用跟部署环境强相关
/// （机房 IP 上爬网页搜索会被拦、网关可能不转发 google_search 工具），
/// 所以“首选路能用”和“首选路挂了还能退”都得钉住。
/// </summary>
public static partial class Program
{
    private static async Task RunSearchScenarioAsync()
    {
        Section("S26 联网搜索：模型自带搜索（grounding）/ 搜索源兜底 / 读页面 / 冷却 / 面板自测");

        var openAiPort = FreePort(17833);
        var botWsPort = FreePort(13040);
        var panelPort = FreePort(18103);
        var searchPort = FreePort(18104);
        const long groupId = 66689;
        const long friendId = 30113;

        var dataDir = NewDataDir("s26");
        using var search = new MockSearchHost(searchPort);
        search.Start();

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = $"{groupId},{friendId}",
            ["BOTAGENT_SPLIT_REPLIES"] = "0",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_WEB_SEARCH"] = "1",
            // 假搜索后端与假网页都在 127.0.0.1 上：默认的 SSRF 防护会拦（生产行为不变）。
            // SSRF 闸门本身另开一个 allowPrivate=0 的进程验证（见本场景末尾）。
            ["BOTAGENT_ALLOW_PRIVATE_IMAGE_HOSTS"] = "1",
            // 兜底源：SearxNG 形状（模型搜索不可用时才走它）
            ["BOTAGENT_SEARCH_SOURCES"] = search.SearxSource,
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
            ["BOTAGENT_ZBA_READ_TOKEN"] = SyntheticZbaReadToken
        });

        await WaitForPortAsync(botWsPort, cts.Token, bot);
        // 管理面可先于业务就绪；后续断言需要实际搜索业务已经可用。
        await WaitForBusinessReadyAsync(panelPort, cts.Token, bot);

        var (settingsStatus, settingsBody) = await ZbaReadConfigAsync(panelPort);
        Check("★ 联网搜索配置生效（开关 + 搜索源 + 结果数）",
            settingsStatus == 200
            && ZbaReadSettingBool(settingsBody, "behavior", "enableWebSearch") == true
            && (ZbaReadSettingString(settingsBody, "behavior", "webSearchSources") ?? string.Empty).Contains("searx-mock"),
            settingsBody.Length > 240 ? settingsBody[^240..] : settingsBody);

        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botWsPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));

        using var http = CreatePanelHttpClient(panelPort, 90);

        // ---- 1) 模型要查资料 → 走模型自带搜索（Gemini grounding）----
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 88, "reply": "我去查一下。", "search": "砂狼白子的声优是谁"}""");
        openAi.EnqueueReply("""{"suitability": 90, "reply": "查到了，日语配音是小仓唯。"}""");
        await protocol.SendGroupMessageAsync(groupId, 30401, "小美", "@10001 白子的声优是谁来着", 9601, mentionBot: true, ct: cts.Token);

        var afterSearch = await WaitForRequestAsync(openAi,
            r => r.Contains("刚查到的资料") && r.Contains("小仓唯"), TimeSpan.FromSeconds(60));
        Check("★ 模型填 search → 机器人真去查（打了原生 generateContent 端点）",
            openAi.GroundingRequests >= 1, $"grounding 请求 {openAi.GroundingRequests} 次");
        Check("★ 搜索请求里带了 google_search 工具与检索词",
            openAi.LastGroundingBody.Contains("google_search") && openAi.LastGroundingBody.Contains("砂狼白子的声优是谁"),
            openAi.LastGroundingBody.Length > 200 ? openAi.LastGroundingBody[..200] : openAi.LastGroundingBody);
        Check("★ 查到的资料作为“事实”进了下一轮提示词（含答案与来源标题）",
            afterSearch is not null && afterSearch.Contains("刚查到的资料") && afterSearch.Contains("小仓唯"),
            afterSearch is null ? "(没等到带资料的请求)" : "已注入");
        Check("★ 来源标题也带上了（groundingChunks）",
            afterSearch is not null && afterSearch.Contains("萌娘百科", StringComparison.OrdinalIgnoreCase));
        Check("★ 走的是模型自带搜索，没有去爬配置里的搜索源",
            search.SearxHits == 0, $"searx 命中 {search.SearxHits} 次");

        // ---- 1b) 时间与“什么时候该搜”（管理员反馈：被问时间经常答错 —— 模型没钟、只能猜）----
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var weekday = "星期" + "日一二三四五六"[(int)DateTime.Now.DayOfWeek];
        Check("★ 提示词里注入了当前时间（日期 + 星期）—— 模型没钟，不问它就只能猜",
            afterSearch is not null && afterSearch.Contains("[现在的时间]") &&
            afterSearch.Contains(today) && afterSearch.Contains(weekday),
            afterSearch is null ? "(没等到请求)" : SectionOf(afterSearch, "[现在的时间]"));
        Check("★ 写明了“现在几点/今天几号”直接按注入时间答、不用搜",
            afterSearch is not null && afterSearch.Contains("不要靠自己印象猜") &&
            afterSearch.Contains("不用搜"),
            afterSearch is null ? "(没等到请求)" : SectionOf(afterSearch, "[联网搜索]"));
        Check("★ 搜索的“自主判断”写清了必须搜 / 不用搜两类（时效性一律搜）",
            afterSearch is not null && afterSearch.Contains("什么时候必须搜") &&
            afterSearch.Contains("什么时候不用搜") && afterSearch.Contains("带上时间信息"),
            afterSearch is null ? "(没等到请求)" : SectionOf(afterSearch, "[联网搜索]"));

        Check("★ 提示词声明了唯一时间基准（跨时区/跨日不拿用户说法当基准）",
            afterSearch is not null && afterSearch.Contains("唯一的时间基准") &&
            afterSearch.Contains("他报的时间也只是他说的"),
            afterSearch is null ? "(没等到请求)" : SectionOf(afterSearch, "[现在的时间]"));
        Check("★ 模型被告知知识截止未知、不能凭旧印象否认新事实",
            afterSearch is not null && afterSearch.Contains("知识截止时间") &&
            afterSearch.Contains("不确定是哪天") && afterSearch.Contains("还没更新") &&
            !afterSearch.Contains("截至 20", StringComparison.Ordinal),
            afterSearch is null ? "(没等到请求)" : SectionOf(afterSearch, "[现在的时间]"));
        Check("★ 联网时区分事件发生时间与检索时间（旧资料不说成新消息）",
            afterSearch is not null && afterSearch.Contains("事件发生时间") &&
            afterSearch.Contains("你检索的时间"),
            afterSearch is null ? "(没等到请求)" : SectionOf(afterSearch, "[联网搜索]"));

        var sends = await WaitForSendsAsync(protocol, 1, TimeSpan.FromSeconds(40));
        await WaitUntilAsync(() => sends.Any(a => MessageText(a).Contains("小仓唯")) ||
                                   GroupSendsSince(protocol, 0).Any(a => MessageText(a).Contains("小仓唯")),
            TimeSpan.FromSeconds(20));
        Check("★ 拿到资料后模型真的开口回答了（不是查完就哑了）",
            GroupSendsSince(protocol, 0).Any(a => MessageText(a).Contains("小仓唯")));

        // ---- 2) 模型搜索不可用 → 回退到搜索源模板（另一个会话，避开冷却）----
        openAi.GroundingFails = true;
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 88, "reply": "我去查查。", "search": "阿拜多斯 对策委员会"}""");
        openAi.EnqueueReply("""{"suitability": 90, "reply": "查到一些资料。"}""");
        await protocol.SendPrivateMessageAsync(friendId, "小美", "帮我查下阿拜多斯", 9602, ct: cts.Token);

        var fallback = await WaitForRequestAsync(openAi, r => r.Contains("searx-mock"), TimeSpan.FromSeconds(60));
        Check("★ 模型搜索不可用时回退到搜索源（SearxNG 形状）",
            fallback is not null && search.SearxHits >= 1,
            $"searx 命中 {search.SearxHits} 次");
        Check("★ 回退结果也进了提示词（标题 + 摘要）",
            fallback is not null && fallback.Contains("假 Searx 结果一") && fallback.Contains("小仓唯"),
            (fallback is null ? "(没等到回退后的请求)；" : string.Empty) +
            "机器人日志：" + string.Join(" | ", bot.OutputLines.Where(l => l.Contains("[Search]")).TakeLast(4)));
        openAi.GroundingFails = false;

        // ---- 3) 冷却：同一会话 30 秒内不再搜（但话照说）----
        openAi.ClearRequests();
        var groundingBefore = openAi.GroundingRequests;
        var privateMark = protocol.ActionsReceived.Count;
        openAi.EnqueueReply("""{"suitability": 88, "reply": "我再查一次。", "search": "阿拜多斯 白子"}""");
        await protocol.SendPrivateMessageAsync(friendId, "小美", "再查一次", 9603, ct: cts.Token);
        await Task.Delay(5000);
        Check("★ 冷却期内不再重复搜索（省模型调用与时间）",
            openAi.GroundingRequests == groundingBefore, $"grounding 请求 {groundingBefore} → {openAi.GroundingRequests}");
        Check("★ 被冷却拦下的这一轮照样把话说了（模型的话不能丢）",
            PrivateSendsSince(protocol, privateMark).Any(a => MessageText(a).Contains("我再查一次")),
            string.Join(" | ", PrivateSendsSince(protocol, privateMark).Select(MessageText)));

        // ---- 3b) 冷却时间可调（面板里改，不再是写死的 30 秒）----
        openAi.GroundingAnswer = "独特答案：白子的自行车是『测试专用事实XYZ』。";
        var (cdCode, _, _) = await ZbaSetAsync(panelPort, "behavior", ("webSearchCooldownSeconds", 0));
        Check("★ 面板能改搜索冷却（默认 30 秒 → 设成 0）", cdCode == 200, $"HTTP {cdCode}");

        var (cdReadCode, cdBody) = await ZbaReadConfigAsync(panelPort);
        Check("★ 冷却值真的存下来了（面板读到 0）",
            cdReadCode == 200 && ZbaReadSettingInt(cdBody, "behavior", "webSearchCooldownSeconds") == 0,
            ZbaReadSettingInt(cdBody, "behavior", "webSearchCooldownSeconds")?.ToString() ?? "(没这个字段)");

        await Task.Delay(300);
        openAi.ClearRequests();
        var groundingBefore3 = openAi.GroundingRequests;
        openAi.EnqueueReply("""{"suitability": 88, "reply": "行，我再查一遍。", "search": "白子的自行车是什么"}""");
        openAi.EnqueueReply("""{"suitability": 88, "reply": "查到了，就是那辆测试专用自行车。"}""");
        await protocol.SendPrivateMessageAsync(friendId, "小美", "再查一遍（冷却已设为 0）", 9606, ct: cts.Token);
        var afterCd = await WaitForRequestAsync(openAi,
            r => r.Contains("刚查到的资料") && r.Contains("测试专用事实XYZ"), TimeSpan.FromSeconds(60));
        Check("★ 冷却设成 0 后同一会话立刻能再搜（读的是设置，不是常量）",
            openAi.GroundingRequests > groundingBefore3 && afterCd is not null,
            $"grounding {groundingBefore3} → {openAi.GroundingRequests}");

        // ---- 3c) 带着“刚查到的资料”那一轮不受发言适合度门槛限制 ----
        // 线上症状（管理员反馈“有时查完不输出”）：模型回来汇报那一轮自评偏低（它只是回来报答案，
        // 不是在“插嘴”），被门槛静默掉 → 资料白白浪费，群里只看到“我去查一下”。
        // 用同一群的未点名消息验证门槛与资料隔离：私聊已经是 DirectToBot，
        // 不能再把私聊低分沉默当作群聊门槛的预期。
        var (thCode, _, _) = await ZbaSetAsync(panelPort, "behavior", ("suitabilityThreshold", 50));
        Check("★ 先把发言门槛调到 50（默认 10）", thCode == 200);

        await Task.Delay(300);
        openAi.GroundingAnswer = "独特答案：第二个测试事实『门槛测试事实QWE』。";
        openAi.ClearRequests();
        var mark4 = protocol.ActionsReceived.Count;
        openAi.EnqueueReply("""{"suitability": 90, "reply": "我查一下这个。", "search": "查一下门槛测试"}""");
        openAi.EnqueueReply("""{"suitability": 5, "reply": "查到了：门槛测试事实QWE。"}""");
        await protocol.SendGroupMessageAsync(groupId, friendId, "小美", "帮我查个东西", 9607, mentionBot: false, ct: cts.Token);
        await WaitUntilAsync(
            () => GroupSendsSince(protocol, mark4).Any(a => MessageText(a).Contains("门槛测试事实QWE")),
            TimeSpan.FromSeconds(60));
        Check("★ 带着资料的那一轮即便自评只有 5 分，也照样把答案说出来（以前会被静默掉）",
            GroupSendsSince(protocol, mark4).Any(a => MessageText(a).Contains("门槛测试事实QWE")),
            string.Join(" | ", GroupSendsSince(protocol, mark4).Select(MessageText)));

        // 反向：门槛并没被整体废掉 —— 没带资料的普通轮，低分依旧沉默
        var mark5 = protocol.ActionsReceived.Count;
        openAi.EnqueueReply("""{"suitability": 5, "reply": "这句我不该说。"}""");
        var ordinaryRequestIndex = openAi.Requests.Count;
        await protocol.SendGroupMessageAsync(groupId, friendId, "小美", "随便说点什么", 9608, mentionBot: false, ct: cts.Token);
        await WaitUntilAsync(() => openAi.Requests.Count > ordinaryRequestIndex, TimeSpan.FromSeconds(10));
        await Task.Delay(6000);
        Check("★ 普通未点名群聊确实调用模型（不是未执行的假沉默）", openAi.Requests.Count > ordinaryRequestIndex);
        Check("★ 同群下一普通轮低于门槛仍沉默（资料标记不泄漏）",
            !GroupSendsSince(protocol, mark5).Any(),
            string.Join(" | ", GroupSendsSince(protocol, mark5).Select(MessageText)));

        var privateDirectMark = protocol.ActionsReceived.Count;
        openAi.EnqueueReply("""{"suitability": 5, "reply": "私聊低分直答标记"}""");
        await protocol.SendPrivateMessageAsync(friendId, "小美", "一对一正常问话，不查资料", 9630, ct: cts.Token);
        await WaitUntilAsync(() => PrivateSendsSince(protocol, privateDirectMark).Any(a => MessageText(a).Contains("私聊低分直答标记")), TimeSpan.FromSeconds(10));
        Check("★ 同门槛下私聊正常直答（与群聊门槛隔离）",
            PrivateSendsSince(protocol, privateDirectMark).Any(a => MessageText(a).Contains("私聊低分直答标记")));

        // ---- 3d) 资料这一轮没说出来 → 留给下一轮（一次搜索不白费）----
        openAi.GroundingAnswer = "独特答案：第三个测试事实『留着下轮事实RTY』。";
        openAi.ClearRequests();
        var mark6 = protocol.ActionsReceived.Count;
        openAi.EnqueueReply("""{"suitability": 90, "reply": "我查查。", "search": "第三个测试"}""");
        openAi.EnqueueReply("""{"suitability": 90}""");
        await protocol.SendPrivateMessageAsync(friendId, "小美", "那个第三个测试是什么", 9609, ct: cts.Token);
        await WaitUntilAsync(() => bot.OutputLines.Any(l => l.Contains("查到的资料这次没说出去")),
            TimeSpan.FromSeconds(60));
        Check("★ 资料轮模型沉默时不丢资料（日志明说留着下一轮）",
            bot.OutputLines.Any(l => l.Contains("查到的资料这次没说出去")),
            string.Join(" | ", bot.OutputLines.Where(l => l.Contains("[Search]")).TakeLast(3)));
        Check("★ 资料轮真的没发第二条（沉默就是沉默，不把空回复当话发）",
            PrivateSendsSince(protocol, mark6).Count(a => MessageText(a).Contains("留着下轮事实RTY")) == 0);

        // 下一轮用户再说话：那份资料应该还在提示词里
        openAi.ClearRequests();
        openAi.EnqueueReply("""{"suitability": 90, "reply": "哦对，我查过了：留着下轮事实RTY。"}""");
        await protocol.SendPrivateMessageAsync(friendId, "小美", "查到了吗", 9610, ct: cts.Token);
        var carried = await WaitForRequestAsync(openAi,
            r => r.Contains("刚查到的资料") && r.Contains("留着下轮事实RTY"), TimeSpan.FromSeconds(60));
        Check("★ 下一轮提示词里还带着那份资料（搜一次不会白白浪费）", carried is not null,
            carried is null ? "(下一轮没有资料)" : "已带回");
        Check("★ 资料要求“用自己的语气接着说”（结合人设与语境，不许播报腔）",
            carried is not null && carried.Contains("就像你本来就知道这件事") &&
            carried.Contains("你的人物设定") && carried.Contains("接着刚才的话头说"),
            carried is null ? "(没有资料)" : "已要求自然输出");
        openAi.GroundingAnswer = "《碧蓝档案》里的砂狼白子，日语配音是小仓唯。";

        // ---- 4) read：读一个网页的正文（去脚本/标签，只要文字）----
        openAi.ClearRequests();
        openAi.EnqueueReply($$"""{"suitability": 88, "reply": "我看下。", "read": "{{search.PageUrl}}"}""");
        openAi.EnqueueReply("""{"suitability": 90, "reply": "页面里写了她是对策委员会的。"}""");
        await protocol.SendGroupMessageAsync(groupId, 30402, "小明", "@10001 看下这个页面", 9604, mentionBot: true, ct: cts.Token);

        var afterRead = await WaitForRequestAsync(openAi, r => r.Contains("的正文") && r.Contains("阿拜多斯"), TimeSpan.FromSeconds(60));
        Check("★ 模型填 read → 机器人真去抓那个页面", search.PageHits >= 1, $"page 命中 {search.PageHits} 次");
        Check("★ 页面正文抽成了纯文本进提示词（标签与脚本已去掉）",
            afterRead is not null && afterRead.Contains("砂狼白子") && !afterRead.Contains("<script>"),
            afterRead is null ? "(没等到带正文的请求)" : "已注入");

        // ---- 5) 面板自测入口 + SSRF 闸门 ----
        await CheckResearchHttpCompatibilityAsync(http, panelPort, openAi, search, cts.Token);
        var (testStatus, testBody) = await ZbaDiagPostAsync(panelPort, "/search",
            new JsonObject { ["query"] = "测试面板搜索" }.ToJsonString());
        var testNode = JsonNode.Parse(testBody) as JsonObject;
        var testText = (testNode?["note"]?.GetValue<string>() ?? string.Empty) + "\n"
            + (testNode?["answer"]?.GetValue<string>() ?? string.Empty);
        Check("★ 面板「搜一下」能跑通并回真实结果",
            testStatus == 200 && testNode?["ok"]?.GetValue<bool>() == true && testText.Contains("小仓唯"),
            testBody.Length > 240 ? testBody[^240..] : testBody);

        var (readStatus, readBody) = await ZbaDiagPostAsync(panelPort, "/search",
            new JsonObject { ["url"] = search.PageUrl }.ToJsonString());
        var readNode = JsonNode.Parse(readBody) as JsonObject;
        var readText = readNode?["text"]?.GetValue<string>() ?? string.Empty;
        Check("★ 面板「读页面」也能读（返回抽好的正文）",
            readStatus == 200 && readNode?["ok"]?.GetValue<bool>() == true && readText.Contains("阿拜多斯"));

        var (refusedStatus, refusedBody) = await ZbaDiagPostAsync(panelPort, "/search",
            new JsonObject { ["url"] = "http://127.0.0.1:9/none" }.ToJsonString());
        Check("★ 读不到的页面如实报错（不返回空正文）",
            refusedStatus == 200 && refusedBody.Contains("\"ok\":false") && refusedBody.Contains("error"),
            refusedBody.Length > 200 ? refusedBody[^200..] : refusedBody);

        // ---- 6) 关掉开关 → 模型再要搜索也不动 ----
        var (webOffCode, _, _) = await ZbaSetAsync(panelPort, "behavior", ("enableWebSearch", false));
        Check("★ 面板可以关掉联网搜索", webOffCode == 200);

        await Task.Delay(300);
        openAi.ClearRequests();
        var groundingBefore2 = openAi.GroundingRequests;
        var searxBefore = search.SearxHits;
        var mark2 = protocol.ActionsReceived.Count;
        openAi.EnqueueReply("""{"suitability": 88, "reply": "那我就凭记忆说了。", "search": "这个不该被搜"}""");
        await protocol.SendGroupMessageAsync(groupId, 30403, "小美", "@10001 查一下", 9605, mentionBot: true, ct: cts.Token);
        await Task.Delay(6000);
        Check("★ 关掉后不再联网（grounding 与搜索源都没被碰）",
            openAi.GroundingRequests == groundingBefore2 && search.SearxHits == searxBefore,
            $"grounding {groundingBefore2} → {openAi.GroundingRequests}，searx {searxBefore} → {search.SearxHits}");
        Check("★ 关掉后模型的话照发（只是不联网）",
            GroupSendsSince(protocol, mark2).Any(a => MessageText(a).Contains("凭记忆")),
            string.Join(" | ", GroupSendsSince(protocol, mark2).Select(MessageText)));

        // ---- 6b) 关掉搜索不影响“现在的时间”：时间注入是无条件的（它跟联不联网是两回事）----
        var offIdx = -1;
        for (var i = openAi.Requests.Count - 1; i >= 0; i--)
        {
            if (UserTexts(openAi.Requests[i]).Any(u => u.Contains("查一下")))
            {
                offIdx = i;
                break;
            }
        }

        var afterOff = offIdx >= 0 ? openAi.DescribeRequest(offIdx) : null;
        Check("★ 关掉联网后仍然有 [现在的时间]（时间不是靠搜来的）",
            afterOff is not null && afterOff.Contains("[现在的时间]") && !afterOff.Contains("[联网搜索]"),
            afterOff is null ? "(没等到请求)" : SectionOf(afterOff, "[现在的时间]"));
        Check("★ 关掉联网后时效边界仍在（知识截止未知 / 不否认新事实）",
            afterOff is not null && afterOff.Contains("知识截止时间") && afterOff.Contains("还没更新"),
            afterOff is null ? "(没等到请求)" : SectionOf(afterOff, "[现在的时间]"));

        // ---- 6c) ZBA 安全日志摘要：能拿到 [Agent]/[Zba] 来源组件标签，且不泄露正文 ----
        var (logStatus, logBody) = await ZbaListLogsAsync(panelPort, 200);
        var logItems = ((JsonNode.Parse(logBody) as JsonObject)?["items"] as JsonArray)?.OfType<JsonObject>().ToList()
            ?? new List<JsonObject>();
        var logSources = logItems.Select(item => item["source"]?.GetValue<string>() ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        var logMessages = logItems.Select(item => item["message"]?.GetValue<string>() ?? string.Empty).ToList();
        Check("★ GET /zba/v1/logs 返回历史安全摘要日志",
            logStatus == 200 && logItems.Count > 0 && logSources.Contains("agent")
            && !logBody.Contains("砂狼白子", StringComparison.Ordinal)
            && logMessages.All(m => !m.Contains("砂狼白子", StringComparison.Ordinal) && !m.Contains("小仓唯", StringComparison.Ordinal)),
            logBody.Length > 240 ? logBody[^240..] : logBody);
        Check("★ 历史安全日志带组件标签（agent/zba）",
            logSources.Contains("agent") && logSources.Contains("zba"),
            logBody.Length > 200 ? logBody[..200] : logBody);

        // ---- 7) SSRF 闸门（另起一个 allowPrivate=0 的进程：默认部署就是这状态）----
        var ssrfPort = FreePort(18105);
        var ssrfWsPort = FreePort(13041);
        var ssrfDir = NewDataDir("s26-ssrf");
        using var ssrfBot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = ssrfDir,
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{ssrfWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10002",
            ["BOTAGENT_WHITELIST"] = "*",
            ["BOTAGENT_HEALTH_PORT"] = ssrfPort.ToString(),
            ["BOTAGENT_WEB_SEARCH"] = "1",
            ["BOTAGENT_SEARCH_SOURCES"] = search.SearxSource,
            ["BOTAGENT_ALLOW_PRIVATE_IMAGE_HOSTS"] = "0",
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken
        });

        await WaitForBusinessReadyAsync(ssrfPort, cts.Token, ssrfBot);
        var (_, ssrfText) = await ZbaDiagPostAsync(ssrfPort, "/search",
            new JsonObject { ["url"] = "http://napcat:3001/" }.ToJsonString());
        var ssrfError = (JsonNode.Parse(ssrfText) as JsonObject)?["error"]?.GetValue<string>() ?? string.Empty;
        Check("★ SSRF 闸门：默认部署读不了内网地址（单标签主机名直接拒）",
            ssrfError.Contains("单标签主机名"), ssrfText.Length > 200 ? ssrfText[^200..] : ssrfText);

        var (_, localText) = await ZbaDiagPostAsync(ssrfPort, "/search",
            new JsonObject { ["url"] = search.PageUrl }.ToJsonString());
        var localError = (JsonNode.Parse(localText) as JsonObject)?["error"]?.GetValue<string>() ?? string.Empty;
        Check("★ SSRF 闸门：回环地址也读不了（防止让服务器替群友访问本机）",
            localError.Contains("回环") || localError.Contains("私有"), localText.Length > 200 ? localText[^200..] : localText);
    }
}
