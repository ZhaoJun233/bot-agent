using System.Collections;
using System.Text;
using BotAgent.Services;

namespace BotAgent.Host;

/// <summary>
/// 启动期 Fail-Closed 旧名守卫（ADR-0017 Q2）：
/// 仅检查环境变量名与磁盘文件存在性，严禁读取或回显任何环境变量值或密钥明文。
/// </summary>
internal static class StartupLegacyNamingGuard
{
    private const string LegacyPrefix = "QQCHAT_";

    private static readonly Dictionary<string, string> NonMechanicalEnvMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QQCHAT_ONEBOT_PROTOCOL"] = "BOTAGENT_QQ_ONEBOT_PROTOCOL",
        ["QQCHAT_ONEBOT_URL"] = "BOTAGENT_QQ_ONEBOT_URL",
        ["QQCHAT_ONEBOT_ADDRESS"] = "BOTAGENT_QQ_ONEBOT_URL",
        ["QQCHAT_ONEBOT_TOKEN"] = "BOTAGENT_QQ_ONEBOT_TOKEN",
        ["QQCHAT_UIN"] = "BOTAGENT_QQ_UIN",
        ["QQCHAT_QUICK_LOGIN_UIN"] = "BOTAGENT_QQ_UIN",
        ["QQCHAT_BOT_DLL"] = "BOTAGENT_HEADLESS_DLL",
    };

    private static readonly HashSet<string> DeadEnvVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "QQCHAT_DISABLE_PANEL_AUTH",
        "QQCHAT_TLS_CERT",
        "QQCHAT_TLS_KEY",
        "QQCHAT_AGENT_TARGET",
    };

    // Keep exact parity with tools/migrate-env-to-botagent.py (35 canonical + 108 new + 3 tool suffixes).
    private static readonly HashSet<string> MechanicalSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATA_DIR", "LOG_FILE", "VERBOSE", "API_KEY", "BASE_URL", "MODEL", "MODEL_TIMEOUT_SECONDS",
        "FAST_MODEL", "FAST_REPLY", "ALLOW_PRIVATE_IMAGE_HOSTS", "HEALTH_PORT", "HEALTH_BIND",
        "PANEL_TOKEN", "AGENT_TOKEN", "AGENT_SERVER_KEY", "NAPCAT_WEBUI_URL", "NAPCAT_WEBUI_TOKEN",
        "OFFICIAL", "OFFICIAL_APP_SECRET", "FEISHU", "FEISHU_APP_ID", "FEISHU_APP_SECRET",
        "FEISHU_ENCRYPT_KEY", "FEISHU_VERIFICATION_TOKEN", "FEISHU_WHITELIST", "FEISHU_API_BASE",
        "VOICE_EMOTION", "PLUGIN_CATALOG_URL", "PYTHON_EXECUTABLE", "EXECUTION_NODES_ENABLED",
        "EXECUTION_NODE_SERVER_PIN", "ZBA_TOKEN", "ZBA_READ_TOKEN", "ZBA_ALLOW_LOOPBACK", "ZBA_URL",
        "PANEL_PASSWORD", "PANEL_DEPLOY", "PANEL_DEPLOY_URL", "LOCAL_CHANNEL_IDS",
        "HEALTH_REPORT", "HEALTH_REPORT_TIME", "HEALTH_REPORT_TO",
        "PERSONA", "AI_MODE", "MAX_TOKENS", "MAX_CONTEXT", "MAX_MESSAGES", "CONCURRENCY",
        "WHITELIST", "WHITELIST_GROUPS", "WHITELIST_PRIVATES",
        "GROUP_INTERJECTION_PROBABILITY", "GROUP_INTERJECTION_COOLDOWN",
        "GROUP_CONTINUATION_WAIT", "PRIVATE_CONTINUATION_WAIT", "SUITABILITY_THRESHOLD",
        "ADAPTIVE_SAMPLING", "RATIONAL_TEMP", "RATIONAL_TOP_P", "EMOTIONAL_TEMP", "EMOTIONAL_TOP_P",
        "DEFAULT_TEMP", "DEFAULT_TOP_P", "QUESTIONS", "SPLIT_REPLIES", "PROACTIVE", "PROACTIVE_QUIET",
        "IGNORE_BRACKETS", "FILTER_ACTION_NARRATION", "SEGMENT_DELAY_MS",
        "PROFILE_LOOKUP", "PROFILE_LINES", "PROFILE_CHARS", "PROFILE_SUMMARY",
        "PROFILE_SUMMARY_THRESHOLD", "PROFILE_SUMMARY_CHARS", "PROFILE_SUMMARY_INTERVAL",
        "STICKERS", "STICKER_MAX", "STICKER_CANDIDATES", "STICKER_CURATE_INTERVAL", "STICKER_COOLDOWN",
        "ENABLE_POKE", "POKE_COOLDOWN", "MOOD_TTL",
        "ENABLE_MUSIC", "MUSIC_LISTEN_COOLDOWN", "MUSIC_MODEL", "MUSIC_SEND_AUDIO",
        "MUSIC_AUDIO_MAX_KB", "MUSIC_SOURCES", "MUSIC_BITRATE", "MUSIC_MAX_MB",
        "MUSIC_ANALYSIS_SECONDS", "MUSIC_LIBRARY_MAX", "MUSIC_NOTE_TTL_DAYS", "MUSIC_KEEP_AUDIO",
        "NETEASE_BASE_URL", "NETEASE_COOKIE",
        "ENABLE_VOICE", "VOICE", "VOICE_SPEED", "VOICE_PITCH", "VOICE_VOL", "VOICE_MAX_CHARS", "TTS_URL",
        "LINK_PREVIEW", "LINK_PREVIEW_TIMEOUT", "LINK_PREVIEW_MAX", "WEB_SEARCH", "SEARCH_USE_MODEL",
        "SEARCH_SOURCES", "SEARCH_MAX_RESULTS", "SEARCH_COOLDOWN", "SEARCH_TIMEOUT", "SEARCH_READ_CHARS",
        "OFFICIAL_APP_ID", "OFFICIAL_SANDBOX", "OFFICIAL_WHITELIST_GROUPS", "OFFICIAL_WHITELIST_PRIVATES",
        "OFFICIAL_API_BASE", "OFFICIAL_TOKEN_URL", "FEISHU_WHITELIST_PRIVATES",
        "AGENT", "AGENT_PREFIX", "AGENT_USERS", "AGENT_REPLY_CHARS", "AGENT_PROGRESS", "AGENT_MASK",
        "AGENT_PROMPT", "NATURAL_AGENT", "MAX_AGENT_STEPS", "AGENT_SERVER", "AGENT_SERVER_TOOLS",
        "AGENT_SERVER_QQ_ACTIONS", "AGENT_SERVER_MODEL", "AGENT_SERVER_URL", "AGENT_SERVER_WORKDIR",
        "AGENT_SERVER_CONTEXT", "AGENT_SERVER_DOCKER", "AGENT_SERVER_STEPS", "AGENT_SERVER_GATE",
        "AGENT_SERVER_CMD_TIMEOUT",
        "IT_ONLY", "SRC_ROOT", "EVAL_OUTPUT_DIR",
    };

    internal static int CheckAndReport(TextWriter? errorWriter = null)
    {
        var keys = new List<string>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
            {
                keys.Add(key);
            }
        }

        var report = Evaluate(keys, AppPaths.PeekRuntimeRoot());
        if (report is null)
        {
            return 0;
        }

        (errorWriter ?? Console.Error).WriteLine(report);
        return 2;
    }

    internal static string? Evaluate(IEnumerable<string> environmentKeys, string runtimeRoot)
    {
        var legacyKeys = environmentKeys
            .Where(k => k.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var dataDir = Path.Combine(Path.GetFullPath(runtimeRoot), "data");
        var canonicalDb = Path.Combine(dataDir, "botagent.db");
        var legacyDb = Path.Combine(dataDir, "qqchat.db");
        var orphanLegacyDb = !new FileInfo(canonicalDb).Exists && new FileInfo(legacyDb).Exists;

        if (legacyKeys.Length == 0 && !orphanLegacyDb)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("[StartupGuard] 检测到已退役的旧命名配置，已按 Fail-Closed 策略拒绝启动（ADR-0017）：");
        AppendLegacyKeyGuidance(sb, legacyKeys);
        AppendLegacyDatabaseGuidance(sb, orphanLegacyDb, canonicalDb, legacyDb);
        sb.AppendLine("一键迁移命令：");
        sb.AppendLine($"  python3 tools/migrate-env-to-botagent.py --env .env --data-dir \"{runtimeRoot}\" --dry-run");
        sb.Append($"  python3 tools/migrate-env-to-botagent.py --env .env --data-dir \"{runtimeRoot}\" --in-place");
        return sb.ToString();
    }

    internal static string DescribeTarget(string legacyKey)
    {
        if (DeadEnvVars.Contains(legacyKey))
        {
            return "(已废弃死变量，请删除)";
        }

        if (NonMechanicalEnvMap.TryGetValue(legacyKey, out var direct))
        {
            return direct;
        }

        if (legacyKey.EndsWith("_FILE", StringComparison.OrdinalIgnoreCase) && legacyKey.Length > 12)
        {
            var baseKey = legacyKey[..^5];
            if (NonMechanicalEnvMap.TryGetValue(baseKey, out var mappedBase))
            {
                return mappedBase + "_FILE";
            }

            if (IsKnownMechanicalKey(baseKey))
            {
                return "BOTAGENT_" + baseKey[LegacyPrefix.Length..].ToUpperInvariant() + "_FILE";
            }
        }

        if (IsKnownMechanicalKey(legacyKey))
        {
            return "BOTAGENT_" + legacyKey[LegacyPrefix.Length..].ToUpperInvariant();
        }

        return "(未知旧变量，请核对后改用对应 BOTAGENT_* 或删除)";
    }

    private static bool IsKnownMechanicalKey(string key) =>
        key.Length > LegacyPrefix.Length
        && MechanicalSuffixes.Contains(key[LegacyPrefix.Length..]);

    private static void AppendLegacyKeyGuidance(StringBuilder sb, string[] legacyKeys)
    {
        if (legacyKeys.Length == 0)
        {
            return;
        }

        sb.AppendLine("1. 发现旧环境变量（仅展示变量名，不输出值）：");
        foreach (var key in legacyKeys)
        {
            sb.AppendLine($"   - {key} -> {DescribeTarget(key)}");
        }
    }

    private static void AppendLegacyDatabaseGuidance(
        StringBuilder sb, bool orphanLegacyDb, string canonicalDb, string legacyDb)
    {
        if (!orphanLegacyDb)
        {
            return;
        }

        sb.AppendLine($"2. 发现孤立旧数据库文件：{legacyDb}");
        sb.AppendLine($"   请先停止写入，备份该文件并重命名为：{canonicalDb}");
    }
}
