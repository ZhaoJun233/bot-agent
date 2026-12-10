using BotAgent.TestFixtures;
using BotAgent.Adapters.Net;
using BotAgent.Adapters.Persistence;
using BotAgent.Adapters.Time;
using BotAgent.Adapters.Platforms;
using BotAgent.Adapters.Platforms.Feishu;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Ops;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.Ops;
using BotAgent.Services.Platforms;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BotAgent.ProductionSpecProbe;

public static class Program
{
    public static int Main(string[] args)
    {
        if (TokenUsageRecoveryChecks.TryRunChild(args) is int recoveryResult) return recoveryResult;
        if (TokenUsagePersistenceChecks.TryRunChild(args) is int childResult) return childResult;
        ClockBindings.InitializePlatforms();
        var root = Path.Combine(Path.GetTempPath(), "botagent-production-spec-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("BOTAGENT_DATA_DIR", root);

        try
        {
            if (args is ["--snapshot-publication"])
            {
                SnapshotPublicationChecks.RunAsync(root, Check).GetAwaiter().GetResult();
                Console.WriteLine($"通过 {_passed}，失败 0");
                return 0;
            }
            AppDatabase.Initialize();
            if (args is ["--package-transactions"])
            {
                PackageTransactionChecks.Run(Check);
                OperationRecoveryChecks.Run(Check);
                Console.WriteLine($"通过 {_passed}，失败 0");
                return 0;
            }
            SettingsExistenceTests();
            SnapshotPublicationChecks.RunAsync(root, Check).GetAwaiter().GetResult();
            OfficialSecretReloadTests();
            AuditChainTests();
            TraceArchiveTests();
            OnlineBackupTests(root);
            LogRotationTests(root);
            BackupSingleFlightTests();
            MultiTenantIsolationTests(root);
            QuotaManagementTests();
            PackageTransactionChecks.RunIsolated(Check);
            TokenUsagePersistenceChecks.Run(Check);
            TokenUsageRecoveryChecks.Run(Check);
            MultiPlatformBotAgentTests(root);
            AgentTaskLedgerTests();
            DockerCapabilityTests();
            Console.WriteLine($"通过 {_passed}，失败 0");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("失败 1：" + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
                // 测试目录清理失败不应覆盖真正的断言结果。
            }
        }
    }

    /// <summary>
    /// docker 能力的可用性判定与工具白名单（#131 方案 B）。
    ///
    /// 背景：compose 默认不挂载 docker socket，所以「面板允许 Docker」打开后工具表里仍有 docker、
    /// 提示词还诱导模型去用，每次调用都注定失败。修法是开关之外再加一道事实检查：
    ///   • <see cref="DockerAvailability.Detect" /> 是纯函数，这里直接测三种输入；
    ///   • <see cref="ServerAgentRunner.ResolveAllowedTools" /> 必须两把锁同时开才保留 docker。
    /// 不碰真实文件系统与 docker（CI / 开发机环境不同）。
    /// </summary>
    private static void DockerCapabilityTests()
    {
        Check(!DockerAvailability.Detect(null, isWindows: false, _ => false),
            "没有 DOCKER_HOST 且 socket 不存在时判定为不可用");
        Check(DockerAvailability.Detect("unix:///var/run/docker.sock", isWindows: false, _ => false),
            "显式 DOCKER_HOST 即视为可用（部署方声明了 docker 在哪）");
        Check(DockerAvailability.Detect(null, isWindows: false, path => path == DockerAvailability.DefaultUnixSocket),
            "Unix 上探测的是 /var/run/docker.sock");
        Check(DockerAvailability.Detect(null, isWindows: true, path => path == DockerAvailability.DefaultWindowsPipe),
            "Windows 上探测的是命名管道 docker_engine");

        var open = new AppSettings { AgentServerTools = "bash,read,docker", AgentServerDocker = true };
        Check(!ServerAgentRunner.ResolveAllowedTools(open, dockerAvailable: false).Contains("docker")
              && ServerAgentRunner.ResolveAllowedTools(open, dockerAvailable: true).Contains("docker"),
            "开关打开时，docker 只在容器里真有 docker 时才进工具表");

        var closed = new AppSettings { AgentServerTools = "bash,read,docker", AgentServerDocker = false };
        Check(!ServerAgentRunner.ResolveAllowedTools(closed, dockerAvailable: true).Contains("docker"),
            "开关关着时，有 docker 也不进工具表（第二把锁）");
    }

    private static void SettingsExistenceTests()
    {
        var settings = new SettingsStore();
        Check(!settings.HasStoredSettings(), "没有配置行时使用首次部署的环境种子");

        // 空 JSON 值也是一条真实配置行，存在性不应依赖 JSON 内容。
        AppDatabase.Write(conn => AppDatabase.Exec(conn,
            "INSERT INTO settings(id, json, updated_unix) VALUES(1, '', 0)"));
        Check(settings.HasStoredSettings(), "空 JSON 值仍被视为已保存配置");

        settings.Save(new AppSettings());
        Check(settings.HasStoredSettings(), "正常保存后仍能检测已有配置");
    }
    private static void OfficialSecretReloadTests()
    {
        const string variable = "BOTAGENT_OFFICIAL_APP_SECRET";
        var previous = Environment.GetEnvironmentVariable(variable);
        var store = new SettingsStore();
        var saved = store.Load();
        try
        {
            store.Save(new AppSettings { OfficialEnabled = true, OfficialAppId = "10001" });
            Environment.SetEnvironmentVariable(variable, "synthetic-official-secret");
            var loaded = BotConfig.Load();
            Check(loaded.OfficialAppSecret == "synthetic-official-secret",
                "Official secret loads from environment after settings have been saved");
            Check(string.IsNullOrEmpty(store.Load().OfficialAppSecret),
                "Official secret is excluded from persisted settings");
            Environment.SetEnvironmentVariable(variable, "synthetic-rotated-secret");
            Check(BotConfig.Load().OfficialAppSecret == "synthetic-rotated-secret",
                "Official secret rotation takes effect on subsequent loads");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            store.Save(saved);
        }
    }

    private static void AuditChainTests()
    {
        var audit = new AuditLogStore();
        audit.Append(new AuditEvent("config_change", "synthetic-panel", "synthetic:tenant-a",
            "{\"result\":\"applied\",\"fieldCount\":1}", "2.1"));
        audit.Append(new AuditEvent("secret_rotate", "synthetic-panel", "synthetic:tenant-a",
            "{\"result\":\"rotated\",\"resource\":\"model_api_key\"}", "2.1"));
        audit.Append(new AuditEvent("approval_decision", "synthetic-owner", "synthetic:tenant-a",
            "{\"requestId\":\"REQ-1\",\"action\":\"approve\"}", "2.1"));
        audit.Append(new AuditEvent("gate_block", "synthetic-agent", "synthetic:tenant-a",
            "{\"result\":\"blocked\",\"reason\":\"not_allowlisted\"}", "2.1"));
        audit.Append(new AuditEvent("dlp_block", "synthetic-sender", "synthetic:tenant-a",
            "{\"result\":\"blocked\",\"reason\":\"credential_shape\"}", "2.1"));

        var valid = audit.Verify();
        Check(valid.Valid && valid.CheckedCount == 5, "审计链五类核心事件追加后可完整校验");

        // 验证设置保存与审计记录处于同一事务
        var settings = new SettingsStore();
        var initialSettings = new AppSettings { GroupInterjectionProbability = 42 };
        var auditTxEvent = new AuditEvent("config_change", "synthetic-panel", "synthetic:tenant-a",
            "{\"result\":\"applied\",\"fieldCount\":1,\"field\":\"GroupInterjectionProbability\"}", "2.1");
        settings.Save(initialSettings, auditTxEvent, audit);
        var loaded = settings.Load();
        Check(loaded.GroupInterjectionProbability == 42, "配置写入生效");
        var afterTxVerify = audit.Verify();
        Check(afterTxVerify.Valid && afterTxVerify.CheckedCount == 6, "设置与审计同事务落盘后校验完整");

        AppDatabase.Write(conn => AppDatabase.Exec(conn,
            "UPDATE security_audit_log SET action_detail = $detail WHERE id = 2",
            ("$detail", "{\"result\":\"tampered\"}")));
        var broken = audit.Verify();
        Check(!broken.Valid && broken.BreakpointId == 2 && broken.ErrorType == "curr_hash_mismatch",
            "审计链能报告被篡改的断点");
    }

    private static void TraceArchiveTests()
    {
        var usageJson = "{\"usage\":{\"prompt_tokens\":123,\"completion_tokens\":45}}";
        var parsedUsage = BotAgent.Domain.Model.ModelJson.ReadUsage(usageJson);
        Check(parsedUsage.PromptTokens == 123 && parsedUsage.CompletionTokens == 45,
            "从标准 JSON 中正确提取 token 计数");
        Check(BotAgent.Domain.Model.ModelJson.ReadUsage(string.Empty) == (0, 0),
            "空字符串或无效 JSON 返回安全默认 (0, 0)");

        var counters = new TurnTraceStore();
        counters.Begin("synthetic:tenant-a");
        counters.Begin("synthetic:tenant-b");
        Check(counters.StartedTotal == 2 && counters.ActiveCount == 2,
            "决策轮开始后 metrics 请求总量与活动数可观察");

        counters.RecordTokens("synthetic:tenant-a", 100, 40, fallbackHops: 1);
        var completedTrace = counters.Complete("synthetic:tenant-a", "done");
        Check(completedTrace is not null && completedTrace.PromptTokens == 100 && completedTrace.CompletionTokens == 40 && completedTrace.FallbackHops == 1,
            "完成轮次后 token 计数与故障转移跳数正确记录");
        Check(counters.PromptTokensTotal == 100 && counters.CompletionTokensTotal == 40,
            "进程内 token 累计指标可观察");

        // #98：缓存用量是三态（null = 上游没给，0 = 明确没命中）。几种上游形状都要读得出来，
        // 而且缺字段必须是「未知」—— 落成 0 会让「不支持/没透传」看起来像「一次都没命中」。
        var openAiCache = BotAgent.Domain.Model.ModelJson.ReadUsageDetail(
            "{\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":10,\"prompt_tokens_details\":{\"cached_tokens\":768}}}");
        Check(openAiCache.PromptTokens == 1000 && openAiCache.CachedPromptTokens == 768 && openAiCache.CacheWriteTokens is null,
            "OpenAI 形状的缓存命中量可读取，缺失的写入量记为未知");
        var deepSeekCache = BotAgent.Domain.Model.ModelJson.ReadUsageDetail(
            "{\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":10,\"prompt_cache_hit_tokens\":640}}");
        Check(deepSeekCache.CachedPromptTokens == 640,
            "DeepSeek 形状的 prompt_cache_hit_tokens 可读取");
        var anthropicCache = BotAgent.Domain.Model.ModelJson.ReadUsageDetail(
            "{\"usage\":{\"prompt_tokens\":500,\"completion_tokens\":20,\"cache_read_input_tokens\":400,\"cache_creation_input_tokens\":120}}");
        Check(anthropicCache.CachedPromptTokens == 400 && anthropicCache.CacheWriteTokens == 120,
            "Anthropic 形状的缓存读取与写入都可读取");
        var noCacheUsage = BotAgent.Domain.Model.ModelJson.ReadUsageDetail(usageJson);
        Check(noCacheUsage.CachedPromptTokens is null && noCacheUsage.CacheWriteTokens is null,
            "上游没给缓存字段时记为未知而不是 0");

        counters.Begin("synthetic:tenant-c");
        counters.RecordTokens("synthetic:tenant-c", 900, 30, cachedPromptTokens: 512, cacheWriteTokens: 64);
        var cachedTrace = counters.Complete("synthetic:tenant-c", "done");
        Check(cachedTrace is not null && cachedTrace.CachedPromptTokens == 512 && cachedTrace.CacheWriteTokens == 64 && !cachedTrace.CacheUsageUnknown,
            "缓存命中与写入量进入轨迹，且不标未知");
        Check(counters.CachedPromptTokensTotal == 512 && counters.CacheWriteTokensTotal == 64,
            "进程内缓存累计指标可观察");

        // 前面 tenant-a 那次没给缓存字段，所以未知轮数此时至少是 1；这里只比较增量，不钉死绝对值。
        var unknownBefore = counters.CacheUnknownTurnsTotal;
        counters.Begin("synthetic:tenant-d");
        counters.RecordTokens("synthetic:tenant-d", 700, 20);
        var unknownCacheTrace = counters.Complete("synthetic:tenant-d", "done");
        Check(unknownCacheTrace is not null && unknownCacheTrace.CachedPromptTokens is null && unknownCacheTrace.CacheUsageUnknown
            && counters.CachedPromptTokensTotal == 512 && counters.CacheUnknownTurnsTotal == unknownBefore + 1,
            "没报缓存统计的轮次记为未知，不累加进命中总量");

        var trace = new TurnTrace(
            "synthetic-trace-1",
            "synthetic:tenant-a",
            DateTimeOffset.UtcNow,
            "timeout",
            5001,
            new[]
            {
                new TurnNode(TurnNodeKind.Model, "timeout", 5001, ReasonCode: "upstream_timeout")
            });

        var archive = new TraceArchiveStore();
        archive.Append(trace);
        var first = archive.Snapshot();
        Check(first.Count == 1 && first.Durations.SequenceEqual(new[] { 5001 }),
            "慢轨迹写入后 /metrics 形状可查询");

        var restartedView = new TraceArchiveStore().Snapshot();
        Check(restartedView.Count == 1 && restartedView.Durations.SequenceEqual(new[] { 5001 }),
            "重新构造归档适配器后仍能读取 SQLite 数据");

        Check(first.PromptTokens == 0 && first.CompletionTokens == 0,
            "无 token 计数时输出安全默认值 0");

        var traceWithTokens = new TurnTrace(
            "synthetic-trace-2",
            "synthetic:tenant-b",
            DateTimeOffset.UtcNow,
            "fallback",
            120,
            new[]
            {
                new TurnNode(TurnNodeKind.Model, "fallback", 120, ReasonCode: "provider_retry")
            },
            PromptTokens: 250,
            CompletionTokens: 80,
            FallbackHops: 1);

        archive.Append(traceWithTokens);
        var second = archive.Snapshot();
        Check(second.Count == 2 && second.PromptTokens == 250 && second.CompletionTokens == 80,
            "带 token 轨迹写入后累计用量可查询");

        var restartedTokensView = new TraceArchiveStore().Snapshot();
        Check(restartedTokensView.Count == 2 && restartedTokensView.PromptTokens == 250 && restartedTokensView.CompletionTokens == 80,
            "重新构造归档适配器后仍能读取持久化 Token 统计");

        // #135：缓存用量三态落在 trace_archive 上 —— 有字段的、没给的、v13 之前的旧行都对。
        var archivedCachedTrace = new TurnTrace(
            "synthetic-trace-3",
            "synthetic:tenant-c",
            DateTimeOffset.UtcNow,
            "slow",
            3100,
            new[]
            {
                new TurnNode(TurnNodeKind.Model, "ok", 3100, ReasonCode: "slow_turn")
            },
            PromptTokens: 900,
            CompletionTokens: 30,
            CachedPromptTokens: 512,
            CacheWriteTokens: 64);

        archive.Append(archivedCachedTrace);
        var cachedView = archive.Snapshot();
        Check(cachedView.CachedPromptTokens == 512 && cachedView.CacheWriteTokens == 64,
            "归档带上缓存命中与写入量（#135）");

        var uncachedTrace = new TurnTrace(
            "synthetic-trace-4",
            "synthetic:tenant-c",
            DateTimeOffset.UtcNow,
            "slow",
            2200,
            new[]
            {
                new TurnNode(TurnNodeKind.Model, "ok", 2200, ReasonCode: "slow_turn")
            },
            PromptTokens: 400,
            CompletionTokens: 10);

        archive.Append(uncachedTrace);
        var unknownView = archive.Snapshot();
        Check(unknownView.CachedPromptTokens == 512 && unknownView.CacheUnknownTurns >= 2,
            "上游没给缓存字段的轮次记未知，不并进命中量");

        // 直接写一行 v12 形状的旧轨迹（三列走默认值）：读出来必须是"未知"，不能当成 0。
        AppDatabase.Write(conn => AppDatabase.Exec(conn, """
            INSERT INTO trace_archive
              (trace_id, tenant_id, status_code, reason_code, total_ms, stage_timings_json,
               prompt_tokens, completion_tokens, fallback_hops)
            VALUES ('synthetic-trace-legacy', 'synthetic:tenant-d', 504, 'slow_turn', 4000, '[]', 100, 0, 0);
            """));
        var legacyView = archive.Snapshot();
        Check(legacyView.CachedPromptTokens == 512 && legacyView.CacheUnknownTurns >= 3,
            "v13 之前的旧行按未知计，不当成 0 命中");

        var archiveColumns = AppDatabase.Query("PRAGMA table_info(trace_archive);", r => r.GetString(1));
        Check(archiveColumns.Contains("cached_prompt_tokens") && archiveColumns.Contains("cache_write_tokens")
            && archiveColumns.Contains("cache_usage_unknown"),
            "trace_archive 有三列缓存用量（v13）");

        var circuitSnapshot = new CircuitStatusSnapshot("model", "primary", "closed");
        Check(circuitSnapshot.Type == "model" && circuitSnapshot.Id == "primary" && circuitSnapshot.State == "closed",
            "熔断器快照结构规范且不泄露敏感凭据");
    }

    private static void OnlineBackupTests(string root)
    {
        var backupDir = Path.Combine(root, "backups");
        Directory.CreateDirectory(backupDir);
        var legacyBackup = Path.Combine(backupDir, "qqchat_daily_20200101_000000_000_legacy.db");
        File.WriteAllText(legacyBackup, "legacy");
        File.SetCreationTimeUtc(legacyBackup, BotAgent.Adapters.Time.Clock.UtcNow.UtcDateTime.AddDays(-30));
        var b1 = AppDatabase.VacuumIntoBackup(backupDir, maxRetained: 3);
        Check(File.Exists(b1), "初次热备生成物理文件");

        var b2 = AppDatabase.VacuumIntoBackup(backupDir, maxRetained: 3);
        var b3 = AppDatabase.VacuumIntoBackup(backupDir, maxRetained: 3);
        var b4 = AppDatabase.VacuumIntoBackup(backupDir, maxRetained: 3);

        var dir = new DirectoryInfo(backupDir);
        var backups = dir.GetFiles("botagent_daily_*.db");
        Check(backups.Length == 3 && !File.Exists(legacyBackup), "自动保留最近 3 份热备，超出自动清理（含遗留 qqchat_daily_*）");

        // 验证备份出的 SQLite 文件能够正常打开与查询
        var testConnString = $"Data Source={b4};Mode=ReadOnly;";
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(testConnString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM settings;";
        var count = Convert.ToInt32(cmd.ExecuteScalar());
        Check(count >= 1, "备份文件具备完整 SQLite 结构与数据一致性");

        // 每日调度（#121）：定时器每小时醒一次，但「今天已经备过」时不能再备 —— 否则保留 3 份只剩 3 小时历史。
        var calls = 0;
        var nowMs = BotAgent.Adapters.Time.Clock.UtcNow.ToUnixTimeMilliseconds();
        using var scheduler = new BotAgent.Services.Ops.DatabaseBackupService(
            () => { calls++; return "synthetic.db"; },
            () => nowMs,
            () => null,
            (_, _) => { });
        var skipped = scheduler.RunNowAsync().GetAwaiter().GetResult();
        Check(skipped.Ok && skipped.Path is null && calls == 0, "今天已经备过时每日调度不再重复备份");

        var forced = scheduler.RunNowAsync(force: true).GetAwaiter().GetResult();
        Check(forced.Ok && calls == 1 && forced.Path == "synthetic.db", "面板「立刻备一份」可以绕过当日去重");
    }

    private static void QuotaManagementTests()
    {
        const string tenant = "synthetic:quota-management";
        const string scope = "synthetic:quota-admin";
        var first = new QuotaFixture();
        var second = new QuotaFixture();
        first.RecordUsage(tenant, 60, 20);
        var initial = first.ReadManagement(tenant);
        var saved = first.SaveManagement(tenant, 70, initial.Revision, "quota-save-0001", scope);
        Check(saved.Quota.UsedTotalTokens == 80 && saved.Quota.EnergySaving && saved.Revision == 1,
            "quota save preserves usage and recomputes energy state");
        second.RecordUsage(tenant, 1, 1);
        Check(second.SaveManagement(tenant, 70, initial.Revision, "quota-save-0001", scope) == saved,
            "quota exact retry returns durable committed receipt before stale CAS");
        Check(second.FindManagement("quota-save-0001", scope) == saved
            && second.FindManagement("quota-save-0001", "synthetic:another-admin") is null,
            "quota receipt lookup survives store recreation and is caller scoped");
        ExpectQuota("idempotency_conflict", () => first.SaveManagement(tenant, 71, initial.Revision, "quota-save-0001", scope));
        second.SetDailyTokenLimit(tenant, 100);
        ExpectQuota("quota_revision_conflict", () => first.SaveManagement(tenant, 90, saved.Revision, "quota-save-0002", scope));
        Check(first.FindManagement("quota-save-0002", scope) is null && first.GetQuota(tenant).DailyTokenLimit == 100,
            "quota conflict commits neither receipt nor limit");
        var revision = first.ReadManagement(tenant).Revision;
        Parallel.For(0, 32, i => new QuotaFixture().RecordUsage(tenant, 2, 1));
        Check(first.ReadManagement(tenant).Revision == revision && first.GetQuota(tenant).UsedTotalTokens == 178,
            "multiple quota store instances retain concurrent usage without changing limit revision");
        Parallel.Invoke(
            () => Parallel.For(0, 32, i => new QuotaFixture().RecordUsage(tenant, 2, 1)),
            () => second.SaveManagement(tenant, 1000, revision, "quota-save-0003", scope));
        var final = first.ReadManagement(tenant);
        Check(final.Quota.UsedTotalTokens == 274 && final.Quota.DailyTokenLimit == 1000 && !final.Quota.EnergySaving,
            "concurrent quota management and usage preserve both updates");
        var auditCalls = 0;
        var auditSaved = first.SaveManagement(tenant, 2000, final.Revision, "quota-audit-0001", scope,
            (conn, before, after) => { Check(before.DailyTokenLimit == 1000 && after.DailyTokenLimit == 2000,
                "quota audit sees accurate atomic before and after limits"); auditCalls++; });
        second.SaveManagement(tenant, 2000, final.Revision, "quota-audit-0001", scope, (conn, before, after) => auditCalls++);
        Check(auditCalls == 1, "quota exact replay does not append audit twice");
        try { first.SaveManagement(tenant, 3000, auditSaved.Revision, "quota-audit-failure", scope,
            (conn, before, after) => throw new InvalidOperationException("synthetic-audit-failure")); }
        catch (InvalidOperationException ex) when (ex.Message == "synthetic-audit-failure") { }
        Check(first.FindManagement("quota-audit-failure", scope) is null
            && first.ReadManagement(tenant) == auditSaved, "quota audit failure atomically rolls back limit revision and receipt");
        final = first.ReadManagement(tenant);
        const string capacityScope = "synthetic:quota-capacity";
        var capacityRevision = final.Revision;
        for (var i = 0; i < QuotaFixture.MaximumReceiptsPerCaller; i++)
            first.SaveManagement(tenant, 1000, capacityRevision++, "capacity-" + i, capacityScope);
        var evictedOver = first.SaveManagement(tenant, 1001, capacityRevision, "capacity-over", capacityScope);
        Check(evictedOver.Quota.DailyTokenLimit == 1001
            && second.FindManagement("capacity-0", capacityScope) is null
            && second.FindManagement("capacity-over", capacityScope) == evictedOver
            && first.GetQuota(tenant).DailyTokenLimit == 1001,
            "quota receipt capacity evicts oldest FIFO receipt and commits newer write");
        var replay = second.SaveManagement(tenant, 1000, final.Revision + 1, "capacity-1", capacityScope);
        Check(replay.Revision == final.Revision + 2 && first.GetQuota(tenant).DailyTokenLimit == 1001,
            "retained receipts remain replayable after FIFO eviction");
    }

    private static void ExpectQuota(string code, Action operation)
    {
        try { operation(); }
        catch (TenantQuotaManagementException ex) when (ex.Code == code) { Check(true, code); return; }
        throw new InvalidOperationException("expected " + code);
    }

    /// <summary>
    /// 日志轮转（#121 验收①）：写满/跨天才滚、旧档 gzip、超过 7 天的档被删。
    /// 这里直接打 LogRotation 的纯文件操作，不必等线上真写满 10 MiB。
    /// </summary>
    private static void LogRotationTests(string root)
    {
        var logs = Path.Combine(root, "logs-rotation");
        Directory.CreateDirectory(logs);
        var active = Path.Combine(logs, LogRotation.ActiveFileName);
        var today = DateOnly.FromDateTime(Clock.LocalDateTime);

        Check(LogRotation.ShouldRoll(Clock.LocalDateTime, LogRotation.DefaultMaxBytes + 1, today, LogRotation.DefaultMaxBytes),
            "写满 10 MiB 就该滚动");
        Check(!LogRotation.ShouldRoll(Clock.LocalDateTime, 1024, today, LogRotation.DefaultMaxBytes),
            "既没写满也没跨天时不滚动");
        Check(LogRotation.ShouldRoll(Clock.LocalDateTime.AddDays(-1), 1024, today, LogRotation.DefaultMaxBytes),
            "跨天就滚动（按天转，不按份数）");

        File.WriteAllText(active, "2026-11-01 00:00:00.000 [Probe] 第一行" + Environment.NewLine);
        var archived = LogRotation.Roll(logs, today);
        Check(archived is not null && File.Exists(archived!) && archived!.EndsWith(".gz", StringComparison.Ordinal),
            "滚动后旧档被 gzip");
        Check(!File.Exists(active), "滚动后活跃文件被改名（下一条日志重新创建它）");
        Check(ReadGzip(archived!) is { } archivedText && archivedText.Contains("第一行", StringComparison.Ordinal),
            "旧档内容完整、能解压回来");

        File.WriteAllText(active, "2026-11-01 00:00:01.000 [Probe] 第二行" + Environment.NewLine);
        var second = LogRotation.Roll(logs, today);
        Check(second is not null && !string.Equals(second, archived, StringComparison.Ordinal) && File.Exists(archived!),
            "同一天第二次滚动不覆盖上一份");

        Check(LogRotation.ActiveFileName == "botagent.log" && LogRotation.ArchiveName(today).StartsWith("botagent-", StringComparison.Ordinal),
            "活跃日志与归档命名切换为 botagent.*");

        var expired = Path.Combine(logs, "botagent-2000-01-01.log.gz");
        File.WriteAllText(expired, "expired");
        File.SetLastWriteTimeUtc(expired, Clock.UtcNow.UtcDateTime.AddDays(-8));
        var expiredLegacy = Path.Combine(logs, "qqchat-2000-01-01.log.gz");
        File.WriteAllText(expiredLegacy, "expired-legacy");
        File.SetLastWriteTimeUtc(expiredLegacy, Clock.UtcNow.UtcDateTime.AddDays(-8));
        var fresh = Path.Combine(logs, "botagent-2000-01-02.log.gz");
        File.WriteAllText(fresh, "fresh");
        File.SetLastWriteTimeUtc(fresh, Clock.UtcNow.UtcDateTime.AddDays(-3));
        var freshLegacy = Path.Combine(logs, "qqchat-2000-01-02.log.gz");
        File.WriteAllText(freshLegacy, "fresh-legacy");
        File.SetLastWriteTimeUtc(freshLegacy, Clock.UtcNow.UtcDateTime.AddDays(-3));
        File.WriteAllText(active, "2026-11-01 00:00:02.000 [Probe] 活着" + Environment.NewLine);
        var removed = LogRotation.Sweep(logs, Clock.UtcNow, LogRotation.DefaultRetentionDays);
        Check(removed >= 2 && !File.Exists(expired) && !File.Exists(expiredLegacy), "超过 7 天的旧档被删（含历史 qqchat-*.log*，保留期是硬约束）");
        Check(File.Exists(fresh) && File.Exists(freshLegacy), "7 天内的旧档保留");
        Check(File.Exists(active), "清理不会误删活跃日志");
    }

    /// <summary>热备是单任务（#121 验收③）：两个入口同时点火也只跑一个，第二个排队。
    /// 之所以重要：定时器 + 面板按钮 + 重启后的新实例会同时触发，VACUUM 抢写锁只会互相拖慢。</summary>
    private static void BackupSingleFlightTests()
    {
        var running = 0;
        var peak = 0;
        var calls = 0;
        using var scheduler = new DatabaseBackupService(
            () =>
            {
                Interlocked.Increment(ref calls);
                var current = Interlocked.Increment(ref running);
                InterlockedMax(ref peak, current);
                Thread.Sleep(120);
                Interlocked.Decrement(ref running);
                return "synthetic.db";
            },
            () => null,
            () => null,
            (_, _) => { });
        var first = Task.Run(() => scheduler.RunNowAsync(force: true));
        var second = Task.Run(() => scheduler.RunNowAsync(force: true));
        Task.WaitAll(first, second);
        Check(peak == 1 && calls == 2, "同一时刻只有一个热备任务在跑（并发调用被串行化）");
        Check(first.Result.Ok && second.Result.Ok, "串行化后两次调用都成功");

        // D0-BACKUP-LIFETIME-01 / 02：Dispose 必须等待在途热备完成，且释放后拒绝新热备
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var postDisposeCalls = 0;
        var backupCompletedBeforeDisposeReturned = false;
        var inFlight = 0;
        var lifetimeScheduler = new DatabaseBackupService(
            () =>
            {
                Interlocked.Increment(ref postDisposeCalls);
                Interlocked.Exchange(ref inFlight, 1);
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                Interlocked.Exchange(ref inFlight, 0);
                return "synthetic-lifetime.db";
            },
            () => null,
            () => null,
            (_, _) => { });
        var runningTask = lifetimeScheduler.RunNowAsync(force: true);
        Check(entered.Wait(TimeSpan.FromSeconds(3)), "热备任务已进入执行态");
        var disposeTask = Task.Run(() =>
        {
            lifetimeScheduler.Dispose();
            backupCompletedBeforeDisposeReturned = Volatile.Read(ref inFlight) == 0 && !lifetimeScheduler.IsRunning;
        });
        Thread.Sleep(60);
        Check(!disposeTask.IsCompleted, "D0-BACKUP-LIFETIME-01: 在途热备未结束前 Dispose 不提前返回");
        release.Set();
        Check(disposeTask.Wait(TimeSpan.FromSeconds(3)), "D0-BACKUP-LIFETIME-01: 在途热备结束后 Dispose 正常返回");
        Check(backupCompletedBeforeDisposeReturned, "D0-BACKUP-LIFETIME-01: Dispose 返回时在途热备已彻底收口");
        var afterDispose = lifetimeScheduler.RunNowAsync(force: true).GetAwaiter().GetResult();
        Check(!afterDispose.Ok && postDisposeCalls == 1, "D0-BACKUP-LIFETIME-02: Dispose 后拒绝新的热备调用且不触发回调");
    }

    private static string? ReadGzip(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    private static void MultiTenantIsolationTests(string root)
    {
        // 1. 租户配额台账隔离与节能静默测试
        var quotas = new QuotaFixture();
        var qA = quotas.GetQuota("synthetic:tenant-a");
        Check(qA.TenantId == "synthetic:tenant-a" && !qA.EnergySaving, "初始租户配额状态正常");

        // 消耗 30,000 tokens (默认上限 50,000)
        var afterFirst = quotas.RecordUsage("synthetic:tenant-a", 20000, 10000);
        Check(afterFirst.UsedPromptTokens == 20000 && afterFirst.UsedCompletionTokens == 10000 && !afterFirst.EnergySaving,
            "正常用量内不触发节能静默");

        // 再消耗 25,000 tokens，累计 55,000，超过上限
        var afterOver = quotas.RecordUsage("synthetic:tenant-a", 15000, 10000);
        Check(afterOver.EnergySaving && quotas.IsEnergySaving("synthetic:tenant-a"),
            "单租户超出每日 Token 预算后自动进入节能静默");

        var lowered = quotas.SetDailyTokenLimit("synthetic:tenant-a", 40000);
         Check(lowered.DailyTokenLimit == 40000
               && lowered.UsedPromptTokens == 35000
               && lowered.UsedCompletionTokens == 20000
               && lowered.EnergySaving,
             "调整每日上限不清除 prompt/completion 用量，降额后保留节能状态");
         var maxed = quotas.SetDailyTokenLimit("synthetic:tenant-b", TenantQuotaPolicy.MaximumDailyTokenLimit);
         Check(maxed.DailyTokenLimit == 1000000000, "每日 Token 上限允许配置到 1B");
         var rejected = false;
         try
         {
             quotas.SetDailyTokenLimit("synthetic:tenant-b", TenantQuotaPolicy.MaximumDailyTokenLimit + 1);
         }
         catch (ArgumentOutOfRangeException)
         {
             rejected = true;
         }
         Check(rejected, "超过 1B 的每日 Token 上限被拒绝");

         // 验证另一租户不受任何影响
        Check(!quotas.IsEnergySaving("synthetic:tenant-b"), "单租户静默不影响其他租户配额与状态");

        var originalClock = Clock.Current;
         try
         {
             Clock.Use(new FixedClock(new DateTimeOffset(2026, 9, 28, 23, 59, 0, TimeSpan.Zero)));
             var rollover = quotas.SetDailyTokenLimit("synthetic:tenant-rollover", 100);
             quotas.RecordUsage(rollover.TenantId, 60, 0);
             Clock.Use(new FixedClock(new DateTimeOffset(2026, 9, 29, 0, 1, 0, TimeSpan.Zero)));
             var reset = quotas.GetQuota(rollover.TenantId);
             Check(reset.ResetDate == "2026-09-29" && reset.UsedTotalTokens == 0 && !reset.EnergySaving,
                 "UTC 跨日后用量归零、静默解除且重置日期更新");

             var concurrent = quotas.SetDailyTokenLimit("synthetic:tenant-concurrent", 100000);
             Parallel.For(0, 32, _ => quotas.RecordUsage(concurrent.TenantId, 100, 50));
             var concurrentResult = quotas.GetQuota(concurrent.TenantId);
             Check(concurrentResult.UsedPromptTokens == 3200
                   && concurrentResult.UsedCompletionTokens == 1600
                   && concurrentResult.RemainingTokens == 95200,
                 "并发记账不丢失 prompt/completion 更新且剩余量不为负");
         }
         finally
         {
             Clock.Use(originalClock);
         }

         // 2. 表情包租户作用域隔离测试
        var stickerStore = new StickerStore();
        stickerStore.Load(root);

        // 写入一张 tenant-a 专属表情包与一张全局批准表情包
        var rawPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        var sA = stickerStore.Add(rawPng, "png", "10001", 10001, scopeTenantId: "synthetic:tenant-a");
        if (sA is not null)
        {
            stickerStore.SetDescription(sA.Id, "测试表情A", new[] { "开心" }, isSticker: true);
        }

        var rawPng2 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0E };
        var sGlobal = stickerStore.Add(rawPng2, "png", "10001", 0, scopeTenantId: "global_approved");
        if (sGlobal is not null)
        {
            stickerStore.SetDescription(sGlobal.Id, "全局表情", new[] { "开心" }, isSticker: true);
        }

        var picksA = stickerStore.PickCandidates("开心", 10, -1, "synthetic:tenant-a");
        Check(picksA.Any(p => p.ScopeTenantId == "synthetic:tenant-a") && picksA.Any(p => p.ScopeTenantId == "global_approved"),
            "所属租户可检索自身作用域及全局表情包");

        var picksB = stickerStore.PickCandidates("开心", 10, -1, "synthetic:tenant-b");
        Check(!picksB.Any(p => p.ScopeTenantId == "synthetic:tenant-a") && picksB.Any(p => p.ScopeTenantId == "global_approved"),
            "跨租户无法检索其他租户专有表情包");
    }

    private static void MultiPlatformBotAgentTests(string root)
    {
        // 1. ConversationIdCodec 编码与双向回环解析
        Check(ConversationIdCodec.TryParse("group:10001", out var legacyGroup)
            && legacyGroup.PlatformId == PlatformId.QqPrivate
            && legacyGroup.AccountScope == AccountScope.Legacy
            && legacyGroup.Kind == ConversationKind.GroupChat
            && legacyGroup.NativeTargetId == "10001"
            && ConversationIdCodec.Encode(legacyGroup) == "group:10001",
            "旧私域 QQ 群会话 key 双向回环解析与编码一致");

        Check(ConversationIdCodec.TryParse("private:20002", out var legacyPrivate)
            && legacyPrivate.PlatformId == PlatformId.QqPrivate
            && legacyPrivate.Kind == ConversationKind.PrivateChat
            && ConversationIdCodec.Encode(legacyPrivate) == "private:20002",
            "旧私域 QQ 私聊会话 key 双向回环解析与编码一致");

        Check(ConversationIdCodec.TryParse("official:group:8000000000000001", out var legacyOff)
            && legacyOff.PlatformId == PlatformId.QqOfficial
            && ConversationIdCodec.Encode(legacyOff) == "official:group:8000000000000001",
            "旧官方 QQ 会话 key 双向回环解析与编码一致");

        Check(ConversationIdCodec.TryParse("local:private:7000000000000002", out var legacyLoc)
            && legacyLoc.PlatformId == PlatformId.Local
            && ConversationIdCodec.Encode(legacyLoc) == "local:private:7000000000000002",
            "旧本地通道会话 key 双向回环解析与编码一致");

        var feishuStructured = "v=1;platform=feishu;account=default;kind=group;target=oc_a1b2c3d4;thread=";
        Check(ConversationIdCodec.TryParse(feishuStructured, out var fsConv)
            && fsConv.PlatformId == PlatformId.Feishu
            && fsConv.AccountScope == AccountScope.Default
            && fsConv.Kind == ConversationKind.GroupChat
            && fsConv.NativeTargetId == "oc_a1b2c3d4"
            && fsConv.ThreadId is null
            && ConversationIdCodec.Encode(fsConv) == feishuStructured,
            "v=1 结构化飞书群会话 key 双向回环解析与编码一致");

        var feishuThread = "v=1;platform=feishu;account=default;kind=channel;target=oc_chat123;thread=omt_thread_abc";
        Check(ConversationIdCodec.TryParse(feishuThread, out var fsThreadConv)
            && fsThreadConv.Kind == ConversationKind.ChannelChat
            && fsThreadConv.ThreadId == "omt_thread_abc"
            && ConversationIdCodec.Encode(fsThreadConv) == feishuThread,
            "带线程地址的结构化会话 key 准确保留线程标识");

        // 字符大小写与非法字符护栏
        var caseSensitive = "v=1;platform=feishu;account=default;kind=group;target=oc_CamelCaseTarget123;thread=";
        Check(ConversationIdCodec.TryParse(caseSensitive, out var csConv)
            && csConv.NativeTargetId == "oc_CamelCaseTarget123",
            "非数字平台原生标识严格保留原始大小写与字符");

        Check(!ConversationIdCodec.TryParse(string.Empty, out _)
            && !ConversationIdCodec.TryParse(null, out _)
            && !ConversationIdCodec.TryParse(new string('a', 600), out _)
            && !ConversationIdCodec.TryParse("group:123\nmalicious", out _),
            "空值、超长串及包含控制字符的会话 key 坚决拒绝解析");

        // 2. PlatformCapabilities 与降级评估
        var fsCaps = PlatformCapabilities.FeishuTextOnly;
        Check(fsCaps.SupportsText && !fsCaps.SupportsImage && !fsCaps.SupportsVoice && fsCaps.SupportsQuote,
            "飞书首期声明文本与引用支持，不支持语音与图片");

        var deg = fsCaps.EvaluateDegradation(wantsImage: true, wantsVoice: true, wantsQuote: true);
        Check(!deg.SendImage && !deg.SendVoice && deg.SendQuote && deg.IsDegraded
            && deg.ReasonCodes.Contains("image_degraded_to_text")
            && deg.ReasonCodes.Contains("voice_degraded_to_text")
            && !deg.ReasonCodes.Contains("quote_dropped"),
            "平台不支持媒体时按稳定原因码自动降级为文本与纯文本描述");

        // 3. DeliveryResult 契约
        var delOk = DeliveryResult.Ok("msg_123");
        var delDeg = DeliveryResult.Degraded("msg_124", "image_degraded_to_text");
        var delThrottled = DeliveryResult.Throttled(5, "rate_limited");
        var delRej = DeliveryResult.Rejected("context_mismatch");
        Check(delOk.IsSuccess && delDeg.IsSuccess && !delThrottled.IsSuccess && !delRej.IsSuccess
            && delThrottled.RetryAfterSeconds == 5,
            "DeliveryResult 正确表达成功、降级、限流与拒绝语义");

        // 4. PlatformRegistry 注册表
        var mockHttp = new MockProbeHttp();
        var settingsBox = new SettingsBox(new AppSettings
        {
            FeishuEnabled = true,
            FeishuAppId = "cli_test",
            FeishuAppSecret = "sec_test",
            FeishuVerificationToken = "feishu_verify_token",
            FeishuWhitelist = "oc_synthetic_chat"
        });
        var fsGateway = new FeishuBotGateway(settingsBox, mockHttp, log: null, ids: null, dedupStore: new FeishuWebhookDedupStore());
        var reg = new PlatformRegistry(new IPlatformAdapter[] { fsGateway }, new IPlatformMessenger[] { fsGateway });
        Check(reg.GetAdapter(PlatformId.Feishu) is not null && reg.GetMessenger(PlatformId.Feishu) is not null,
            "PlatformRegistry 能根据平台标识准确检索适配器与发送端");
        var snapshots = reg.GetSnapshots();
        Check(snapshots.Count == 1 && snapshots[0].DisplayName == "飞书" && snapshots[0].Enabled,
            "PlatformRegistry 快照准确反映平台启用状态与能力声明");

        // 5. FeishuBotGateway 合成入站、握手挑战、签名与去重
        var challengeReq = "{\"type\":\"url_verification\",\"token\":\"feishu_verify_token\",\"challenge\":\"feishu_challenge_token_999\"}";
        var challengeRes = fsGateway.HandleWebhookAsync(challengeReq, null, null, null).GetAwaiter().GetResult();
        Check(challengeRes.Handled && challengeRes.StatusCode == 200 && challengeRes.ResponseBody.Contains("feishu_challenge_token_999"),
            "飞书 Webhook 握手挑战请求成功返回包含 challenge 的 JSON");

        var missingTokenReq = "{\"token\":\"\",\"header\":{\"event_id\":\"evt_missing_token_002\",\"event_type\":\"im.message.receive_v1\"},\"event\":{\"message\":{\"message_id\":\"om_missing_token_002\",\"chat_id\":\"oc_synthetic_chat\",\"chat_type\":\"group\",\"content\":\"{\\\"text\\\":\\\"synthetic\\\"}\"}}}";
        var missingTokenRes = fsGateway.HandleWebhookAsync(missingTokenReq, null, null, null).GetAwaiter().GetResult();
        var malformedTokenRes = fsGateway.HandleWebhookAsync(
            "{\"token\":123,\"header\":{\"event_id\":\"evt_bad_token_003\",\"event_type\":\"im.message.receive_v1\"}}",
            null, null, null).GetAwaiter().GetResult();
        Check(!malformedTokenRes.Handled && malformedTokenRes.StatusCode == 400
            && malformedTokenRes.ResponseBody.Contains("invalid_payload"),
            "飞书认证字段类型异常时返回受控 400 而不是 500");

        var malformedRootRes = fsGateway.HandleWebhookAsync("[]", null, null, null).GetAwaiter().GetResult();
        Check(!malformedRootRes.Handled && malformedRootRes.StatusCode == 400
            && malformedRootRes.ResponseBody.Contains("invalid_payload"),
            "飞书非对象根节点被受控拒绝");

        var malformedNestedRes = fsGateway.HandleWebhookAsync(
            "{\"token\":\"feishu_verify_token\",\"header\":{\"event_id\":\"evt_bad_nested_004\",\"event_type\":\"im.message.receive_v1\"},\"event\":{\"message\":{\"message_id\":123}}}",
            null, null, null).GetAwaiter().GetResult();
        Check(!malformedNestedRes.Handled && malformedNestedRes.StatusCode == 400
            && malformedNestedRes.ResponseBody.Contains("invalid_payload"),
            "飞书嵌套消息字段类型异常时返回受控 400");

        using var cancelledWebhook = new CancellationTokenSource();
        cancelledWebhook.Cancel();
        var cancellationObserved = false;
        try
        {
            _ = fsGateway.HandleWebhookAsync(
                challengeReq, null, null, null, null, cancelledWebhook.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            cancellationObserved = true;
        }
        Check(cancellationObserved,
            "飞书 Webhook 在取消后不继续解析或触发业务回调");


        var boxWithSecret = new SettingsBox(new AppSettings
        {
            FeishuEnabled = true,
            FeishuAppId = "cli_test",
            FeishuAppSecret = "sec_test",
            FeishuEncryptKey = "test_signing_key_456",
            FeishuWhitelist = "oc_synthetic_chat"
        });
        var securedGateway = new FeishuBotGateway(boxWithSecret, mockHttp, log: null, ids: null, dedupStore: new FeishuWebhookDedupStore());
        var unverifiedRes = securedGateway.HandleWebhookAsync("{\"type\":\"event_callback\"}", "bad_sig", "1700000000", "nonce1").GetAwaiter().GetResult();
        Check(!unverifiedRes.Handled && unverifiedRes.StatusCode == 401,
            "飞书配置加密签名密钥时伪造签名的事件请求直接返回 401");

        var staleTimestamp = "1700000000";
        var staleNonce = "nonce_stale_003";
        var staleBody = "{\"type\":\"event_callback\"}";
        var staleSignature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            staleTimestamp + staleNonce + "test_signing_key_456" + staleBody))).ToLowerInvariant();
        var staleRes = securedGateway.HandleWebhookAsync(staleBody, staleSignature, staleTimestamp, staleNonce).GetAwaiter().GetResult();
        Check(!staleRes.Handled && staleRes.StatusCode == 401,
            "飞书签名 timestamp 超出时间窗时拒绝");


        // 合成消息入站与去重
        InboundMessage? receivedInbound = null;
        fsGateway.InboundReceived += m => receivedInbound = m;

        var messageEvtJson = """
        {
            "token": "feishu_verify_token",
            "header": {
                "event_id": "evt_test_001",
                "event_type": "im.message.receive_v1"
            },
            "event": {
                "sender": {
                    "sender_id": {
                        "open_id": "ou_synthetic_user"
                    }
                },
                "message": {
                    "message_id": "om_synthetic_msg",
                    "chat_id": "oc_synthetic_chat",
                    "chat_type": "group",
                    "content": "{\"text\":\"@bot 测试飞书入站消息\"}",
                    "mentions": [ { "key": "@_user_1", "id": { "open_id": "ou_bot" }, "name": "bot" } ]
                }
            }
        }
        """;

        var signedBody = messageEvtJson.Replace("evt_test_001", "evt_signed_003");
        var signedTimestamp = Clock.UtcNow.ToUnixTimeSeconds().ToString();
        var signedNonce = "nonce_signed_003";
        var signedSignature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            signedTimestamp + signedNonce + "test_signing_key_456" + signedBody))).ToLowerInvariant();
        var signedRes = securedGateway.HandleWebhookAsync(signedBody, signedSignature, signedTimestamp, signedNonce).GetAwaiter().GetResult();
        var signedDuplicate = securedGateway.HandleWebhookAsync(signedBody, signedSignature, signedTimestamp, signedNonce).GetAwaiter().GetResult();
        Check(signedRes.Handled && signedRes.StatusCode == 200
            && signedDuplicate.Handled && signedDuplicate.ResponseBody.Contains("duplicate"),
            "飞书有效签名首次通过且重复 nonce/event_id 被幂等拒绝");

        var evtRes1 = fsGateway.HandleWebhookAsync(messageEvtJson, null, null, null).GetAwaiter().GetResult();
        Check(evtRes1.Handled && evtRes1.StatusCode == 200 && receivedInbound is not null
            && receivedInbound.Text == "@bot 测试飞书入站消息"
            && receivedInbound.Ref.Conversation.NativeTargetId == "oc_synthetic_chat"
            && receivedInbound.IsMentioned,
            "飞书消息事件成功归一化为 InboundMessage 并触发上层事件");

        // 重复事件去重测试
        receivedInbound = null;
        var evtRes2 = fsGateway.HandleWebhookAsync(messageEvtJson, null, null, null).GetAwaiter().GetResult();
        Check(evtRes2.Handled && evtRes2.StatusCode == 200 && evtRes2.ResponseBody.Contains("duplicate") && receivedInbound is null,
            "飞书相同 event_id 的重复投递被幂等去重拦截，不重复触发上层核心");

        // 出站发送与出箱记账测试
        var outRes = fsGateway.SendAsync(fsGateway.Context, new OutboundMessage(
            new ConversationId(PlatformId.Feishu, AccountScope.Default, ConversationKind.GroupChat, "oc_synthetic_chat"),
            "飞书出站测试回复")).GetAwaiter().GetResult();
        var emptyWhitelistBox = new SettingsBox(new AppSettings
        {
            FeishuEnabled = true,
            FeishuAppId = "cli_test",
            FeishuAppSecret = "sec_test",
            FeishuVerificationToken = "feishu_verify_token"
        });
        var emptyWhitelistGateway = new FeishuBotGateway(emptyWhitelistBox, mockHttp, log: null, ids: null, dedupStore: new FeishuWebhookDedupStore());
        var deniedByEmptyWhitelist = emptyWhitelistGateway.HandleWebhookAsync(
            messageEvtJson.Replace("evt_test_001", "evt_empty_whitelist_002"), null, null, null).GetAwaiter().GetResult();
        Check(deniedByEmptyWhitelist.Handled && deniedByEmptyWhitelist.ResponseBody.Contains("not_whitelisted"),
            "空白 FeishuWhitelist 默认拒绝普通事件");

        var mismatched = fsGateway.SendAsync(
            new PlatformContext(PlatformId.QqPrivate, AccountScope.Legacy),
            new OutboundMessage(new ConversationId(PlatformId.QqPrivate, AccountScope.Legacy, ConversationKind.GroupChat, "10001"), "跨平台测试"))
            .GetAwaiter().GetResult();
        Check(!mismatched.IsSuccess && mismatched.ReasonCode == "context_mismatch",
            "飞书出站拒绝错误平台与账号上下文");

        var httpFailure = new MockProbeHttp
        {
            OnSend = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{\"code\":0}")
            }
        };
        var failingGateway = new FeishuBotGateway(settingsBox, httpFailure, log: null, ids: null, dedupStore: new FeishuWebhookDedupStore());
        var failedDelivery = failingGateway.SendAsync(failingGateway.Context, new OutboundMessage(
            new ConversationId(PlatformId.Feishu, AccountScope.Default, ConversationKind.GroupChat, "oc_synthetic_chat"),
            "HTTP 状态失败测试")).GetAwaiter().GetResult();
        var malformedTokenHttp = new MockProbeHttp
        {
            TokenResponse = "{\"code\":0,\"tenant_access_token\":123,\"expire\":{}}"
        };
        var malformedTokenGateway = new FeishuBotGateway(settingsBox, malformedTokenHttp, log: null, ids: null, dedupStore: new FeishuWebhookDedupStore());
        var malformedTokenDelivery = malformedTokenGateway.SendAsync(
            malformedTokenGateway.Context,
            new OutboundMessage(
                new ConversationId(PlatformId.Feishu, AccountScope.Default, ConversationKind.GroupChat, "oc_synthetic_chat"),
                "token 响应结构异常测试")).GetAwaiter().GetResult();
        Check(!malformedTokenDelivery.IsSuccess
            && malformedTokenDelivery.ReasonCode == "feishu_token_invalid",
            "飞书 token 接口返回异常结构时按受控失败结果返回");

        var malformedTokenRootHttp = new MockProbeHttp { TokenResponse = "[]" };
        var malformedTokenRootGateway = new FeishuBotGateway(settingsBox, malformedTokenRootHttp, log: null, ids: null, dedupStore: new FeishuWebhookDedupStore());
        var malformedTokenRootDelivery = malformedTokenRootGateway.SendAsync(
            malformedTokenRootGateway.Context,
            new OutboundMessage(
                new ConversationId(PlatformId.Feishu, AccountScope.Default, ConversationKind.GroupChat, "oc_synthetic_chat"),
                "token 根节点异常测试")).GetAwaiter().GetResult();
        Check(!malformedTokenRootDelivery.IsSuccess
            && malformedTokenRootDelivery.ReasonCode == "feishu_token_invalid",
            "飞书 token 接口非对象根节点按受控失败结果返回");

     }

    private sealed class FixedClock : IClock
    {
        public FixedClock(DateTimeOffset value) => Now = value.ToLocalTime();
        public DateTimeOffset Now { get; }
        public DateTimeOffset UtcNow => Now.ToUniversalTime();
        public DateTime LocalDateTime => Now.DateTime;
        public long TickCount => 0;
        public Task Delay(TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;
        public Task Delay(int millisecondsDelay, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class MockProbeHttp : IHttpFetcher
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public Func<HttpRequestMessage, HttpResponseMessage>? OnSend { get; set; }
        public string TokenResponse { get; set; } = "{\"code\":0,\"tenant_access_token\":\"t-test\",\"expire\":7200}";
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
        {
            if (request.RequestUri?.AbsolutePath.Contains("tenant_access_token/internal", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(TokenResponse)
                });
            }

            if (request.RequestUri?.AbsolutePath.Contains("bot/v3/info", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"code\":0,\"bot\":{\"open_id\":\"ou_bot\"}}")
                });
            }

            return Task.FromResult(OnSend?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0,\"data\":{\"message_id\":\"om_test_out\"}}")
            });
        }
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct = default)
            => SendAsync(request, ct);
        public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
        public Task<HttpResponseMessage> GetAsync(Uri url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
        public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
        public Task<HttpResponseMessage> GetAsync(string url, HttpCompletionOption completionOption, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
        public Task<HttpResponseMessage> PostAsync(string url, HttpContent content, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = content }, ct);
    }

    /// <summary>
    /// 任务台账（#116）：v12 的表形状、写读往返、幂等覆盖、上限清理与启动序号。
    /// 这里只验"库这一层"；恢复策略本身在 EngineProbe 的 AgentTaskLedgerTests 里。
    /// </summary>
    private static void AgentTaskLedgerTests()
    {
        Check(AppDatabase.Scalar<long>("PRAGMA user_version") == 20, "库版本应为 v20（规范化凭据引用）");
        Check(AppDatabase.Scalar<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='agent_tasks'") == 1,
            "v12 必须建出 agent_tasks 表");

        var columns = AppDatabase.Query("SELECT name FROM pragma_table_info('agent_tasks')",
            reader => AppDatabase.Str(reader, "name") ?? string.Empty);
        Check(!columns.Any(name => name.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("result_text", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("summary", StringComparison.OrdinalIgnoreCase)),
            "任务台账不许有提示词/正文列（只存形状与计数）");

        var store = new AgentTaskLedgerStore();
        var created = new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);
        var entry = new BotAgent.Engine.Runtime.AgentTaskLedgerEntry
        {
            Id = "synthetic-task-1",
            State = BotAgent.Domain.Agent.AgentTaskState.Succeeded,
            ErrorCode = null,
            SourceKey = "panel:synthetic",
            SessionId = "synthetic-session",
            Target = "server",
            CreatedAt = created,
            UpdatedAt = created.AddSeconds(12),
            DurationMs = 12345,
            ToolCalls = 3,
            CancellationRequested = false,
            ResultChars = 640,
            ResultTruncated = true,
            BootSeq = store.BootSeq
        };
        store.Save(entry);
        var loaded = store.LoadRecent(10).FirstOrDefault(row => row.Id == "synthetic-task-1");
        Check(loaded.Id == "synthetic-task-1"
              && loaded.State == BotAgent.Domain.Agent.AgentTaskState.Succeeded
              && loaded.ErrorCode is null
              && loaded.SourceKey == "panel:synthetic"
              && loaded.SessionId == "synthetic-session"
              && loaded.Target == "server"
              && loaded.DurationMs == 12345
              && loaded.ToolCalls == 3
              && !loaded.CancellationRequested
              && loaded.ResultChars == 640
              && loaded.ResultTruncated
              && loaded.BootSeq == store.BootSeq
              && loaded.CreatedAt.ToUnixTimeSeconds() == created.ToUnixTimeSeconds()
              && loaded.UpdatedAt.ToUnixTimeSeconds() == created.AddSeconds(12).ToUnixTimeSeconds(),
            "任务台账写入后能按字段读回（时间戳精确到秒）");

        store.Save(entry with { State = BotAgent.Domain.Agent.AgentTaskState.Unknown, ErrorCode = "restart_state_unknown" });
        var overwritten = store.LoadRecent(10).Where(row => row.Id == "synthetic-task-1").ToArray();
        Check(overwritten.Length == 1
              && overwritten[0].State == BotAgent.Domain.Agent.AgentTaskState.Unknown
              && overwritten[0].ErrorCode == "restart_state_unknown",
            "同 id 重写是覆盖（状态每变一次写一次，必须幂等）");

        var second = new AgentTaskLedgerStore();
        Check(second.BootSeq == store.BootSeq + 1, "每次启动的台账序号必须递增（重启对账靠它）");

        for (var index = 0; index < 6; index++)
        {
            store.Save(entry with
            {
                Id = "synthetic-task-prune-" + index,
                UpdatedAt = created.AddMinutes(index + 1)
            });
        }

        var removed = store.Prune(3);
        Check(removed == 4, $"Prune(3) 应删掉 4 条（7 条里留最新 3 条），实际 {removed}");
        var kept = store.LoadRecent(10);
        Check(kept.Count == 3 && kept.All(row => row.Id.StartsWith("synthetic-task-prune-", StringComparison.Ordinal)),
            "Prune 之后只剩最新的三条清理样例");

        AppDatabase.Write(conn => AppDatabase.Exec(conn, "DELETE FROM agent_tasks WHERE id LIKE 'synthetic-task-%';"));
    }

    private static int _passed;

    private static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new InvalidOperationException(name);
        }

        _passed++;
    }
}
