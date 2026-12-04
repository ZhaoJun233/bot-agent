extern alias ModelModule;
extern alias StorageModule;

using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Official;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Platforms;
using BotAgent.Adapters.Platforms.Feishu;
using BotAgent.Adapters.Time;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Model;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Engine.Platforms;
using BotAgent.Model;
using BotAgent.Platforms;
using BotAgent.Platforms.Net;
using BotAgent.Services;
using BotAgent.Services.Conversations;
using BotAgent.Services.Local;
using BotAgent.Services.Official;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Qq;
using BotAgent.Services.Resilience;
using Microsoft.Data.Sqlite;
using ModelClient = ModelModule::BotAgent.Model.ModelTransport;
using ModelDownloader = ModelModule::BotAgent.Model.ImageDownloader;
using ModelFetcher = ModelModule::BotAgent.Model.Net.IModelHttpFetcher;
using StorageDatabase = StorageModule::BotAgent.Adapters.Persistence.AppDatabase;
using StorageConvStore = StorageModule::BotAgent.Adapters.Persistence.ConversationStore;

namespace BotAgent.ReviewRemediationProbe;

internal static class Stage5BMessageSegmentTests
{
    private const string ChildArgument = "--stage5b-db";
    private const string SuccessMarker = "STAGE5B_DB failed=0";

    internal static Task<int?> TryRunChildAsync(string[] args)
        => args is [ChildArgument] ? Task.FromResult<int?>(RunDbEvolutionChild()) : Task.FromResult<int?>(null);

    public static async Task RunAsync(Action<bool, string> check)
    {
        VerifySegmentCodecAndProjection(check);
        await VerifyModelTransportProjectionAsync(check);
        await VerifyInboundGatewaySegmentOrderingAsync(check);
        await VerifyOutboundDegradationAndDlpAsync(check);
        VerifyOfficialTargetMapCompatibility(check);
        await ManagedCapabilityContractTests.RunIsolatedAsync(
            ChildArgument,
            SuccessMarker,
            check,
            "Stage 5B adds messages.segments_json idempotently with user_version == 15 and reconstructs legacy rows");
    }

    private static void VerifySegmentCodecAndProjection(Action<bool, string> check)
    {
        IReadOnlyList<MessageSegment> allSegments =
        [
            new TextSegment("hello"),
            new TextSegment("微笑", IsAside: true),
            new MentionSegment("10002", "群友A", IsSelf: false),
            new ReplyRefSegment("7001", "群友A", "昨天的问题", "10002", IsSelf: false, IsResolved: true),
            new ImageSegment("https://example.com/a.png", "猫猫"),
            new VoiceSegment("https://example.com/v.wav", "voice_ref_1", 4, "早安"),
            new FileSegment("report.pdf", "https://example.com/report.pdf", "file_1", 1024),
            new MusicCardSegment("netease", "12345", "晴天", "周杰伦", "https://example.com/m"),
            new MarkdownSegment("**bold**", "bold")
        ];

        var json = MessageSegmentCodec.Serialize(allSegments);
        var roundTrip = MessageSegmentCodec.Deserialize(json);
        check(!string.IsNullOrWhiteSpace(json) && roundTrip is { Count: 9 }
            && roundTrip[1] is TextSegment { Text: "微笑", IsAside: true }
            && roundTrip[2] is MentionSegment { TargetUserId: "10002", DisplayName: "群友A" }
            && roundTrip[3] is ReplyRefSegment { NativeMessageId: "7001", QuotedSenderName: "群友A" }
            && roundTrip[4] is ImageSegment { Url: "https://example.com/a.png", Summary: "猫猫" }
            && roundTrip[5] is VoiceSegment { DurationSeconds: 4, Transcript: "早安" }
            && roundTrip[6] is FileSegment { FileName: "report.pdf", SizeBytes: 1024 }
            && roundTrip[7] is MusicCardSegment { Platform: "netease", SongId: "12345" }
            && roundTrip[8] is MarkdownSegment { Markdown: "**bold**", PlainFallback: "bold" },
            "all 8 MessageSegment variants serialize and deserialize with exact fields");

        check(MessageSegmentCodec.Deserialize("{broken-json") is null
            && MessageSegmentCodec.Deserialize(string.Empty) is null,
            "corrupt or empty segments_json fails closed to null");

        var fallback = MessageSegmentCodec.DeserializeOrFallback(null, "旧消息", ["https://example.com/legacy.png"]);
        check(fallback is { Count: 2 }
            && fallback[0] is TextSegment { Text: "旧消息", IsAside: false }
            && fallback[1] is ImageSegment { Url: "https://example.com/legacy.png" },
            "DeserializeOrFallback reconstructs TextSegment + ImageSegment from legacy rows");

        IReadOnlyList<MessageSegment> quoteAndAside =
        [
            new ReplyRefSegment("7001", "群友A", "原话", "10002", IsSelf: false, IsResolved: true),
            new TextSegment("放下", IsAside: true),
            new TextSegment("行"),
            new TextSegment("端在桌上", IsAside: true)
        ];
        var rendered = MessageSegmentProjector.RenderForPrompt(quoteAndAside);
        var unpolluted = MessageSegmentProjector.ToUnpollutedText(quoteAndAside);
        check(rendered == "[回复 群友A「原话」] 〔旁白：放下〕行〔旁白：端在桌上〕"
            && unpolluted == "放下行端在桌上",
            "MessageSegmentProjector renders quote/aside markers cleanly without polluting raw text");

        var structuralAsideOnly = new ChatMessage
        {
            Role = MessageRole.Peer,
            Text = string.Empty,
            Segments = [new TextSegment("笑", IsAside: true), new TextSegment("?")]
        };
        var mixedBody = new ChatMessage
        {
            Role = MessageRole.Peer,
            Text = string.Empty,
            Segments = quoteAndAside
        };
        check(MessageSegmentProjector.IsAsideOnly(structuralAsideOnly)
            && !MessageSegmentProjector.IsAsideOnly(mixedBody),
            "IsAsideOnly recognizes structured aside-only messages and rejects mixed replies");
    }

