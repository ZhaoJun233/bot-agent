using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunOfficialDeliveryScenarioAsync()
    {
        Section("S69 fixed official reply credentials, segmented receipts and durable replay refusal");
        foreach (var formerMode in new[] { false, true }) await RunOfficialDeliveryCompatibilityAsync(formerMode);
    }

    private static async Task RunOfficialDeliveryCompatibilityAsync(bool formerMode)
    {
        var label = "S69 retired-mode-" + (formerMode ? "enabled" : "disabled");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var model = new MockOpenAi(FreePort(17872)) { ResponseDelayMs = 1800 };
        model.EnqueueReply("""{"suitability":100,"reply":"S69 first alpha segment。S69 first beta segment。"}""");
        model.EnqueueReply("""{"suitability":100,"reply":"S69 second alpha segment。S69 second beta segment。"}""");
        model.EnqueueReply("""{"suitability":100,"reply":"S69 fresh alpha segment。S69 fresh beta segment。"}""");
        model.Start();
        using var official = new MockOfficialGateway(FreePort(18172), FreePort(13072)); official.Start();
        var directory = NewDataDir("s69-delivery"); var panelPort = FreePort(18173); var botPort = FreePort(13073);
        // Importing historical settings suppresses first-install behavior seeding; keep endpoints local in that snapshot.
        var legacySettings = new JsonObject
        {
            ["ReplyPacingEnabled"] = formerMode, ["OfficialEnabled"] = true, ["OfficialSandbox"] = true,
            ["OfficialAppId"] = "100000004", ["OfficialApiBase"] = official.HttpBase, ["OfficialTokenUrl"] = official.TokenUrl,
            ["MessageWhitelist"] = "66694", ["SplitReplies"] = true, ["SegmentDelayMs"] = 0,
            ["GroupContinuationWaitSeconds"] = 0, ["PrivateContinuationWaitSeconds"] = 0,
            ["EnableStickers"] = false, ["EnableVoice"] = false
        };
        Directory.CreateDirectory(Path.Combine(directory, "data"));
        await File.WriteAllTextAsync(Path.Combine(directory, "data", "settings.json"), legacySettings.ToJsonString(), cts.Token);
        var environment = new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = directory, ["BOTAGENT_API_KEY"] = "sk-mock", ["BOTAGENT_BASE_URL"] = model.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model", ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://127.0.0.1:{botPort}", ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(), ["BOTAGENT_HEALTH_BIND"] = "127.0.0.1",
            ["BOTAGENT_WEB_SEARCH"] = "0", ["BOTAGENT_OFFICIAL_APP_SECRET"] = "test-secret-not-real",
        };
        using var bot = StartBot(environment);
        await WaitForPortAsync(panelPort, cts.Token, bot);
        Check(label + " connected", await official.WaitForIdentifyAsync(1, TimeSpan.FromSeconds(15)));
        using var protocol = new MockProtocol { SelfId = 10001 };
        await protocol.ConnectReverseAsync($"ws://127.0.0.1:{botPort}", cts.Token);
        await protocol.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
        Task Push(string id, string content)
        {
            var data = OfficialIdentityFixture(id, "S69_GROUP", content);
            data["author"] = new JsonObject { ["member_openid"] = "S69_MEMBER" };
            data["message_scene"] = new JsonObject { ["ext"] = new JsonArray("msg_idx=REFIDX_" + id) };
            return official.PushEventAsync("GROUP_AT_MESSAGE_CREATE", data);
        }
        await Push("s69-first", "s69-first");
        Check(label + " first generation entered model", await WaitUntilAsync(() => model.Requests.Count >= 1, TimeSpan.FromSeconds(15)));
        Check(label + " newer trigger arrives before the first send", official.Messages.Count == 0);
        await Push("s69-second", "s69-second");
        const int expectedCount = 2;
        Check(label + " selected generations deliver all segments", await WaitUntilAsync(() => official.Messages.Count >= expectedCount,
            TimeSpan.FromSeconds(25)));
        var bodies = official.Messages.Select(message => message["body"]!).ToArray();
        var first = bodies.Where(body => body["content"]?.GetValue<string>().Contains("S69 first") == true).ToArray();
        var second = bodies.Where(body => body["content"]?.GetValue<string>().Contains("S69 second") == true).ToArray();
        Check(label + " no unexpected send or reused generation", bodies.Length == expectedCount && model.Requests.Count == 2);
        Check(label + " superseded first generation never reaches transport", first.Length == 0);
        Check(label + " second generation uses selected trigger for every segment", second.Length == 2
            && second.All(body => body["msg_id"]?.GetValue<string>() == "s69-second")
            && second.Select(body => body["msg_seq"]!.GetValue<int>()).SequenceEqual(new[] { 1, 2 }));
        // The gateway sees the request before the last receipt replaces the Windows snapshot.
        Check(label + " host finishes selected deliveries", await WaitUntilAsync(() =>
            bot.OutputLines.Any(line => line.Contains("[delivery] outcome=replied confirmed_text=2 ", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5)));
        var ledgerPath = Directory.EnumerateFiles(Path.Combine(directory, "data", "official-delivery"), "*.json").Single();
        var operations = JsonNode.Parse(LiveFileReader.ReadText(ledgerPath))!["Operations"]!.AsObject();
        Check(label + " each HTTP send has a terminal durable receipt",
            operations.Count == expectedCount && operations.All(item => item.Value!["State"]!.GetValue<int>() == 2
                && item.Value["MessageAttempts"]!.GetValue<int>() == 1 && item.Value["Status"]!.GetValue<int>() == 0
                && item.Value["MessageAlias"]!.GetValue<long>() >= 8_000_000_000_000_000L));
        await bot.StopAsync();

        model.ResponseDelayMs = 0;
        var requestsBefore = model.Requests.Count; var messagesBefore = official.Messages.Count;
        var identifiesBefore = official.IdentifyCount;
        using var restarted = StartBot(environment);
        await WaitForPortAsync(panelPort, cts.Token, restarted);
        Check(label + " restarted host connected", await official.WaitForIdentifyAsync(identifiesBefore + 1, TimeSpan.FromSeconds(15)));
        using var protocolAfter = new MockProtocol { SelfId = 10001 };
        await protocolAfter.ConnectReverseAsync($"ws://127.0.0.1:{botPort}", cts.Token);
        await protocolAfter.WaitForActionAsync("get_login_info", TimeSpan.FromSeconds(10));
        await Push("s69-second", "s69-second-replayed");
        await Push("s69-fresh", "s69-fresh");
        Check(label + " fresh trigger completes after replay barrier", await WaitUntilAsync(() => official.Messages.Count >= messagesBefore + 2,
            TimeSpan.FromSeconds(20)));
        var after = official.Messages.Skip(messagesBefore).Select(message => message["body"]!).ToArray();
        Check(label + " restart replay does not reach model or transport", model.Requests.Count == requestsBefore + 1
            && after.Length == 2 && after.All(body => body["msg_id"]?.GetValue<string>() == "s69-fresh"));
        Check(label + " new trigger begins its own sequence", after.Select(body => body["msg_seq"]!.GetValue<int>()).SequenceEqual(new[] { 1, 2 }));
        Check(label + " restarted host finishes delivery before teardown", await WaitUntilAsync(() =>
            restarted.OutputLines.Any(line => line.Contains("[delivery] outcome=replied", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5)));
    }
}
