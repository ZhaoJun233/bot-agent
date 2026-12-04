using System.Diagnostics;
using System.Text.Json.Nodes;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Plugins;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Tools;
using BotAgent.Panel;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.Conversations;
using BotAgent.Services.Evaluation;
using BotAgent.Services.Mcp;
using BotAgent.Services.Music;
using BotAgent.Services.NapCat;
using BotAgent.Services.Net;
using BotAgent.Services.Ops;
using BotAgent.Services.Participation;
using BotAgent.Services.Permissions;
using BotAgent.Services.Platforms;
using BotAgent.Services.Plugins;
using BotAgent.Services.Reply;
using BotAgent.Services.Stickers;
using BotAgent.Services.Tools;
using BotAgent.Services.Voice;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed record ZbaOpsDependencies(
    ConversationRegistry Registry,
    HealthReportService? HealthReports = null,
    ParticipationUseCase? Participation = null,
    LoginQrService? LoginQr = null,
    IResearchDiagnostics? Research = null,
    VoiceUseCase? Voice = null,
    MusicUseCase? Music = null,
    IHttpFetcher? NeteaseHttp = null,
    ISecretsRepository? Secrets = null,
    StickerService? Stickers = null,
    MoodStore? Mood = null,
    SessionPolicyLedger? SessionPolicies = null,
    IHostFacts? HostFacts = null,
    IPlatformRegistry? PlatformRegistry = null,
    ReplyPipeline? Reply = null,
    BotScheduler? Scheduler = null,
    McpToolUseCase? Mcp = null,
    BackgroundEvaluatorQueue? Background = null,
    WebUiServer? DeployHost = null,
    Action? OnRestart = null,
    Func<string, string, Task<bool>>? SendAsBot = null);

internal sealed partial class ZbaHostBackend
{
    private ZbaOpsDependencies? _ops;

    internal IResearchDiagnostics ResearchDiagnostics =>
        _ops?.Research ?? throw new ZbaBackendException(503, "research_unavailable", "联网研究服务不可用。");

    internal void AttachOpsAndDiagnostics(ZbaOpsDependencies deps)
        => _ops = deps ?? throw new ArgumentNullException(nameof(deps));

    public PluginHttpBinding<ConfigurationCaller> CreateOpsBinding() => OpsHttpContract.Bind<ConfigurationCaller>(
        (_, ct) => ReadBackupOpsAsync(ct),
        (_, ct) => RunBackupOpsAsync(ct),
        (_, ct) => ReadHealthReportOpsAsync(ct),
        (_, req, ct) => RunHealthReportOpsAsync(req, ct),
        (_, ct) => ReadDeployOpsAsync(ct),
        (_, req, ct) => UploadDeployOpsAsync(req, ct),
        (_, req, ct) => UrlDeployOpsAsync(req, ct),
        (_, ct) => RollbackDeployOpsAsync(ct),
        (_, ct) => RestartHostOpsAsync(ct),
        (_, ct) => ReadToolsOpsAsync(ct),
        (_, ct) => ReadDashboardOpsAsync(ct),
        (_, ct) => ReadParticipationOpsAsync(ct),
        (_, ct) => ReadLocalOpsAsync(ct),
        (_, req, ct) => InjectLocalOpsAsync(req, ct),
        (_, req, ct) => ReadQqLoginOpsAsync(req, ct),
        (_, ct) => ReadAgentStatusOpsAsync(ct),
        (_, ct) => ReadStickersOpsAsync(ct),
        (_, ct) => CurateStickersOpsAsync(ct),
        (_, ct) => ListConversationsOpsAsync(ct),
        (_, req, ct) => ActionConversationOpsAsync(req, ct));

    private ZbaOpsDependencies RequireOps()
        => _ops ?? throw new ZbaBackendException(503, "ops_unavailable", "运维组件未初始化。");

    private JsonObject BuildOpsFacts()
        => PanelStatusFacts.Build(_backups, _ops?.HostFacts, () => AppDatabase.FilePath, _now());