    private static async Task VerifyModelTransportProjectionAsync(Action<bool, string> check)
    {
        var transport = new ModelClient(
            () => new ModelOptions
            {
                ApiKey = "sk-example123456",
                BaseUrl = "https://example.com/v1",
                Model = "example-model",
                MaxTokens = 512,
                DefaultTemperature = 0.7
            },
            new FakeModelHttpFetcher(),
            new FakeModelHttpFetcher(),
            new ModelDownloader(new FakeModelHttpFetcher()),
            TimeSpan.FromSeconds(10));

        var window = new[]
        {
            new ChatMessage
            {
                Role = MessageRole.Peer,
                SenderName = "群友A",
                SenderId = 10002,
                QqMessageId = 5001,
                Text = "原始纯文本不被污染",
                Timestamp = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(8)),
                Segments =
                [
                    new ReplyRefSegment("5000", "你", "机器人上一句", "10001", IsSelf: true, IsResolved: true),
                    new TextSegment("我也是"),
                    new TextSegment("笑", IsAside: true)
                ]
            }
        };

        var built = await transport.BuildAsync(window, "sys", new long[] { 5001 }, CancellationToken.None);
        var renderedContent = built.Payload["messages"]![1]!["content"]!.GetValue<string>();
        check(renderedContent.Contains("[回复 你「机器人上一句」] 我也是〔旁白：笑〕", StringComparison.Ordinal)
            && !renderedContent.Contains("原始纯文本不被污染", StringComparison.Ordinal)
            && window[0].Segments![1] is TextSegment { Text: "我也是" },
            "ModelTransport projects ChatMessage.Segments directly into LLM request without polluting stored raw segments");
    }

    private static async Task VerifyInboundGatewaySegmentOrderingAsync(Action<bool, string> check)
    {
        ClockBindings.InitializePlatforms();

        var obBox = new SettingsBox(new AppSettings());
        var obTransport = new FakeOneBotTransport();
        using var obGateway = new OneBotGateway(obBox, transportFactory: _ => obTransport) { SelfIdHint = 10001 };
        using var obAdapter = new QqChatSourcePlatformAdapter(
            obGateway, new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy), PlatformCapabilities.QqOneBot, "QQ私域", "私域");

        var obInbound = new List<InboundMessage>();
        obAdapter.InboundReceived += msg => { lock (obInbound) obInbound.Add(msg); };
        await obGateway.StartAsync();

        var arrayMsgFrame = new JsonObject
        {
            ["post_type"] = "message",
            ["message_type"] = "group",
            ["self_id"] = 10001L,
            ["group_id"] = 10005L,
            ["user_id"] = 10002L,
            ["message_id"] = 9101L,
            ["time"] = 1_700_000_100L,
            ["sender"] = new JsonObject { ["user_id"] = 10002L, ["nickname"] = "群友A" },
            ["message"] = new JsonArray
            {
                new JsonObject { ["type"] = "reply", ["data"] = new JsonObject { ["id"] = "9001", ["qq"] = "10001" } },
                new JsonObject { ["type"] = "at", ["data"] = new JsonObject { ["qq"] = "10002", ["name"] = "群友A" } },
                new JsonObject { ["type"] = "text", ["data"] = new JsonObject { ["text"] = "看这张图 " } },
                new JsonObject { ["type"] = "image", ["data"] = new JsonObject { ["url"] = "https://example.com/1.png", ["summary"] = "图" } },
                new JsonObject { ["type"] = "record", ["data"] = new JsonObject { ["url"] = "https://example.com/v.amr", ["seconds"] = 3 } },
                new JsonObject { ["type"] = "file", ["data"] = new JsonObject { ["name"] = "doc.pdf", ["url"] = "https://example.com/doc.pdf", ["file_size"] = 2048L } },
                new JsonObject { ["type"] = "music", ["data"] = new JsonObject { ["type"] = "163", ["id"] = "888", ["title"] = "Song" } }
            }
        }.ToJsonString();

        var cqMsgFrame = new JsonObject
        {
            ["post_type"] = "message",
            ["message_type"] = "group",
            ["self_id"] = 10001L,
            ["group_id"] = 10005L,
            ["user_id"] = 10002L,
            ["message_id"] = 9102L,
            ["time"] = 1_700_000_105L,
            ["sender"] = new JsonObject { ["user_id"] = 10002L, ["nickname"] = "群友A" },
            ["raw_message"] = "[CQ:reply,id=9002]你好[CQ:at,qq=10001][CQ:image,url=https://example.com/2.png]"
        }.ToJsonString();

        var shareCardFrame = new JsonObject
        {
            ["post_type"] = "message",
            ["message_type"] = "group",
            ["self_id"] = 10001L,
            ["group_id"] = 10005L,
            ["user_id"] = 10002L,
            ["message_id"] = 9103L,
            ["time"] = 1_700_000_110L,
            ["sender"] = new JsonObject { ["user_id"] = 10002L, ["nickname"] = "群友A" },
            ["message"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "json",
                    ["data"] = new JsonObject
                    {
                        ["data"] = new JsonObject
                        {
                            ["meta"] = new JsonObject
                            {
                                ["news"] = new JsonObject
                                {
                                    ["title"] = "合成新闻标题",
                                    ["jumpUrl"] = "https://example.com/news/1"
                                }
                            }
                        }.ToJsonString()
                    }
                }
            }
        }.ToJsonString();

        obTransport.EmitText(arrayMsgFrame);
        obTransport.EmitText(cqMsgFrame);
        obTransport.EmitText(shareCardFrame);
        for (var i = 0; i < 60; i++)
        {
            lock (obInbound) { if (obInbound.Count >= 3) break; }
            await Task.Delay(25);
        }
        await obGateway.StopAsync();

        List<InboundMessage> capturedOb;
        lock (obInbound) capturedOb = [.. obInbound];
        check(capturedOb.Count == 3
            && capturedOb[0].Segments is { Count: 7 }
            && capturedOb[0].Segments![0] is ReplyRefSegment { NativeMessageId: "9001", IsSelf: true }
            && capturedOb[0].Segments![1] is MentionSegment { TargetUserId: "10002", DisplayName: "群友A" }
            && capturedOb[0].Segments![2] is TextSegment { Text: "看这张图 " }
            && capturedOb[0].Segments![3] is ImageSegment { Url: "https://example.com/1.png", Summary: "图" }
            && capturedOb[0].Segments![4] is VoiceSegment { DurationSeconds: 3 }
            && capturedOb[0].Segments![5] is FileSegment { FileName: "doc.pdf", SizeBytes: 2048 }
            && capturedOb[0].Segments![6] is MusicCardSegment { SongId: "888" },
            "OneBotGateway preserves exact segment ordering across all 7 inbound segment types");

        check(capturedOb.Count == 3
            && capturedOb[1].Segments is { Count: 4 }
            && capturedOb[1].Segments![0] is ReplyRefSegment { NativeMessageId: "9002" }
            && capturedOb[1].Segments![1] is TextSegment { Text: "你好" }
            && capturedOb[1].Segments![2] is MentionSegment { IsSelf: true }
            && capturedOb[1].Segments![3] is ImageSegment { Url: "https://example.com/2.png" },
            "OneBotGateway preserves exact arrival ordering for CQ codes");

        check(capturedOb.Count == 3
            && capturedOb[2].Segments is { Count: 1 }
            && capturedOb[2].Segments![0] is TextSegment { Text: var cardText }
            && cardText.Contains("[分享卡片:合成新闻标题]", StringComparison.Ordinal)
            && cardText.Contains("https://example.com/news/1", StringComparison.Ordinal),
            "OneBotGateway retains share card title and jumpUrl inside TextSegment for prompt projection");

        var root = Path.Combine(Path.GetTempPath(), "botagent-5b-feishu-in-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var feishuBox = new SettingsBox(new AppSettings
            {
                FeishuEnabled = true,
                FeishuAppId = "cli_synth_in",
                FeishuAppSecret = "sec_synth_in",
                FeishuVerificationToken = "tok_synth_in",
                FeishuWhitelist = "*"
            });
            using var feishuGw = new FeishuBotGateway(
                feishuBox,
                new FeishuOutboundMockHttp(),
                log: null,
                ids: new FeishuIdMap(Path.Combine(root, "feishu-ids-v2.json")),
                dedupStore: new FeishuDedupStub());
            var feishuMsgs = new List<InboundMessage>();
            feishuGw.InboundReceived += feishuMsgs.Add;

            var postContent = new JsonObject
            {
                ["zh_cn"] = new JsonObject
                {
                    ["title"] = "标题",
                    ["content"] = new JsonArray
                    {
                        new JsonArray
                        {
                            new JsonObject { ["tag"] = "at", ["user_id"] = "ou_10002", ["user_name"] = "群友A" },
                            new JsonObject { ["tag"] = "text", ["text"] = "查看 " },
                            new JsonObject { ["tag"] = "img", ["image_key"] = "img_k1" }
                        }
                    }
                }
            }.ToJsonString();

            var webhookBody = new JsonObject
            {
                ["header"] = new JsonObject
                {
                    ["event_id"] = "evt_5b_post_1",
                    ["event_type"] = "im.message.receive_v1",
                    ["token"] = "tok_synth_in"
                },
                ["event"] = new JsonObject
                {
                    ["sender"] = new JsonObject
                    {
                        ["sender_type"] = "user",
                        ["sender_id"] = new JsonObject { ["open_id"] = "ou_10002", ["user_id"] = "u_10002" }
                    },
                    ["message"] = new JsonObject
                    {
                        ["message_id"] = "om_msg_1",
                        ["chat_type"] = "group",
                        ["chat_id"] = "oc_group_1",
                        ["message_type"] = "post",
                        ["parent_id"] = "om_parent_0",
                        ["root_id"] = "om_parent_0",
                        ["thread_id"] = "",
                        ["mentions"] = new JsonArray(),
                        ["content"] = postContent
                    }
                }
            }.ToJsonString();

            var res = await feishuGw.HandleWebhookAsync(webhookBody, null, null, null);
            check(res.Handled && res.StatusCode == 200
                && feishuMsgs.Count == 1
                && feishuMsgs[0].Segments is { Count: 5 }
                && feishuMsgs[0].Segments![0] is ReplyRefSegment { NativeMessageId: "om_parent_0" }
                && feishuMsgs[0].Segments![1] is TextSegment { Text: "标题" }
                && feishuMsgs[0].Segments![2] is MentionSegment { TargetUserId: "ou_10002", DisplayName: "群友A" }
                && feishuMsgs[0].Segments![3] is TextSegment { Text: "查看 " }
                && feishuMsgs[0].Segments![4] is ImageSegment { Url: "feishu-media://om_msg_1/img_k1" },
                "FeishuBotGateway preserves ordered ReplyRef + post segments on InboundMessage");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyOutboundDegradationAndDlpAsync(Action<bool, string> check)
    {
        ClockBindings.InitializePlatforms();
        ClockBindings.InitializeEngine();

        var localSource = new LocalChannelSource();
        var localCtx = new PlatformContext(PlatformId.Local, AccountScope.Legacy);
        using var localAdapter = new QqChatSourcePlatformAdapter(localSource, localCtx, PlatformCapabilities.Local, "本地", "本地");
        await localSource.StartAsync();
        await localAdapter.StartAsync();

        var target = new ConversationId(PlatformId.Local, AccountScope.Legacy, ConversationKind.GroupChat,
            Channels.LocalTarget(1).ToString(CultureInfo.InvariantCulture));
        var richOutbound = new OutboundMessage(target, string.Empty)
        {
            SourceKey = Channels.Key(Channels.Local, true, Channels.LocalTarget(1)),
            Segments =
            [
                new TextSegment("看看"),
                new ImageSegment(Summary: "日落图", InlineBytes: [1, 2, 3]),
                new VoiceSegment(Url: "https://example.com/voice.wav", Transcript: "早安"),
                new MusicCardSegment("netease", "42", "晴天", "周杰伦", "https://example.com/song"),
                new MarkdownSegment("**高亮**", "高亮")
            ]
        };

        var degraded = await localAdapter.SendAsync(localCtx, richOutbound);
        check(degraded.Status == DeliveryStatus.Degraded
            && degraded.ReasonCode == "degraded"
            && degraded.DegradedFrom is not null
            && degraded.DegradedFrom.Contains("image_degraded_to_text", StringComparison.Ordinal)
            && degraded.DegradedFrom.Contains("voice_degraded_to_text", StringComparison.Ordinal)
            && degraded.DegradedFrom.Contains("music_degraded_to_text", StringComparison.Ordinal)
            && degraded.DegradedFrom.Contains("markdown_degraded_to_plain", StringComparison.Ordinal)
            && localSource.Outbox.Count == 1
            && localSource.Outbox[0].Text.Contains("日落图", StringComparison.Ordinal)
            && localSource.Outbox[0].Text.Contains("早安", StringComparison.Ordinal),
            "QqChatSourcePlatformAdapter + MessageSegmentDegrader declaratively degrade unsupported segments to readable text");

        var auditLog = new List<AuditEvent>();
        var audit = new TestAuditChain(auditLog);
        var wrapped = PlatformMessengerPipeline.Wrap(
            localAdapter,
            () => null,
            () => audit,
            () => null,
            () => null);

        var secretInSegment = new OutboundMessage(target, string.Empty)
        {
            SourceKey = richOutbound.SourceKey,
            Segments = [new TextSegment("密钥是 sk-example123456")]
        };
        var blocked = await wrapped.SendAsync(localCtx, secretInSegment);
        check(!blocked.IsSuccess && blocked.ReasonCode == "dlp_blocked" && auditLog.Count == 1 && localSource.Outbox.Count == 1,
            "AuditAndMaskMessengerDecorator blocks sensitive secrets inside OutboundMessage.Segments fail-closed");

        var root = Path.Combine(Path.GetTempPath(), "botagent-5b-feishu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new AppSettings
            {
                FeishuEnabled = true,
                FeishuAppId = "cli_synth_5b",
                FeishuAppSecret = "sec_synth_5b",
                FeishuVerificationToken = "tok_synth_5b",
                FeishuWhitelist = "oc_synth_5b"
            };
            var box = new SettingsBox(settings);
            var http = new FeishuOutboundMockHttp();
            using var feishu = new FeishuBotGateway(
                box,
                http,
                ids: new FeishuIdMap(Path.Combine(root, "feishu-ids-v2.json")));
            await feishu.StartAsync();

            var feishuConv = new ConversationId(PlatformId.Feishu, AccountScope.Default, ConversationKind.GroupChat, "oc_synth_5b");
            var legacyVoiceRejected = await feishu.SendAsync(
                feishu.Context,
                new OutboundMessage(feishuConv, string.Empty, VoiceUrl: "https://example.com/v.wav"));
            check(!legacyVoiceRejected.IsSuccess && legacyVoiceRejected.ReasonCode == "unsupported_media",
                "Feishu preserves unsupported_media rejection for legacy unsegmented VoiceUrl");

            var segmentedVoiceDegraded = await feishu.SendAsync(
                feishu.Context,
                new OutboundMessage(feishuConv, string.Empty)
                {
                    Segments = [new VoiceSegment(Url: "https://example.com/v.wav", Transcript: "转写文字"), new FileSegment("a.txt")]
                });
            check(segmentedVoiceDegraded.Status == DeliveryStatus.Degraded
                && segmentedVoiceDegraded.ReasonCode == "degraded"
                && segmentedVoiceDegraded.DegradedFrom is not null
                && segmentedVoiceDegraded.DegradedFrom.Contains("voice_degraded_to_text", StringComparison.Ordinal)
                && segmentedVoiceDegraded.DegradedFrom.Contains("file_degraded_to_text", StringComparison.Ordinal),
                "FeishuBotGateway declaratively degrades unsupported Voice/File segments when Segments is populated");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifyOfficialTargetMapCompatibility(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "botagent-5b-official-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ids = new OfficialIdentityMap(Path.Combine(root, "official-ids.json"));
            var appId = "10001";
            var groupScope = new OfficialIdentityScope(appId, OfficialIdentityKind.Group);
            var alias = ids.AliasFor(new OfficialIdentityKey(groupScope, "group_openid_5b"));
            var memberScope = new OfficialIdentityScope(appId, OfficialIdentityKind.GroupMember,
                new ConversationId(PlatformId.QqOfficial, appId, ConversationKind.GroupChat, "group_openid_5b"));
            var userAlias = ids.AliasFor(new OfficialIdentityKey(memberScope, "user_openid_5b"));

            var settings = new AppSettings { OfficialAppId = appId, OfficialAppSecret = "sec_synth" };
            var box = new SettingsBox(settings);
            using var gateway = new OfficialBotGateway(
                box,
                new FeishuOutboundMockHttp(),
                () => ids,
                _ => { },
                () => new OfficialDeliveryLedger(new FakeSnapshot(), appId));

            IOfficialTargetMap targetMap = gateway;
            var nativeConv = new ConversationId(PlatformId.QqOfficial, AccountScope.Legacy, ConversationKind.GroupChat, "group_openid_5b");
            var legacyConv = new ConversationId(PlatformId.QqOfficial, AccountScope.Legacy, ConversationKind.GroupChat, alias.ToString(CultureInfo.InvariantCulture));
            var unknownConv = new ConversationId(PlatformId.QqOfficial, AccountScope.Legacy, ConversationKind.GroupChat, "unseen_openid");

            check(targetMap.TryGetTargetConversation(true, alias, out var mapped) && mapped == nativeConv
                && targetMap.TryGetTargetAlias(nativeConv, out var resolvedAlias) && resolvedAlias == alias
                && targetMap.TryGetTargetAlias(legacyConv, out var resolvedLegacy) && resolvedLegacy == alias
                && !targetMap.TryGetTargetAlias(unknownConv, out _)
                && gateway.ResolveProfileSubject(userAlias, nativeConv) == "user_openid_5b"
                && gateway.ResolveProfileSubject(userAlias, legacyConv) == "user_openid_5b",
                "OfficialBotGateway IOfficialTargetMap & ResolveProfileSubject resolve both legacy alias and native openid read-only");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static int RunDbEvolutionChild()
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name =>
            new[] { "BOTAGENT_", "QQCHAT_", "OPENAI_", "MINIMAX_", "TTS_", "HARNESS_", "HEALTH_PORT" }
                .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray())
            Environment.SetEnvironmentVariable(name, null);

        var root = Path.Combine(Path.GetTempPath(), "botagent-5b-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("BOTAGENT_DATA_DIR", root);
        Environment.SetEnvironmentVariable("QQCHAT_DATA_DIR", root);
        ClockBindings.InitializeStorage();
        ClockBindings.InitializeEngine();

        var passed = 0;
        void Check(bool cond, string label)
        {
            if (!cond) throw new InvalidOperationException("stage5b_db:" + label);
            passed++;
            Console.WriteLine("PASS " + label);
        }

        try
        {
            var dbPath = Path.Combine(root, "data", "botagent.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE conversations(
                      id TEXT PRIMARY KEY, source_key TEXT UNIQUE, kind TEXT NOT NULL, name TEXT NOT NULL,
                      avatar_text TEXT, avatar_url TEXT, avatar_index INTEGER NOT NULL DEFAULT 0,
                      last_time_unix INTEGER NOT NULL DEFAULT 0, unread_count INTEGER NOT NULL DEFAULT 0,
                      history_loaded INTEGER NOT NULL DEFAULT 0, max_messages INTEGER NOT NULL DEFAULT 500,
                      next_seq INTEGER NOT NULL DEFAULT 0, updated_unix INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE messages(
                      source_key TEXT NOT NULL, seq INTEGER NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL,
                      time_unix INTEGER NOT NULL, sender_name TEXT, sender_id INTEGER,
                      qq_message_id INTEGER, recalled INTEGER NOT NULL DEFAULT 0,
                      images TEXT, archived INTEGER NOT NULL DEFAULT 0,
                      PRIMARY KEY (source_key, seq)
                    );
                    CREATE TABLE configuration_state(id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL, floor INTEGER NOT NULL);
                    CREATE TABLE configuration_generations(generation TEXT PRIMARY KEY, hmac_key BLOB NOT NULL, codec_revision TEXT NOT NULL);
                    CREATE TABLE configuration_field_modes(field_id INTEGER PRIMARY KEY, user_mode INTEGER NOT NULL);
                    CREATE TABLE configuration_operations(authority TEXT NOT NULL, subject TEXT NOT NULL, resource TEXT NOT NULL, operation_key TEXT NOT NULL, namespace TEXT NOT NULL, generation TEXT NOT NULL, expires_unix INTEGER NOT NULL, fingerprint BLOB NOT NULL, receipt TEXT NOT NULL, terminal INTEGER NOT NULL, PRIMARY KEY(authority,subject,resource,operation_key));
                    CREATE TABLE configuration_devices(device_key TEXT PRIMARY KEY, active_name TEXT NOT NULL, desired_name TEXT NOT NULL, desired_enabled INTEGER NOT NULL, deleted INTEGER NOT NULL, rename_pending INTEGER NOT NULL);
                    CREATE TABLE configuration_revoked_names(name TEXT COLLATE NOCASE PRIMARY KEY, device_key TEXT NOT NULL);
                    INSERT INTO meta(key, value) VALUES('configuration_schema', '1');
                    INSERT INTO conversations(id, source_key, kind, name, next_seq, updated_unix)
                      VALUES('conv_1', 'group:10001', 'GroupChat', '群聊 10001', 1, 1700000000);
                    INSERT INTO messages(source_key, seq, role, text, time_unix, sender_name, sender_id, qq_message_id, recalled, images, archived)
                      VALUES('group:10001', 1, 'Peer', 'legacy text', 1700000000, '群友A', 10002, 7001, 0, '["https://example.com/a.png"]', 0);
                    PRAGMA user_version = 15;
                    """;
                cmd.ExecuteNonQuery();
            }

            StorageDatabase.Initialize(dbPath);
            var userVer = StorageDatabase.Scalar<long>("PRAGMA user_version;");
            var cols = StorageDatabase.Query("PRAGMA table_info(messages);", r => r.GetString(1));
            Check(userVer == 15 && cols.Contains("segments_json"),
                "Initialize upgrades legacy v15 messages table idempotently while keeping user_version == 15");

            var store = new StorageConvStore();
            var loaded = store.LoadAsync();
            Check(loaded.Count == 1 && loaded[0].Messages.Count == 1 && loaded[0].Messages[0].SegmentsJson is null,
                "legacy rows preserve null segments_json until explicitly rewritten");

            var conv = BotConversation.FromRecord(loaded[0]);
            var legacyRestored = conv.Messages[0];
            Check(legacyRestored.Segments is { Count: 2 }
                && legacyRestored.Segments[0] is TextSegment { Text: "legacy text" }
                && legacyRestored.Segments[1] is ImageSegment { Url: "https://example.com/a.png" },
                "BotConversation.FromRecord reconstructs TextSegment + ImageSegment on null segments_json");

            conv.Append(new ChatMessage
            {
                Role = MessageRole.Peer,
                SenderName = "群友B",
                SenderId = 10003,
                QqMessageId = 7002,
                Text = "[回复 群友A「legacy text」] 收到〔旁白：点头〕",
                Timestamp = new DateTimeOffset(2026, 12, 2, 10, 1, 0, TimeSpan.FromHours(8)),
                Segments =
                [
                    new ReplyRefSegment("7001", "群友A", "legacy text", "10002", IsSelf: false, IsResolved: true),
                    new TextSegment("收到"),
                    new TextSegment("点头", IsAside: true)
                ]
            });

            store.RequestSave([conv.ToRecord()]);
            var reloaded = store.LoadAsync();
            var convReloaded = BotConversation.FromRecord(reloaded[0]);
            var segMsg = convReloaded.Messages[^1];
            Check(!string.IsNullOrWhiteSpace(reloaded[0].Messages[^1].SegmentsJson)
                && segMsg.Text == "[回复 群友A「legacy text」] 收到〔旁白：点头〕"
                && segMsg.Segments is { Count: 3 }
                && segMsg.Segments[0] is ReplyRefSegment { NativeMessageId: "7001", QuotedSenderName: "群友A" }
                && segMsg.Segments[1] is TextSegment { Text: "收到", IsAside: false }
                && segMsg.Segments[2] is TextSegment { Text: "点头", IsAside: true },
                "ConversationStore persists both segments_json and plain-text projection and restores exact segments");

            Console.WriteLine($"{SuccessMarker} passed={passed}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"STAGE5B_DB failed=1 passed={passed} type={ex.GetType().Name} detail={ex.Message}");
            return 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class FakeSnapshot : IOfficialDeliverySnapshot
    {
        private string? _snapshot;
        public string? Load() => _snapshot;
        public void Commit(string snapshot) => _snapshot = snapshot;
        public void Dispose() { }
    }

    private sealed class FeishuDedupStub : IWebhookDedupStore
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        public bool TryRegister(IReadOnlyList<string> keys, DateTimeOffset seenAt, TimeSpan ttl)
        {
            if (keys.Any(_seen.Contains)) return false;
            foreach (var k in keys) _seen.Add(k);
            return true;
        }
    }

    private sealed class FakeOneBotTransport : IOneBotTransport
    {
        public event Action<string>? OnText;
        public event Action<bool>? OnStateChanged;
        public bool IsConnected { get; private set; }
        public Task StartAsync() { IsConnected = true; OnStateChanged?.Invoke(true); return Task.CompletedTask; }
        public void Stop() { IsConnected = false; OnStateChanged?.Invoke(false); }
        public Task StopAsync(CancellationToken ct = default) { Stop(); return Task.CompletedTask; }
        public Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct = default) => Task.CompletedTask;
        public void EmitText(string text) => OnText?.Invoke(text);
        public void Dispose() { }
    }

    private sealed class TestAuditChain(List<AuditEvent> events) : IAuditChain
    {
        public void Append(AuditEvent auditEvent) => events.Add(auditEvent);
        public AuditVerification Verify() => new(true, null, null, events.Count);
    }

    private sealed class FakeModelHttpFetcher : ModelFetcher
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = content }, ct);
    }

    private sealed class FeishuOutboundMockHttp : IPlatformHttpFetcher
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = path.Contains("tenant_access_token", StringComparison.Ordinal)
                ? """{"code":0,"tenant_access_token":"tok_synth","expire":7200}"""
                : """{"code":0,"data":{"message_id":"om_sent_5b"}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct = default)
            => SendAsync(request, ct);
        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = content }, ct);
    }
}
