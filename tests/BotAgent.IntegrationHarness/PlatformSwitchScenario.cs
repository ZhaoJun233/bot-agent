using System.Collections;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private static async Task RunPlatformSwitchScenarioAsync()
    {
        Section("S52 Unified platform switches: migration, precedence, mute, disable, persistence");

        var openAiPort = FreePort(17952);
        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();
        var botWsPort = FreePort(13252);
        var panelPort = FreePort(18252);
        var panel = $"http://127.0.0.1:{panelPort}";
        const string panelToken = "it-s52-synthetic-token";
        var dataDir = NewDataDir("s52");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        JsonObject LegacyPolicy(string platform, bool enabled, bool chat) => new()
        {
            ["PlatformId"] = platform,
            ["AccountScope"] = platform == "feishu" ? "default" : "legacy",
            ["Enabled"] = enabled,
            ["ChatEnabled"] = chat,
        };

        // This fixture belongs to this new temp directory only; it contains no conversations or credentials.
        Directory.CreateDirectory(Path.Combine(dataDir, "data"));
        var oldSettings = new JsonObject
        {
            ["PlatformSwitchSchemaVersion"] = 0,
            ["LocalChannelIds"] = "101",
            ["OfficialEnabled"] = false,
            ["OfficialChatEnabled"] = true,
            ["PrivateChatEnabled"] = true,
            ["FeishuEnabled"] = false,
            ["GroupInterjectionProbability"] = 100,
            ["GroupContinuationWaitSeconds"] = 0,
            ["EnableStickers"] = false,
            ["EnablePoke"] = false,
            ["EnableVoice"] = false,
            ["EnableMusic"] = false,
            ["GroupInterjectionCooldownSeconds"] = 0,
            ["SplitReplies"] = false,
            ["PlatformPolicies"] = new JsonArray(
                LegacyPolicy("qq.private", true, false), LegacyPolicy("qq.official", true, true), LegacyPolicy("feishu", true, true)),
        };
        File.WriteAllText(Path.Combine(dataDir, "data", "settings.json"), oldSettings.ToJsonString());

        var env = new Dictionary<string, string>
        {
            ["QQCHAT_DATA_DIR"] = dataDir,
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["QQCHAT_API_KEY"] = "sk-mock",
            ["QQCHAT_BASE_URL"] = openAi.BaseUrl,
            ["QQCHAT_MODEL"] = "mock-model",
            ["QQCHAT_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["QQCHAT_ONEBOT_URL"] = $"http://127.0.0.1:{botWsPort}",
            ["QQCHAT_UIN"] = "10001",
            ["QQCHAT_HEALTH_PORT"] = panelPort.ToString(),
            ["QQCHAT_HEALTH_BIND"] = "127.0.0.1",
            ["QQCHAT_PANEL_TOKEN"] = panelToken,
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
            ["QQCHAT_LOG_FILE"] = "0",
        };
        // StartBot clears QQCHAT_* but not their newer aliases (including *_FILE secrets).
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            if (key is not null && key.StartsWith("BOTAGENT_", StringComparison.OrdinalIgnoreCase)
                && !env.ContainsKey(key))
                env[key] = string.Empty;
        }

        static bool? Flag(JsonNode? node, string field)
            => node?[field] is JsonValue value && value.TryGetValue<bool>(out var result) ? result : null;

        static bool Switches(JsonArray? rows, string platform, bool enabled, bool chat)
        {
            var expectedScope = platform == "feishu" ? "default" : "legacy";
            var row = rows?.OfType<JsonObject>().FirstOrDefault(item =>
                    item["target"]?["platformId"]?.GetValue<string>() == platform
                    && item["target"]?["accountScope"]?.GetValue<string>() == expectedScope)
                ?? rows?.OfType<JsonObject>().FirstOrDefault(item =>
                    item["target"]?["key"]?["platformId"]?.GetValue<string>() == platform
                    && item["target"]?["key"]?["accountScope"]?.GetValue<string>() == expectedScope);
            var expectedEnabled = enabled ? 1 : 2;
            var expectedChat = chat ? 1 : 2;
            return row?["enabled"]?["value"]?.GetValue<int>() == expectedEnabled
                && row?["chatEnabled"]?["value"]?.GetValue<int>() == expectedChat;
        }

        static JsonObject ZbaPolicyEdit(string platform, bool enabled, bool chat) => new()
        {
            ["target"] = new JsonObject
            {
                ["kind"] = "accountDefault",
                ["platformId"] = platform,
                ["accountScope"] = platform == "feishu" ? "default" : "legacy",
            },
            ["configuration"] = new JsonObject
            {
                ["enabled"] = enabled ? 1 : 2,
                ["chatEnabled"] = chat ? 1 : 2,
                ["groupWhitelist"] = platform == "local"
                    ? new JsonObject { ["kind"] = 1, ["value"] = "101" }
                    : new JsonObject { ["kind"] = 0 },
                ["privateWhitelist"] = new JsonObject { ["kind"] = 0 },
                ["allowedActions"] = new JsonObject { ["kind"] = 0, ["actions"] = new JsonArray() },
                ["features"] = new JsonArray(),
            },
        };

        static JsonObject RegisteredPoliciesPatch(bool qqEnabled, bool qqChat, bool officialEnabled, bool officialChat,
            bool feishuEnabled, bool feishuChat, bool localEnabled, bool localChat) => new()
        {
            ["registered"] = new JsonObject
            {
                ["plugins"] = new JsonArray(),
                ["providers"] = new JsonArray(),
                ["policies"] = new JsonArray(
                    ZbaPolicyEdit("qq.private", qqEnabled, qqChat),
                    ZbaPolicyEdit("qq.official", officialEnabled, officialChat),
                    ZbaPolicyEdit("feishu", feishuEnabled, feishuChat),
                    ZbaPolicyEdit("local", localEnabled, localChat)),
                ["conversationProfiles"] = new JsonArray(),
            },
        };

        async Task<(bool? LocalEnabled, bool? LocalChat, bool? FeishuEnabled, bool? FeishuChat, JsonObject ReadView)> SaveAsync(string phase, JsonObject changes)
        {
            var (code, body, _) = await ZbaSaveConfigAsync(panelPort, changes);
            Check($"{phase}: settings save accepted", code == 200, $"HTTP {code} {Clip(body, 200)}");
            var (_, readBody) = await ZbaReadConfigAsync(panelPort);
            var root = JsonNode.Parse(readBody) as JsonObject ?? new JsonObject();
            var rows = root["view"]?["platform"]?["platformPolicies"]?["value"] as JsonArray;
            bool? Pol(string pid, string prop) => rows?.OfType<JsonObject>().FirstOrDefault(r =>
                r["target"]?["platformId"]?.GetValue<string>() == pid)?[prop]?["value"]?.GetValue<int>() switch
                { 1 => true, 2 => false, _ => null };
            return (Pol("local", "enabled"), Pol("local", "chatEnabled"), Pol("feishu", "enabled"), Pol("feishu", "chatEnabled"), root);
        }

        async Task<JsonObject> ReadConfigAsync(string phase)
        {
            var (code, body) = await ZbaReadConfigAsync(panelPort);
            Check($"{phase}: settings read accepted", code == 200, $"HTTP {code}");
            return code == 200 ? (JsonNode.Parse(body) as JsonObject ?? new JsonObject()) : new JsonObject();
        }

        async Task<JsonArray?> ReadPlatformsAsync(string phase)
        {
            var (code, body) = await ZbaListCapabilitiesAsync(panelPort, kind: 0);
            var rows = code == 200 ? (JsonNode.Parse(body) as JsonObject)?["items"] as JsonArray : null;
            Check($"{phase}: capability catalog lists all four platform drivers", code == 200 && rows?.Count >= 4
                && new[] { "qq.private", "qq.official", "feishu", "local" }.All(id =>
                    rows!.OfType<JsonObject>().Any(row => row["key"]?["key"]?["platformId"]?.GetValue<string>() == id)),
                $"HTTP {code}; rows={rows?.Count ?? 0}");
            return rows;
        }

        void AssertPlatform(JsonArray? rows, string phase, string platform, bool enabled, bool restart)
        {
            var row = rows?.OfType<JsonObject>().FirstOrDefault(r => r["key"]?["key"]?["platformId"]?.GetValue<string>() == platform);
            Check($"{phase}: {platform} desiredEnabled and runtimeState",
                Flag(row, "desiredEnabled") == enabled
                && row?["runtimeState"] is JsonValue
                && (!restart || Flag(row, "credentialConfigured") == false),
                $"desiredEnabled={Flag(row, "desiredEnabled")}; runtimeState={row?["runtimeState"]?.ToJsonString() ?? "(null)"}; cred={Flag(row, "credentialConfigured")}");
        }

        void AssertView(JsonObject configRoot, string phase, bool qqEnabled, bool qqChat, bool officialEnabled,
            bool officialChat, bool feishuEnabled, bool feishuChat, bool localEnabled, bool localChat)
        {
            var platformView = configRoot["view"]?["platform"] as JsonObject;
            var rows = platformView?["platformPolicies"]?["value"] as JsonArray;
            Check($"{phase}: settings project all four canonical switches", rows?.Count >= 4
                && Switches(rows, "qq.private", qqEnabled, qqChat)
                && Switches(rows, "qq.official", officialEnabled, officialChat)
                && Switches(rows, "feishu", feishuEnabled, feishuChat)
                && Switches(rows, "local", localEnabled, localChat), $"policyRows={rows?.Count ?? 0}");
            Check($"{phase}: synthetic local roster retained",
                platformView?["localChannelIds"]?["value"]?.GetValue<string>() == "101",
                "roster equality only");
            var secrets = configRoot["secrets"] as JsonArray;
            Check($"{phase}: optional adapter credentials remain absent",
                secrets?.OfType<JsonObject>().FirstOrDefault(s => s["slot"]?.GetValue<int>() == 3)?["configured"]?.GetValue<bool>() == false,
                "credential configured flags only");
        }

        async Task<int> LocalOutboxAsync(string phase, bool enabled, bool available = true)
        {
            var (code, body) = await ZbaOpsGetAsync(panelPort, "/local");
            var local = code == 200 ? JsonNode.Parse(body) as JsonObject : null;
            var outbox = local?["outbox"] as JsonArray;
            Check($"{phase}: local availability and injection gate", code == 200
                && Flag(local, "available") == available && Flag(local, "enabled") == enabled
                && Flag(local, "tokenConfigured") == true && Flag(local, "canInject") == enabled,
                $"HTTP {code}; available={Flag(local, "available")}; enabled={Flag(local, "enabled")}; canInject={Flag(local, "canInject")}");
            Check($"{phase}: local outbox contains metadata only", outbox is not null
                && outbox.OfType<JsonObject>().Count() == outbox.Count
                && outbox.OfType<JsonObject>().All(item => item.Count == 4 && item["id"] is JsonValue
                    && item["key"] is JsonValue && item["length"] is JsonValue && item["sentAt"] is JsonValue),
                $"outboxCount={outbox?.Count ?? 0}");
            return outbox?.Count ?? 0;
        }

        async Task InjectAsync(string phase, int expected)
        {
            var (code, body) = await ZbaOpsPostAsync(panelPort, "/local/message", new JsonObject
            {
                ["id"] = 101, ["text"] = "synthetic platform switch probe", ["sender"] = "synthetic-member",
                ["isGroup"] = true, ["mentioned"] = true,
            }.ToJsonString());
            var node = JsonNode.Parse(body) as JsonObject;
            Check($"{phase}: local injection returns {expected}", code == expected
                && (expected == 200 ? Flag(node, "accepted") == true
                    : node?["error"]?["code"]?.GetValue<string>() == "local_channel_disabled"), $"HTTP {code}");
        }

        async Task StartReadyAsync(BotProcess bot, bool waitForOneBot = true)
        {
            if (waitForOneBot) await WaitForPortAsync(botWsPort, cts.Token);
            await WaitForPortAsync(panelPort, cts.Token);
            Check("synthetic bot is running", !bot.HasExited, $"exited={bot.HasExited}");
        }

        try
        {
            using (var bot = StartBot(env))
            {
                await StartReadyAsync(bot);
                var migrated = await ReadConfigAsync("pre-v1 migration");
                AssertView(migrated, "pre-v1 AND migration", true, false, false, true, false, false, true, true);
                var initialRows = await ReadPlatformsAsync("initial projection");
                AssertPlatform(initialRows, "migrated", "qq.official", false, false);
                AssertPlatform(initialRows, "migrated", "feishu", false, false);
                await LocalOutboxAsync("initial", true);

                var (_, _, feishuOn, _, _) = await SaveAsync("scalar Feishu enable",
                    new JsonObject { ["platform"] = new JsonObject { ["feishuEnabled"] = ZbaFieldSet(true) } });
                Check("scalar Feishu switch enables Feishu", feishuOn == true);
                var (_, _, feishuOff, _, _) = await SaveAsync("scalar Feishu disable",
                    new JsonObject { ["platform"] = new JsonObject { ["feishuEnabled"] = ZbaFieldSet(false) } });
                Check("scalar Feishu switch disables Feishu", feishuOff == false);

                var allOn = (await SaveAsync("canonical enable", RegisteredPoliciesPatch(true, true, true, true, true, true, true, true))).ReadView;
                AssertView(allOn, "canonical enable", true, true, true, true, true, true, true, true);
                var enabledRows = await ReadPlatformsAsync("canonical enable");
                AssertPlatform(enabledRows, "canonical enable", "local", true, false);
                AssertPlatform(enabledRows, "credential-free optional", "qq.official", true, true);
                AssertPlatform(enabledRows, "credential-free optional", "feishu", true, true);

                openAi.EnqueueReply("{\"suitability\":99,\"reply\":\"synthetic reply\"}");
                await InjectAsync("enabled chat positive control", 200);
                Check("enabled local chat reaches mock model", await WaitUntilAsync(() => openAi.Requests.Count > 0,
                    TimeSpan.FromSeconds(10)), $"modelRequests={openAi.Requests.Count}");
                var outboxReady = false;
                for (var i = 0; i < 40 && !outboxReady; i++)
                {
                    var (code, body) = await ZbaOpsGetAsync(panelPort, "/local");
                    outboxReady = code == 200 && (JsonNode.Parse(body)?["outbox"] as JsonArray)?.Count > 0;
                    if (!outboxReady) await Task.Delay(150, cts.Token);
                }
                Check("positive control reply drained to local outbox", outboxReady, "outboxCount > 0");
                var beforeMute = await LocalOutboxAsync("positive control", true);

                await SaveAsync("local mute", RegisteredPoliciesPatch(true, true, true, true, true, true, true, false));
                AssertPlatform(await ReadPlatformsAsync("local mute"), "local mute", "local", true, false);
                await LocalOutboxAsync("local mute", true);
                openAi.ClearRequests();
                await InjectAsync("muted chat still accepts injection", 200);
                await Task.Delay(2500, cts.Token);
                Check("muted local chat never requests model", openAi.Requests.Count == 0,
                    $"modelRequests={openAi.Requests.Count}");
                Check("muted local chat sends no reply", await LocalOutboxAsync("muted after injection", true) == beforeMute,
                    $"expectedOutboxCount={beforeMute}");

                await SaveAsync("local disabled with chat preference", RegisteredPoliciesPatch(true, true, true, true, true, true, false, true));
                AssertPlatform(await ReadPlatformsAsync("local disabled"), "local disabled", "local", false, false);
                await LocalOutboxAsync("local disabled", false);
                await InjectAsync("disabled local rejects injection", 403);
                Check("disabled local injection never requests model", openAi.Requests.Count == 0,
                    $"modelRequests={openAi.Requests.Count}");

                var (localOn, _, _, _, rosterOnView) = await SaveAsync("scalar local roster re-enables channel",
                    new JsonObject { ["platform"] = new JsonObject { ["localChannelIds"] = ZbaFieldSet("101") } });
                Check("scalar local roster enables local channel", localOn == true);
                AssertPlatform(await ReadPlatformsAsync("scalar local roster on"), "scalar local roster on", "local", true, false);
                await LocalOutboxAsync("scalar local roster on", true);

                var (localOff, _, _, _, rosterOffView) = await SaveAsync("scalar empty local roster disables channel",
                    new JsonObject { ["platform"] = new JsonObject { ["localChannelIds"] = ZbaFieldSet(string.Empty) } });
                Check("scalar empty local roster disables local channel",
                    localOff == false && rosterOffView["view"]?["platform"]?["localChannelIds"]?["value"]?.GetValue<string>() == string.Empty);
                AssertPlatform(await ReadPlatformsAsync("scalar local roster off"), "scalar local roster off", "local", false, false);
                await LocalOutboxAsync("scalar local roster off", false);
                await InjectAsync("scalar empty local roster rejects injection", 403);

                var (localRestored, _, _, _, _) = await SaveAsync("scalar local roster restore",
                    new JsonObject { ["platform"] = new JsonObject { ["localChannelIds"] = ZbaFieldSet("101") } });
                Check("scalar restored local roster enables channel", localRestored == true);
                await LocalOutboxAsync("scalar local roster restored", true);

                // Canonical policy disable + persist across restart
                var finalView = (await SaveAsync("final disable before restart",
                    RegisteredPoliciesPatch(false, true, false, true, false, false, true, false))).ReadView;
                AssertView(finalView, "persisted before restart", false, true, false, true, false, false, true, false);
                await bot.StopAsync();
            }

            using (var restarted = StartBot(env))
            {
                await StartReadyAsync(restarted, waitForOneBot: false);
                AssertView(await ReadConfigAsync("restart"), "restart persistence",
                    false, true, false, true, false, false, true, false);
                var rows = await ReadPlatformsAsync("restart");
                foreach (var platform in new[] { "qq.private", "qq.official", "feishu" })
                    AssertPlatform(rows, "restart", platform, false, false);
                AssertPlatform(rows, "restart", "local", true, false);
                var before = await LocalOutboxAsync("restart muted", true);
                openAi.ClearRequests();
                await InjectAsync("restart preserves local mute", 200);
                await Task.Delay(2500, cts.Token);
                Check("restart muted chat never requests model", openAi.Requests.Count == 0,
                    $"modelRequests={openAi.Requests.Count}");
                Check("restart muted chat sends no reply", await LocalOutboxAsync("restart after injection", true) == before,
                    $"expectedOutboxCount={before}");
                await restarted.StopAsync();
            }
        }
        catch (Exception ex)
        {
            Fail("s52 synthetic platform regression", $"exceptionType={ex.GetType().Name}; no payload/log diagnostics emitted");
        }
    }
}
