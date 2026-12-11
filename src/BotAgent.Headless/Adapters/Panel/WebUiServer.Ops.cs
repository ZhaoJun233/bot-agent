extern alias StorageModule;

using System.Text.Json.Nodes;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Services;
using BotAgent.Services.OneBot;
using BotAgent.Services.Ops;
using BotAgent.Services.Platforms;
using BotAgent.Services.Qq;

namespace BotAgent.Adapters.Panel;

public sealed partial class WebUiServer
{
    private void WriteTtsConfToHost()
    {
        try
        {
            if (!TtsConfFile.TryWrite(BuildTtsConfiguration(_settings, _secrets.LoadTtsKey() ?? string.Empty)))
                FileLog.Write("Web", "TTS projection unavailable");
        }
        catch (Exception)
        {
            FileLog.Write("Web", "TTS projection unavailable");
        }
    }

    internal static ApplyStepReport ProjectTtsConfiguration(ConfigurationVersion expected, AppSettings settings)
    {
        string key;
        using (var connection = AppDatabase.Open())
        using (var transaction = connection.BeginTransaction(deferred: true))
        {
            if (StorageModule::BotAgent.Storage.ConfigurationStorageBridge.ReadConfigurationVersion(connection) != expected)
                return new(ApplyStep.TtsFileProjection, ApplyState.Failed, "configuration_superseded");
            key = StorageModule::BotAgent.Adapters.Persistence.SecretsStore.LoadInTransaction(connection, WritableSecretSlot.TtsApiKey) ?? string.Empty;
            transaction.Commit();
        }

        try
        {
            return TtsConfFile.TryWrite(BuildTtsConfiguration(settings, key))
                ? new(ApplyStep.TtsFileProjection, ApplyState.Applied, null)
                : new(ApplyStep.TtsFileProjection, ApplyState.Failed, "projection_unavailable");
        }
        catch (Exception)
        {
            return new(ApplyStep.TtsFileProjection, ApplyState.Unknown, "projection_unavailable");
        }
    }

    private static string BuildTtsConfiguration(AppSettings settings, string key)
    {
        if (new[] { key, settings.TtsProvider, settings.TtsApiBase, settings.TtsModel }.Any(value => value.Contains('\r') || value.Contains('\n')))
            throw new InvalidOperationException("tts_projection_invalid");
        return "# Managed TTS configuration\n" + $"MINIMAX_API_KEY={key}\nOPENAI_TTS_API_KEY={key}\nTTS_PROVIDER={settings.TtsProvider}\n"
            + (string.Equals(settings.TtsProvider, "openai", StringComparison.OrdinalIgnoreCase)
                ? $"OPENAI_TTS_BASE_URL={settings.TtsApiBase}\nOPENAI_TTS_MODEL={settings.TtsModel}\n"
                : $"MINIMAX_API_BASE={settings.TtsApiBase}\nMINIMAX_MODEL={settings.TtsModel}\n");
    }

    /// <summary>水位（#121）：库与日志目录占多少、备份多久没跑、RSS 与 swap、进程启动时刻。</summary>
    private JsonObject OpsFacts() => PanelStatusFacts.Build(_backups, _hostFacts,
        () => AppDatabase.FilePath, Clock.Now);

    public static (bool Ready, JsonObject Payload) BuildReadyzPayload(
        IPlatformRegistry? platformRegistry,
        IChatChannelSource? fallbackSource = null)
    {
        if (platformRegistry is null)
        {
            var fallbackReady = fallbackSource?.IsConnected ?? false;
            return (fallbackReady, new JsonObject
            {
                ["ready"] = fallbackReady,
                ["onebot"] = fallbackReady ? "connected" : "disconnected",
                ["platforms"] = new JsonObject(),
            });
        }

        var enabled = platformRegistry.GetSnapshots().Where(s => s.Enabled).ToList();
        var ready = enabled.Count > 0 && enabled.All(s => s.Connected);

        var qqSnapshots = enabled.Where(s => string.Equals(
            PlatformId.Normalize(s.PlatformId),
            PlatformId.QqPrivate,
            StringComparison.OrdinalIgnoreCase)).ToList();
        var onebotStatus = qqSnapshots.Count == 0
            ? "disabled"
            : qqSnapshots.All(s => s.Connected) ? "connected" : "disconnected";

        var platforms = new JsonObject();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var snap in enabled)
        {
            var pid = PlatformId.Normalize(snap.PlatformId);
            counts[pid] = counts.GetValueOrDefault(pid) + 1;
        }