    private ValueTask<JsonObject> ReadBackupOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _now();
        var status = PanelStatusFacts.BuildBackupComponent(_backups, now);
        return ValueTask.FromResult(new JsonObject
        {
            ["ok"] = _backups is not null,
            ["lastSuccessAt"] = _backups?.LastSuccessAt?.ToString("O"),
            ["lastError"] = _backups?.LastError,
            ["state"] = status?.State,
            ["stale"] = status is { Available: false },
            ["retained"] = DatabaseBackupService.MaxRetained,
            ["ops"] = BuildOpsFacts(),
        });
    }

    private async ValueTask<JsonObject> RunBackupOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_backups is null)
            throw new ZbaBackendException(503, "backup_unavailable", "热备服务未初始化。");

        var (ok, path, error) = await _backups.RunNowAsync(force: true).ConfigureAwait(false);
        if (!ok)
            throw new ZbaBackendException(502, "backup_failed", error ?? "热备失败。");

        return new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["error"] = error,
            ["lastSuccessAt"] = _backups.LastSuccessAt?.ToString("O"),
            ["retained"] = DatabaseBackupService.MaxRetained,
        };
    }

    private ValueTask<JsonObject> ReadHealthReportOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var s = _box.Current;
        var reports = _ops?.HealthReports;
        var (hour, minute) = AppSettings.ParseHealthReportClock(s.HealthReportTime);
        return ValueTask.FromResult(new JsonObject
        {
            ["enabled"] = s.HealthReportEnabled,
            ["time"] = $"{hour:00}:{minute:00}",
            ["targets"] = s.HealthReportTargets ?? string.Empty,
            ["targetList"] = new JsonArray(HealthReportService.ParseTargets(s.HealthReportTargets)
                .Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
            ["nextRunAt"] = reports?.NextRunAt?.ToString("O"),
            ["lastSentAt"] = reports?.LastSentAt?.ToString("O"),
            ["lastError"] = reports?.LastError,
            ["sentCount"] = reports?.SentCount ?? 0,
            ["serverTime"] = HealthReportService.NowBeijing().ToString("O"),
            ["ops"] = BuildOpsFacts(),
        });
    }

    private async ValueTask<JsonObject> RunHealthReportOpsAsync(ZbaOpsHealthReportRunRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reports = _ops?.HealthReports
            ?? throw new ZbaBackendException(503, "health_report_unavailable", "健康日报服务未初始化。");
        var mode = (req.Mode ?? "send").Trim().ToLowerInvariant();
        if (mode == "preview")
        {
            var preview = await reports.PreviewAsync().ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["mode"] = "preview", ["text"] = preview };
        }

        var (ok, text, error) = await reports.SendNowAsync("面板手动").ConfigureAwait(false);
        if (!ok)
            throw new ZbaBackendException(502, "health_report_send_failed", error ?? "健康日报发送失败。");

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "send",
            ["text"] = text,
            ["error"] = error,
            ["targets"] = new JsonArray(HealthReportService.ParseTargets(_box.Current.HealthReportTargets)
                .Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
        };
    }

    private async ValueTask<JsonObject> ReadDeployOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = _ops?.DeployHost
            ?? throw new ZbaBackendException(503, "deploy_unavailable", "部署服务未初始化。");
        return await host.GetDeployStatusAsync().ConfigureAwait(false);
    }

    private async ValueTask<JsonObject> UploadDeployOpsAsync(ZbaOpsDeployUploadRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = _ops?.DeployHost
            ?? throw new ZbaBackendException(503, "deploy_unavailable", "部署服务未初始化。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(req.ArchiveBase64); }
        catch (FormatException) { throw new ZbaBackendException(400, "deploy_invalid_base64", "产物 base64 格式无效。"); }
        var (status, code, payload) = await host.DeployUploadBytesAsync(bytes).ConfigureAwait(false);
        if (status != 200)
            throw new ZbaBackendException(status, code, payload["error"]?.ToString() ?? code);
        return payload;
    }

    private async ValueTask<JsonObject> UrlDeployOpsAsync(ZbaOpsDeployUrlRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = _ops?.DeployHost
            ?? throw new ZbaBackendException(503, "deploy_unavailable", "部署服务未初始化。");
        var (status, code, payload) = await host.DeployFromUrlAsync(req.Url).ConfigureAwait(false);
        if (status != 200)
            throw new ZbaBackendException(status, code, payload["error"]?.ToString() ?? code);
        return payload;
    }

    private async ValueTask<JsonObject> RollbackDeployOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = _ops?.DeployHost
            ?? throw new ZbaBackendException(503, "deploy_unavailable", "部署服务未初始化。");
        var (status, code, payload) = await host.DeployRollbackAsync().ConfigureAwait(false);
        if (status != 200)
            throw new ZbaBackendException(status, code, payload["error"]?.ToString() ?? code);
        return payload;
    }

    private ValueTask<JsonObject> RestartHostOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var onRestart = _ops?.OnRestart;
        if (onRestart is null)
            return ValueTask.FromResult(new JsonObject { ["ok"] = true, ["restarting"] = false, ["note"] = "当前进程不支持重启" });

        _ = Task.Run(async () =>
        {
            await Task.Delay(800);
            try { onRestart(); }
            catch (Exception ex) { FileLog.Write("Web", "重启回调抛异常：" + ex.Message); }
        });
        return ValueTask.FromResult(new JsonObject { ["ok"] = true, ["restarting"] = true });
    }

    private ChatCapabilitySet CurrentChatPolicy()
    {
        var s = _box.Current;
        var catalog = (_plugins as PluginManager)?.GetToolCatalog();
        return ChatCapabilitySet.FromSwitches(
            enableWebSearch: s.EnableWebSearch,
            enableMusic: s.EnableMusic,
            enableVoice: s.EnableVoice,
            enableStickers: s.EnableStickers,
            enablePoke: s.EnablePoke,
            scenario: s.ScenarioPreset,
            approvalsEnabled: s.EnableApprovals,
            questionsEnabled: s.EnableQuestions,
            catalog: catalog,
            enableDocuments: catalog?.FindBinding("doc.read") is { IsReady: true },
            enableDigest: catalog?.FindBinding("chat.digest") is { IsReady: true },
            enableKnowledge: catalog?.FindBinding("kb.search") is { IsReady: true },
            enableScheduler: catalog?.FindBinding("reminder.list") is { IsReady: true },
            enablePersonalTodo: catalog?.FindBinding("todo.list") is { IsReady: true });
    }

    private ValueTask<JsonObject> ReadToolsOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var chatPolicy = CurrentChatPolicy();
        var directory = ToolDirectory.FromCatalog(chatPolicy.Catalog);
        var tools = new JsonArray();
        foreach (var spec in directory.Specs)
        {
            var chatFamily = directory.Chat.Any(tool => tool.Id == spec.Id);
            tools.Add(new JsonObject
            {
                ["id"] = spec.Id,
                ["category"] = spec.Category.ToString(),
                ["readOnly"] = spec.ReadOnly,
                ["executor"] = spec.Executor,
                ["origin"] = spec.Origin.ToString(),
                ["providerId"] = chatPolicy.Catalog.FindBinding(spec.Id)?.ProviderId,
                ["defaultPolicy"] = spec.Default.ToString(),
                ["summary"] = spec.Summary,
                ["parameters"] = spec.Parameters,
                ["exception"] = spec.Exception,
                ["highRisk"] = ToolDescriptor.AlwaysDenied(spec.Category),
                ["allowlisted"] = chatFamily ? chatPolicy.Policy.AllowedTools.Contains(spec.Id) : null,
                ["needsApproval"] = chatFamily ? chatPolicy.Policy.RequiresApproval(spec) : null,
            });
        }

        var executors = new JsonArray();
        foreach (var executor in directory.Executors.All.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            executors.Add(new JsonObject
            {
                ["id"] = executor.Id,
                ["implementation"] = executor.Implementation,
                ["legacyPath"] = executor.LegacyPath,
                ["tools"] = directory.Specs.Count(x => x.Executor == executor.Id),
            });
        }

        return ValueTask.FromResult(new JsonObject
        {
            ["count"] = directory.Specs.Count,
            ["chatCount"] = directory.Chat.Count,
            ["qqCount"] = directory.Qq.Count,
            ["serverCount"] = directory.Server.Count,
            ["healthy"] = directory.IsHealthy,
            ["duplicateIds"] = ToJsonArray(directory.DuplicateIds),
            ["missingExecutors"] = ToJsonArray(directory.MissingExecutors),
            ["unusedExecutors"] = ToJsonArray(directory.UnusedExecutors),
            ["missingExceptions"] = ToJsonArray(directory.MissingExceptions),
            ["executors"] = executors,
            ["sessionPolicy"] = BuildSessionPolicyPayload(chatPolicy),
            ["tools"] = tools,
            ["inventory"] = BuildInventoryPayload(directory),
        });
    }

    private JsonObject BuildInventoryPayload(ToolDirectory directory)
    {
        var inventory = ToolInventory.Create(directory, _ops?.Mcp?.Tools);
        var entries = new JsonArray();
        foreach (var spec in inventory.Entries)
        {
            entries.Add(new JsonObject
            {
                ["id"] = spec.Id,
                ["origin"] = spec.Origin.ToString(),
                ["category"] = spec.Category.ToString(),
                ["summary"] = spec.Summary,
            });
        }

        return new JsonObject
        {
            ["builtin"] = inventory.BuiltinCount,
            ["host"] = inventory.HostCount,
            ["plugin"] = inventory.PluginCount,
            ["mcp"] = inventory.McpCount,
            ["total"] = inventory.Count,
            ["duplicates"] = ToJsonArray(inventory.Duplicates),
            ["mcpTools"] = ToJsonArray(inventory.McpSpecs.Select(s => s.Id).ToArray()),
            ["entries"] = entries,
        };
    }

    private JsonObject BuildSessionPolicyPayload(ChatCapabilitySet chatPolicy)
    {
        var policies = _ops?.SessionPolicies;
        if (policies is null) return new JsonObject { ["available"] = false };
        var stamps = policies.Snapshot();
        return new JsonObject
        {
            ["available"] = true,
            ["sessions"] = stamps.Count,
            ["rebuilt"] = policies.RebuiltCount,
            ["stale"] = policies.StaleCount(chatPolicy.PolicyFingerprint),
            ["official"] = stamps.Count(s => Channels.IsOfficial(s.Channel)),
            ["private"] = stamps.Count(s => !Channels.IsOfficial(s.Channel)),
        };
    }

    private ValueTask<JsonObject> ReadDashboardOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ops = RequireOps();
        var s = _box.Current;
        var now = _now();
        var chatPolicy = CurrentChatPolicy();
        var directory = ToolDirectory.FromCatalog(chatPolicy.Catalog);
        long? usedBytes = null;
        try { usedBytes = Process.GetCurrentProcess().WorkingSet64; } catch { }

        return ValueTask.FromResult(new JsonObject
        {
            ["uptimeSeconds"] = (int)(now - _startedAt).TotalSeconds,
            ["aiMode"] = s.AiModeEnabled,
            ["neteaseCookieSet"] = !string.IsNullOrWhiteSpace(s.NeteaseCookie),
            ["onebot"] = ops.PlatformRegistry?.Adapters.Any(a => PlatformId.Normalize(a.Context.PlatformId) == PlatformId.QqPrivate && a.IsConnected) ?? false,
            ["accountOnline"] = ops.Scheduler?.AccountOnline,
            ["conversations"] = ops.Registry.Snapshot().Count,
            ["inFlight"] = ops.Reply?.InFlightReplies ?? 0,
            ["queued"] = ops.Reply?.QueuedReplies ?? 0,
            ["latencyMs"] = ops.Reply?.LastGenerationMilliseconds ?? 0,
            ["mood"] = ops.Mood?.CurrentText(now) ?? string.Empty,
            ["moodSummary"] = ops.Mood?.Describe(now) ?? string.Empty,
            ["memory"] = new JsonObject
            {
                ["usedBytes"] = usedBytes,
                ["limitBytes"] = ops.HostFacts?.MemoryLimitBytes(),
            },
            ["load"] = ops.HostFacts?.LoadAverage(),
            ["tools"] = new JsonObject
            {
                ["total"] = directory.Specs.Count,
                ["chat"] = directory.Chat.Count,
                ["qq"] = directory.Qq.Count,
                ["server"] = directory.Server.Count,
                ["highRisk"] = directory.Specs.Count(x => ToolDescriptor.AlwaysDenied(x.Category)),
                ["needApproval"] = directory.Chat.Count(x => chatPolicy.Policy.RequiresApproval(x)),
                ["executors"] = directory.Executors.Count,
                ["healthy"] = directory.IsHealthy,
            },
            ["sessionPolicy"] = ops.SessionPolicies is null
                ? new JsonObject { ["available"] = false }
                : new JsonObject
                {
                    ["available"] = true,
                    ["sessions"] = ops.SessionPolicies.Count,
                    ["stale"] = ops.SessionPolicies.StaleCount(chatPolicy.PolicyFingerprint),
                    ["rebuilt"] = ops.SessionPolicies.RebuiltCount,
                },
            ["traces"] = _traces is null
                ? new JsonObject { ["available"] = false }
                : new JsonObject
                {
                    ["available"] = true,
                    ["recent"] = _traces.DoneCount,
                    ["active"] = _traces.ActiveCount,
                    ["capacity"] = TurnTraceStore.Capacity,
                    ["cachedPromptTokens"] = _traces.CachedPromptTokensTotal,
                    ["cacheWriteTokens"] = _traces.CacheWriteTokensTotal,
                    ["cacheUnknownTurns"] = _traces.CacheUnknownTurnsTotal,
                },
            ["plugins"] = new JsonObject
            {
                ["total"] = _plugins?.GetAll().Count ?? 0,
                ["enabled"] = _plugins?.GetAll().Count(p => p.IsEnabled) ?? 0,
            },
        });
    }

    private ValueTask<JsonObject> ReadParticipationOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var participation = _ops?.Participation
            ?? throw new ZbaBackendException(503, "participation_unavailable", "参与观测服务不可用。");
        var (policy, rows) = participation.Snapshot();
        return ValueTask.FromResult(new JsonObject
        {
            ["policy"] = policy,
            ["gating"] = "off（只观测：状态机不改“发不发”的判定）",
            ["tracked"] = rows.Count,
            ["sessions"] = new JsonArray(rows.Select(row => (JsonNode)new JsonObject
            {
                ["key"] = _dto.Mask(row.Key),
                ["state"] = row.State,
                ["reason"] = row.Reason,
                ["counters"] = row.Counters,
                ["lastTransition"] = row.Age,
            }).ToArray()),
        });
    }

    private ValueTask<JsonObject> ReadLocalOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var s = _box.Current;
        var switches = PlatformSwitchSettings.Read(s, PlatformId.Local, AccountScope.Legacy);
        var local = _ops?.PlatformRegistry?.GetCapability<ILocalPlatformIngress>();
        var enabled = switches.Enabled && !string.IsNullOrWhiteSpace(s.LocalChannelIds) && local is not null;
        var outbox = new JsonArray();
        if (local is not null)
        {
            foreach (var item in local.ReadOutbox(20))
            {
                outbox.Add(new JsonObject
                {
                    ["id"] = item.MessageId,
                    ["key"] = _dto.Mask(item.SourceKey),
                    ["length"] = item.TextLength,
                    ["sentAt"] = item.SentAt.ToUnixTimeMilliseconds(),
                });
            }
        }

        return ValueTask.FromResult(new JsonObject
        {
            ["available"] = local is not null,
            ["enabled"] = enabled,
            ["tokenConfigured"] = true,
            ["canInject"] = enabled,
            ["outbox"] = outbox,
        });
    }

    private ValueTask<JsonObject> InjectLocalOpsAsync(ZbaOpsLocalInjectRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var s = _box.Current;
        var local = _ops?.PlatformRegistry?.GetCapability<ILocalPlatformIngress>();
        if (!PlatformSwitchSettings.Read(s, PlatformId.Local, AccountScope.Legacy).Enabled
            || string.IsNullOrWhiteSpace(s.LocalChannelIds) || local is null)
        {
            throw new ZbaBackendException(403, "local_channel_disabled", "本地通道已停用、名单为空或尚未加载。");
        }

        var text = (req.Text ?? string.Empty).Trim();
        if (text.Length == 0)
            throw new ZbaBackendException(400, "bad_request", "缺 text（非空）");

        var injected = local!.InjectText(req.IsGroup, req.Id, (req.Sender ?? string.Empty).Trim(), text, req.Mentioned, req.ReplyTo);
        if (!injected.Accepted)
            throw new ZbaBackendException(400, "bad_id", $"id 必须是 1..{Channels.LocalIdMax}");

        return ValueTask.FromResult(new JsonObject
        {
            ["accepted"] = true,
            ["key"] = _dto.Mask(injected.Key),
            ["messageId"] = injected.MessageId,
        });
    }

    private async ValueTask<JsonObject> ReadQqLoginOpsAsync(ZbaOpsQqLoginRequest req, CancellationToken ct)
    {
        var loginQr = _ops?.LoginQr
            ?? throw new ZbaBackendException(503, "qqlogin_unavailable", "扫码服务未初始化。");
        var snapshot = await loginQr.SnapshotAsync(req.Refresh, ct).ConfigureAwait(false);
        var svg = req.IncludeSvg && snapshot.Ok ? loginQr.Svg() : null;
        return new JsonObject
        {
            ["ok"] = snapshot.Ok,
            ["configured"] = snapshot.Configured,
            ["url"] = snapshot.Url,
            ["ageSeconds"] = snapshot.AgeSeconds,
            ["key"] = snapshot.Key,
            ["refreshAfterSeconds"] = Math.Max(5, 100 - snapshot.AgeSeconds),
            ["stale"] = snapshot.Ok && snapshot.AgeSeconds > 180,
            ["error"] = snapshot.Error,
            ["svg"] = svg,
        };
    }

    private ValueTask<JsonObject> ReadAgentStatusOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var s = _box.Current;
        return ValueTask.FromResult(new JsonObject
        {
            ["enabled"] = s.EnableAgentBridge,
            ["prefix"] = s.AgentPrefix,
            ["allowedUsers"] = s.AgentAllowedUsers,
            ["serverAgent"] = s.EnableServerAgent,
            ["target"] = "server",
            ["serverBaseUrl"] = s.AgentServerBaseUrl,
            ["serverModel"] = s.AgentServerModel,
            ["reasoningEffort"] = s.AgentReasoningEffort,
            ["reasoningLevels"] = s.AgentReasoningLevels,
            ["serverKeepContext"] = s.AgentServerKeepContext,
            ["naturalAgent"] = s.EnableNaturalAgent,
            ["serverTools"] = s.AgentServerTools,
            ["serverDocker"] = s.AgentServerDocker,
            ["serverDockerAvailable"] = DockerAvailability.IsAvailable,
            ["serverWorkdir"] = s.AgentServerWorkDir,
            ["serverKeyConfigured"] = !string.IsNullOrWhiteSpace(s.AgentServerApiKey),
            ["serverKeySource"] = !string.IsNullOrWhiteSpace(s.AgentServerApiKeyOverride)
                ? "panel" : (string.IsNullOrWhiteSpace(s.AgentServerApiKey) ? "none" : "env"),
            ["mode"] = "server-only",
        });
    }

    private bool AreStickersOperable(StickerService stickers)
    {
        var s = _box.Current;
        if (!s.EnableStickers || s.StickerLibraryMax <= 0) return false;
        if (_plugins is not null && !new PluginGate(_plugins).Allows(PluginGate.StickersCapability)) return false;
        return stickers.CanOperate;
    }

    private ValueTask<JsonObject> ReadStickersOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stickers = _ops?.Stickers
            ?? throw new ZbaBackendException(503, "stickers_unavailable", "表情包服务未初始化。");
        var s = _box.Current;
        return ValueTask.FromResult(new JsonObject
        {
            ["enabled"] = AreStickersOperable(stickers),
            ["max"] = s.StickerLibraryMax,
            ["candidates"] = s.StickerCandidates,
            ["curateIntervalSeconds"] = s.StickerCurateIntervalSeconds,
            ["count"] = stickers.Store.Count,
            ["described"] = stickers.Store.DescribedCount,
            ["pendingDescribe"] = stickers.PendingDescribe,
            ["describeDone"] = stickers.DescribeDone,
        });
    }

    private ValueTask<JsonObject> CurateStickersOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ops = RequireOps();
        var stickers = ops.Stickers
            ?? throw new ZbaBackendException(503, "stickers_unavailable", "表情包服务未初始化。");
        if (!AreStickersOperable(stickers))
            throw new ZbaBackendException(409, "stickers_disabled", "表情包功能已停用，未执行巡检。");
        if (ops.Background is null)
            throw new ZbaBackendException(503, "background_queue_unavailable", "后台队列未接线，未启动表情包操作。");

        var dedupKey = "panel-sticker-curate";
        var jobId = dedupKey + ":" + Guid.NewGuid().ToString("N");
        var queued = ops.Background.TryEnqueue(jobId, dedupKey, async innerCt =>
        {
            var summary = await stickers.CurateAsync(force: true, innerCt).ConfigureAwait(false);
            FileLog.Write("Sticker", summary);
        });
        if (!queued)
            throw new ZbaBackendException(409, "sticker_curate_busy", "同一操作已在执行或后台队列已满。");

        return ValueTask.FromResult(new JsonObject { ["ok"] = true, ["started"] = true });
    }

    private ValueTask<JsonObject> ListConversationsOpsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var registry = RequireOps().Registry;
        var items = new JsonArray();
        foreach (var c in registry.Snapshot())
        {
            var (isGroup, id) = c.Target;
            items.Add(new JsonObject
            {
                ["key"] = c.SourceKey,
                ["kind"] = isGroup ? "Group" : "Private",
                ["channel"] = c.Channel,
                ["name"] = MaskingRules.ChatLabel(_box.Current.AgentMaskSensitive, c),
                ["nameRaw"] = c.Name,
                ["id"] = id,
                ["unread"] = c.Unread,
                ["thinking"] = c.Thinking,
                ["messageCount"] = c.MessageCount,
                ["lastTime"] = c.LastTime.ToUnixTimeMilliseconds(),
            });
        }

        return ValueTask.FromResult(new JsonObject { ["conversations"] = items });
    }

    private async ValueTask<JsonObject> ActionConversationOpsAsync(ZbaOpsConversationActionRequest req, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ops = RequireOps();
        var key = (req.Key ?? string.Empty).Trim();
        var action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0)
            throw new ZbaBackendException(400, "invalid_key", "缺少会话 key。");

        switch (action)
        {
            case "rename":
                if (!ops.Registry.Rename(key, req.Name ?? string.Empty))
                    throw new ZbaBackendException(400, "rename_failed", "名称不能为空或会话不存在。");
                return new JsonObject { ["ok"] = true };
            case "clear":
                if (!ops.Registry.ClearMessages(key))
                    throw new ZbaBackendException(404, "not_found", "会话不存在。");
                return new JsonObject { ["ok"] = true };
            case "delete":
                if (ops.Registry.Delete(key) is null)
                    throw new ZbaBackendException(404, "not_found", "会话不存在。");
                return new JsonObject { ["ok"] = true };
            case "read":
                ops.Registry.MarkRead(key);
                return new JsonObject { ["ok"] = true };
            case "send":
                if (ops.SendAsBot is null)
                    throw new ZbaBackendException(503, "send_unavailable", "发送通道未就绪。");
                var ok = await ops.SendAsBot(key, req.Text ?? string.Empty).ConfigureAwait(false);
                if (!ok)
                    throw new ZbaBackendException(400, "send_failed", "发送失败或会话未在白名单。");
                return new JsonObject { ["ok"] = true };
            default:
                throw new ZbaBackendException(400, "invalid_action", "仅支持 rename/clear/delete/read/send。");
        }
    }

    private static JsonArray ToJsonArray(IReadOnlyList<string> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add(item);
        return array;
    }
}
