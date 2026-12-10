extern alias StorageModule;

using System.Diagnostics;
using System.Reflection;
using BotAgent.Adapters.Persistence;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Rendering;
using BotAgent.Services;
using StoragePaths = StorageModule::BotAgent.Storage.StoragePaths;
using StorageOptions = StorageModule::BotAgent.Storage.StorageOptions;

namespace BotAgent.ReviewRemediationProbe;

/// <summary>Phase 2 canonical naming, startup Fail-Closed guard, and DLP regression checks.</summary>
internal static class NamingCompatibilityTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        check(AppDatabase.FilePath.EndsWith(StoragePaths.CanonicalDatabaseFileName, StringComparison.OrdinalIgnoreCase),
            $"isolated root uses {StoragePaths.CanonicalDatabaseFileName}");
        check(new StorageOptions().DbPath == StoragePaths.CanonicalDatabaseFileName,
            "StorageOptions default is canonical");

        var root = Path.Combine(Path.GetTempPath(), "botagent-naming-" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(data);
            check(AppDatabase.ResolveDatabasePath(root).EndsWith(StoragePaths.CanonicalDatabaseFileName, StringComparison.OrdinalIgnoreCase),
                "empty root resolves canonical");
            File.WriteAllText(Path.Combine(data, "qqchat.db"), string.Empty);
            check(AppDatabase.ResolveDatabasePath(root).EndsWith(StoragePaths.CanonicalDatabaseFileName, StringComparison.OrdinalIgnoreCase),
                "legacy-only root still resolves canonical without qqchat.db fallback");
            File.WriteAllText(Path.Combine(data, StoragePaths.CanonicalDatabaseFileName), string.Empty);
            check(AppDatabase.ResolveDatabasePath(root).EndsWith(StoragePaths.CanonicalDatabaseFileName, StringComparison.OrdinalIgnoreCase),
                "both files resolve canonical");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        var firstKey = "BOTAGENT_SYNTHETIC_SEL_A_" + Guid.NewGuid().ToString("N");
        var secondKey = "BOTAGENT_SYNTHETIC_SEL_B_" + Guid.NewGuid().ToString("N");
        var oldFirst = Environment.GetEnvironmentVariable(firstKey);
        var oldSecond = Environment.GetEnvironmentVariable(secondKey);
        try
        {
            Environment.SetEnvironmentVariable(firstKey, null);
            Environment.SetEnvironmentVariable(secondKey, null);
            check(EnvironmentSelector.FirstNonEmpty(firstKey, secondKey) is null, "empty selector resolves null");
            Environment.SetEnvironmentVariable(secondKey, "second-value");
            check(EnvironmentSelector.FirstNonEmpty(firstKey, secondKey) == "second-value", "selector falls back to second candidate");
            Environment.SetEnvironmentVariable(firstKey, "first-value");
            check(EnvironmentSelector.FirstNonEmpty(firstKey, secondKey) == "first-value", "selector prefers first candidate");
        }
        finally
        {
            Environment.SetEnvironmentVariable(firstKey, oldFirst);
            Environment.SetEnvironmentVariable(secondKey, oldSecond);
        }

        var botTimeout = "BOTAGENT_MODEL_TIMEOUT_SECONDS";
        var qqTimeout = "QQCHAT_MODEL_TIMEOUT_SECONDS";
        var oldBotTimeout = Environment.GetEnvironmentVariable(botTimeout);
        var oldQqTimeout = Environment.GetEnvironmentVariable(qqTimeout);
        try
        {
            Environment.SetEnvironmentVariable(botTimeout, "10");
            Environment.SetEnvironmentVariable(qqTimeout, "20");
            check(BotAgent.Model.OpenAiClient.ModelTimeout() == TimeSpan.FromSeconds(10),
                "canonical model timeout wins");
            Environment.SetEnvironmentVariable(botTimeout, null);
            check(BotAgent.Model.OpenAiClient.ModelTimeout() == TimeSpan.FromSeconds(120),
                "legacy model timeout alone is ignored and falls back to 120s default");
        }
        finally
        {
            Environment.SetEnvironmentVariable(botTimeout, oldBotTimeout);
            Environment.SetEnvironmentVariable(qqTimeout, oldQqTimeout);
        }

        check(ReplyAuditRules.Judge("../../botagent.db", allowLocalPaths: false) == ReplyAuditVerdict.BlockLocalPath,
            "canonical database path is blocked by outbound audit");
        check(ReplyAuditRules.Judge("../../qqchat.db", allowLocalPaths: false) == ReplyAuditVerdict.BlockLocalPath,
            "legacy database path remains blocked by outbound audit");
        check(ReplyAuditRules.Judge("path /opt/botagent/data/botagent.db", allowLocalPaths: false) == ReplyAuditVerdict.BlockLocalPath,
            "canonical /opt/botagent path is blocked by outbound audit");
        check(ReplyAuditRules.Judge("path /host/botagent/.env", allowLocalPaths: false) == ReplyAuditVerdict.BlockLocalPath,
            "canonical /host/botagent path is blocked by outbound audit");

        VerifyCanonicalBehaviorEnv(check);
        VerifyStartupGuardUnit(check);
        await VerifyStartupGuardSubprocessAsync(check);
    }

    private static void VerifyCanonicalBehaviorEnv(Action<bool, string> check)
    {
        var pairs = new (string Canonical, string Legacy, string CanonicalVal, string LegacyVal)[]
        {
            ("BOTAGENT_PERSONA", "QQCHAT_PERSONA", "synthetic-bot-persona", "synthetic-qq-persona"),
            ("BOTAGENT_WHITELIST", "QQCHAT_WHITELIST", "10002", "10001"),
            ("BOTAGENT_WHITELIST_GROUPS", "QQCHAT_WHITELIST_GROUPS", "10008", "10001"),
            ("BOTAGENT_WHITELIST_PRIVATES", "QQCHAT_WHITELIST_PRIVATES", "10003", "10004"),
            ("BOTAGENT_MAX_TOKENS", "QQCHAT_MAX_TOKENS", "4096", "1024"),
            ("BOTAGENT_SUITABILITY_THRESHOLD", "QQCHAT_SUITABILITY_THRESHOLD", "65", "30"),
            ("BOTAGENT_PRIVATE_CONTINUATION_WAIT", "QQCHAT_PRIVATE_CONTINUATION_WAIT", "2.5", "9.5"),
            ("BOTAGENT_OFFICIAL", "QQCHAT_OFFICIAL", "1", "0"),
            ("BOTAGENT_AGENT_SERVER_CMD_TIMEOUT", "QQCHAT_AGENT_SERVER_CMD_TIMEOUT", "45", "15"),
            ("BOTAGENT_HEALTH_REPORT_TIME", "QQCHAT_HEALTH_REPORT_TIME", "09:30", "18:00"),
            ("BOTAGENT_WEB_SEARCH", "QQCHAT_WEB_SEARCH", "0", "1"),
            ("BOTAGENT_SEARCH_MAX_RESULTS", "QQCHAT_SEARCH_MAX_RESULTS", "9", "3"),
        };
        var saved = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (canonical, legacy, _, _) in pairs)
        {
            saved[canonical] = Environment.GetEnvironmentVariable(canonical);
            saved[legacy] = Environment.GetEnvironmentVariable(legacy);
        }

        try
        {
            foreach (var (canonical, legacy, canonicalVal, legacyVal) in pairs)
            {
                Environment.SetEnvironmentVariable(canonical, canonicalVal);
                Environment.SetEnvironmentVariable(legacy, legacyVal);
            }

            var createSeed = typeof(BotConfig).GetMethod("CreateBehaviorSeed", BindingFlags.NonPublic | BindingFlags.Static)!;
            var seed = (AppSettings)createSeed.Invoke(null, null)!;
            check(seed.BotPersona == "synthetic-bot-persona"
                && seed.MessageWhitelist == "10002"
                && seed.WhitelistGroups == "10008"
                && seed.WhitelistPrivates == "10003"
                && seed.MaxTokens == 4096
                && seed.SuitabilityThreshold == 65
                && Math.Abs(seed.PrivateContinuationWaitSeconds - 2.5) < 0.001
                && seed.OfficialEnabled
                && seed.AgentServerCommandTimeoutSeconds == 45
                && seed.HealthReportTime == "09:30"
                && !seed.EnableWebSearch
                && seed.WebSearchMaxResults == 9,
                "canonical BOTAGENT_* behavior & research env vars seed AppSettings");

            foreach (var (canonical, _, _, _) in pairs)
                Environment.SetEnvironmentVariable(canonical, null);
            var legacyOnlySeed = (AppSettings)createSeed.Invoke(null, null)!;
            var defaults = new AppSettings();
            check(legacyOnlySeed.BotPersona == defaults.BotPersona
                && legacyOnlySeed.MessageWhitelist == defaults.MessageWhitelist
                && legacyOnlySeed.MaxTokens == defaults.MaxTokens
                && legacyOnlySeed.SuitabilityThreshold == defaults.SuitabilityThreshold
                && Math.Abs(legacyOnlySeed.PrivateContinuationWaitSeconds - defaults.PrivateContinuationWaitSeconds) < 0.001
                && legacyOnlySeed.OfficialEnabled == defaults.OfficialEnabled
                && legacyOnlySeed.AgentServerCommandTimeoutSeconds == defaults.AgentServerCommandTimeoutSeconds
                && legacyOnlySeed.HealthReportTime == defaults.HealthReportTime
                && legacyOnlySeed.EnableWebSearch == defaults.EnableWebSearch
                && legacyOnlySeed.WebSearchMaxResults == defaults.WebSearchMaxResults,
                "legacy QQCHAT_* behavior & research env vars alone are ignored");
        }
        finally
        {
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static void VerifyStartupGuardUnit(Action<bool, string> check)
    {
        var guardType = typeof(BotAgent.Headless.Program).Assembly.GetType("BotAgent.Host.StartupLegacyNamingGuard", throwOnError: true)!;
        var evaluateMethod = guardType.GetMethod("Evaluate", BindingFlags.NonPublic | BindingFlags.Static)!;
        string? EvaluateGuard(IEnumerable<string> keys, string root) =>
            (string?)evaluateMethod.Invoke(null, new object[] { keys, root });

        var guardRoot = Path.Combine(Path.GetTempPath(), "botagent-guard-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(guardRoot, "data");
            Directory.CreateDirectory(data);

            check(EvaluateGuard(
                    new[] { "BOTAGENT_API_KEY", "OPENAI_API_KEY", "OPENAI_MODEL", "HEALTH_PORT", "PATH" }, guardRoot) is null,
                "StartupGuard permits clean BOTAGENT_* + ecosystem env vars");

            var envReport = EvaluateGuard(
                new[]
                {
                    "QQCHAT_API_KEY",
                    "QQCHAT_ONEBOT_TOKEN_FILE",
                    "QQCHAT_ONEBOT_ADDRESS",
                    "QQCHAT_SEARCH_MAX_RESULTS",
                    "QQCHAT_TLS_CERT",
                    "QQCHAT_CUSTOM_UNKNOWN"
                }, guardRoot);
            check(envReport is not null
                && envReport.Contains("QQCHAT_API_KEY -> BOTAGENT_API_KEY", StringComparison.Ordinal)
                && envReport.Contains("QQCHAT_ONEBOT_TOKEN_FILE -> BOTAGENT_QQ_ONEBOT_TOKEN_FILE", StringComparison.Ordinal)
                && envReport.Contains("QQCHAT_ONEBOT_ADDRESS -> BOTAGENT_QQ_ONEBOT_URL", StringComparison.Ordinal)
                && envReport.Contains("QQCHAT_SEARCH_MAX_RESULTS -> BOTAGENT_SEARCH_MAX_RESULTS", StringComparison.Ordinal)
                && envReport.Contains("QQCHAT_TLS_CERT -> (已废弃死变量，请删除)", StringComparison.Ordinal)
                && envReport.Contains("QQCHAT_CUSTOM_UNKNOWN -> (未知旧变量", StringComparison.Ordinal)
                && envReport.Contains("migrate-env-to-botagent.py", StringComparison.Ordinal),
                "StartupGuard maps canonical, _FILE, duplicate, new canonical, dead, and unknown legacy keys");

            var legacyDb = Path.Combine(data, "qqchat.db");
            File.WriteAllText(legacyDb, string.Empty);
            var orphanDbReport = EvaluateGuard(Array.Empty<string>(), guardRoot);
            check(orphanDbReport is not null
                && orphanDbReport.Contains("qqchat.db", StringComparison.Ordinal)
                && orphanDbReport.Contains("botagent.db", StringComparison.Ordinal),
                "StartupGuard rejects orphan qqchat.db when botagent.db is absent");

            File.WriteAllText(Path.Combine(data, "botagent.db"), string.Empty);
            check(EvaluateGuard(Array.Empty<string>(), guardRoot) is null,
                "StartupGuard allows startup when canonical botagent.db already exists alongside qqchat.db");
            File.Delete(legacyDb);
            check(EvaluateGuard(["BOTAGENT_API_KEY", "BOTAGENT_QQ_ONEBOT_URL"], guardRoot) is null,
                "canonical environment and canonical database pass the same startup guard");
        }
        finally
        {
            if (Directory.Exists(guardRoot)) Directory.Delete(guardRoot, recursive: true);
        }
    }

    private static async Task VerifyStartupGuardSubprocessAsync(Action<bool, string> check)
    {
        var headlessDll = typeof(BotAgent.Headless.Program).Assembly.Location;
        var secretMarker = "sk-synthetic-never-echo-987654";

        async Task<(int Exit, string Stdout, string Stderr, string Root)> RunHeadlessAsync(
            Action<IDictionary<string, string?>, string> setup)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "botagent-guard-proc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tempRoot,
            };
            start.ArgumentList.Add(headlessDll);
            foreach (var name in start.Environment.Keys.ToArray())
            {
                if (new[] { "BOTAGENT_", "QQCHAT_", "OPENAI_", "MINIMAX_", "TTS_", "HARNESS_" }
                    .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(name, "HEALTH_PORT", StringComparison.OrdinalIgnoreCase))
                {
                    start.Environment.Remove(name);
                }
            }
            start.Environment["BOTAGENT_DATA_DIR"] = tempRoot;
            start.Environment["BOTAGENT_LOG_FILE"] = "0";
            setup(start.Environment, tempRoot);

            using var process = Process.Start(start) ?? throw new InvalidOperationException("guard_child_start_failed");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var outTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await outTask, await errTask, tempRoot);
        }

        // Case 1: QQCHAT_API_KEY in env -> Fail-Closed exit != 0, no secret echo, no botagent.db created
        var envResult = await RunHeadlessAsync((env, _) => env["QQCHAT_API_KEY"] = secretMarker);
        try
        {
            check(envResult.Exit == 2
                && envResult.Stderr.Contains("QQCHAT_API_KEY", StringComparison.Ordinal)
                && envResult.Stderr.Contains("BOTAGENT_API_KEY", StringComparison.Ordinal)
                && envResult.Stderr.Contains("migrate-env-to-botagent.py", StringComparison.Ordinal)
                && !envResult.Stderr.Contains(secretMarker, StringComparison.Ordinal)
                && !envResult.Stdout.Contains(secretMarker, StringComparison.Ordinal)
                && !File.Exists(Path.Combine(envResult.Root, "data", "botagent.db")),
                "Headless Fail-Closed guard exits non-zero on QQCHAT_* without echoing secret or creating botagent.db");
            check(!Directory.EnumerateFileSystemEntries(envResult.Root).Any(), "rejection creates no runtime directories");
        }
        finally
        {
            if (Directory.Exists(envResult.Root)) Directory.Delete(envResult.Root, recursive: true);
        }

        // Case 2: clean env + orphan data/qqchat.db -> Fail-Closed exit != 0, no botagent.db created
        var dbResult = await RunHeadlessAsync((_, tempRoot) =>
        {
            var data = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(data);
            File.WriteAllBytes(Path.Combine(data, "qqchat.db"), Array.Empty<byte>());
        });
        try
        {
            check(!Directory.Exists(Path.Combine(dbResult.Root, "logs")), "orphan rejection creates no logs directory");
            check(dbResult.Exit == 2
                && dbResult.Stderr.Contains("qqchat.db", StringComparison.Ordinal)
                && dbResult.Stderr.Contains("botagent.db", StringComparison.Ordinal)
                && !File.Exists(Path.Combine(dbResult.Root, "data", "botagent.db")),
                "Headless Fail-Closed guard exits non-zero on orphan qqchat.db without creating botagent.db");
        }
        finally
        {
            if (Directory.Exists(dbResult.Root)) Directory.Delete(dbResult.Root, recursive: true);
        }
    }
}