        foreach (var snap in enabled)
        {
            var pid = PlatformId.Normalize(snap.PlatformId);
            var key = counts[pid] > 1 && !string.IsNullOrEmpty(snap.InstanceId)
                ? $"{pid}:{snap.AccountScope}:{snap.InstanceId}"
                : pid;
            platforms[key] = new JsonObject
            {
                ["connected"] = snap.Connected,
                ["lastErrorCode"] = snap.LastErrorCode,
            };
        }

        return (ready, new JsonObject
        {
            ["ready"] = ready,
            ["onebot"] = onebotStatus,
            ["platforms"] = platforms,
        });
    }

    private JsonObject BuildStatus() => new()
    {
        ["status"] = "running",
        ["uptimeSeconds"] = (int)(Clock.Now - _startedAt).TotalSeconds,
        ["startedAt"] = _startedAt.ToString("O"),
        ["onebot"] = new JsonObject
        {
            ["connected"] = IsPlatformConnected(PlatformId.QqPrivate),
            ["protocol"] = _settings.OneBotProtocol,
            ["address"] = _settings.OneBotAddress
        },
        ["account"] = new JsonObject
        {
            ["uin"] = _settings.NormalizedUin,
            ["selfId"] = _identity.SelfId,
            ["online"] = _scheduler.AccountOnline
        },
        ["login"] = new JsonObject
        {
            ["qrAvailable"] = _loginQr.Configured,
            ["napcatWebUi"] = _loginQr.WebUiDisplay
        },
        ["agent"] = new JsonObject
        {
            ["enabled"] = _settings.AiModeEnabled,
            ["model"] = _settings.Model,
            ["groupInterjectionProbability"] = _settings.GroupInterjectionProbability,
            ["personaConfigured"] = !string.IsNullOrWhiteSpace(_settings.BotPersona)
        },
        ["conversations"] = _registry.Snapshot().Count,
        ["inFlightReplies"] = _reply.InFlightReplies,
        ["queuedReplies"] = _reply.QueuedReplies,
        ["profileSummaries"] = _scheduler.SummaryDoneCount,
        ["profileSummaryFailures"] = _scheduler.SummaryFailCount,
        ["stickers"] = _stickers.Store.Count,
        ["stickersDescribed"] = _stickers.Store.DescribedCount,
        ["stickersPending"] = _stickers.PendingDescribe,
        ["ops"] = OpsFacts()
    };

    private const int MaxFeishuWebhookBodyBytes = 1_048_576;

    private void MountPlatformWebhooks()
    {
        MountExecutionNodeEndpoints();
        if (_platformRegistry is null) return;
        foreach (var adapter in _platformRegistry.Adapters)
        {
            var webhook = adapter.GetCapability<IPlatformWebhookHandler>();
            if (webhook is null || string.IsNullOrWhiteSpace(webhook.RoutePath)) continue;
            var context = adapter.Context;
            _webhooks.RegisterWebhook(new PlatformWebhookRegistration(
                webhook.PlatformId,
                webhook.RoutePath,
                webhook,
                IsEnabled: () => ResolvePlatformWebhookEnabled(context),
                MaxBodyBytes: MaxFeishuWebhookBodyBytes,
                MaxConcurrency: 16,
                BodyReadTimeout: TimeSpan.FromSeconds(30)));
        }
    }

    private void MountExecutionNodeEndpoints()
    {
        if (_executionNodeHub is null) return;
        var hub = _executionNodeHub;
        _webhooks.RegisterWebSocket(new PlatformWebSocketRegistration(
            "execution-nodes",
            "/ws/execution-nodes",
            hub.HandleWebSocketAsync,
            IsEnabled: () => hub.IsEnabled,
            MaxConcurrency: 8));
        var callback = hub.CreateCallbackWebhookHandler();
        _webhooks.RegisterWebhook(new PlatformWebhookRegistration(
            callback.PlatformId,
            callback.RoutePath,
            callback,
            IsEnabled: () => hub.IsEnabled,
            MaxBodyBytes: 16_384,
            MaxConcurrency: 16,
            BodyReadTimeout: TimeSpan.FromSeconds(10),
            DisabledErrorCode: "execution_nodes_disabled",
            DisabledReason: "execution_nodes_disabled"));
    }

    private bool ResolvePlatformWebhookEnabled(PlatformContext context)
    {
        var settings = _box.Current;
        if (settings.RuntimePlatformPolicies.HasValue)
        {
            var rules = PlatformSwitchSettings.ResolvePolicyRules(
                settings,
                context,
                System.Collections.Immutable.ImmutableArray<ActionId>.Empty);
            return rules.Enabled == ToggleRule.Enabled;
        }

        return PlatformSwitchSettings.Read(settings, context.PlatformId, context.AccountScope).Enabled;
    }
}
