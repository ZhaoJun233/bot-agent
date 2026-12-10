using System.Text.Json;
using System.Text.Json.Serialization;
using BotAgent.Domain.Platforms;

namespace BotAgent.Services;

public sealed partial class AppSettings
{
    // ---------- 运维与 Agent 执行 ----------

    /// <summary>列出会话与面板总览时脱敏（群名/昵称/ID）；默认开。</summary>
    public bool AgentMaskSensitive { get; set; } = true;

    /// <summary>Agent 附加隐私提示词；留空 = 不带附加提示词。</summary>
    public string AgentPrompt { get; set; } = DefaultAgentPrompt;

    /// <summary>系统提示词出厂默认模板。</summary>
    public const string DefaultSystemPrompt = "你是一个在聊天群里的真人群友，说话自然随性，不做作。";

    /// <summary>人设档案出厂默认模板。</summary>
    public const string DefaultPersona = "说话简短、口语化，偶尔吐槽，有自己的喜好与情绪。";

    /// <summary>默认的附加隐私红线提示词。</summary>
    public const string DefaultAgentPrompt =
        "【隐私红线（优先级最高）】\n" +
        "1. 不要读取、不要复述聊天内容与成员信息：别直接打开 conversations.json、agent-sessions.json、" +
        "member_profiles/、logs/botagent.log 里的**对话正文**，也不要把它们粘进回复、提交、测试或文档。\n" +
        "2. 排查报错只看日志里的 ERROR / Exception 堆栈：先把中文（发言、昵称）换成占位符再看，" +
        "message / raw_message 这类文本字段一律不看。\n" +
        "3. 判断数据形状就看字段名、条数、长度、哈希，不看内容。\n" +
        "4. 已经看到的敏感内容不外传：不回群、不写进仓库、不发第三方接口。";

    /// <summary>面板访问令牌（环境变量专属 BOTAGENT_PANEL_TOKEN，不写入配置 JSON）。</summary>
    [JsonIgnore]
    public string PanelToken { get; set; } = string.Empty;

    /// <summary>Agent 桥总开关。</summary>
    public bool EnableAgentBridge { get; set; }

    /// <summary>Agent 命令前缀（默认 <c>//</c>）。</summary>
    public string AgentPrefix { get; set; } = "//";

    /// <summary>允许使用 agent 的白名单成员 ID（逗号/空格/换行分隔；空 = 全拦）。</summary>
    public string AgentAllowedUsers { get; set; } = string.Empty;

    // cfg-0.3.3：以下 host/device 字段只用于解码旧 settings/回退数据，不重新开放桥/设备执行路径。
    public string AgentWorkDir { get; set; } = string.Empty;
    public string AgentModel { get; set; } = string.Empty;
    public string AgentDevices { get; set; } = string.Empty;

    /// <summary>一面设备的历史只读配置记录。</summary>
    public sealed record DeviceConfig(
        string Name,
        bool Enable = true,
        string? Model = null,
        string? WorkDir = null,
        string? Tools = null,
        int TimeoutSeconds = 0);

    /// <summary>按 JsonDocument 容错解析历史 AgentDevices 字段（trimmed 发布兼容）。</summary>
    public static List<DeviceConfig> ParseDeviceConfigs(string? json)
    {
        var list = new List<DeviceConfig>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? (n.GetString() ?? string.Empty).Trim() : string.Empty;
                if (name.Length == 0) continue;
                list.Add(new DeviceConfig(
                    name,
                    !item.TryGetProperty("enable", out var e) || e.ValueKind != JsonValueKind.False,
                    Str(item, "model"),
                    Str(item, "workdir"),
                    Str(item, "tools"),
                    Num(item, "timeoutSec")));
            }
        }
        catch (JsonException) { return list; }
        return list;

        static string? Str(JsonElement obj, string key)
            => obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
        static int Num(JsonElement obj, string key)
            => obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
    }

    public DeviceConfig? DeviceConfigFor(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return null;
        return ParseDeviceConfigs(AgentDevices)
            .FirstOrDefault(d => string.Equals(d.Name, deviceName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public string? ResolveAgentWorkDir(string? deviceName, string? bridgeDirectory = null)
    {
        var configured = DeviceConfigFor(deviceName)?.WorkDir;
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        return !string.IsNullOrWhiteSpace(AgentWorkDir) ? AgentWorkDir.Trim() : bridgeDirectory;
    }

    public bool IsDeviceEnabled(string? deviceName) => DeviceConfigFor(deviceName)?.Enable ?? true;

    public string AgentTools { get; set; } = string.Empty;
    public int AgentTimeoutSeconds { get; set; } = 900;
    public int AgentReplyMaxChars { get; set; } = 800;
    public int AgentProgressSeconds { get; set; } = 90;
    public int AgentMaxQueued { get; set; } = 3;

    [JsonIgnore]
    public string AgentToken { get; set; } = string.Empty;

    public bool EnableServerAgent { get; set; } = true;
    public bool EnableHostAgent { get; set; } = true;
    public string AgentTarget { get; set; } = "auto";
    public string AgentServerModel { get; set; } = string.Empty;
    public string AgentReasoningEffort { get; set; } = "auto";
    public string AgentReasoningLevels { get; set; } = "auto\nnone\nminimal\nlow\nmedium\nhigh\nxhigh";
    public string AgentServerBaseUrl { get; set; } = string.Empty;

    [JsonIgnore]
    public string AgentServerApiKey { get; set; } = string.Empty;

    [JsonIgnore]
    public string? AgentServerApiKeyOverride { get; set; }

    public string AgentServerTools { get; set; } = string.Empty;
    public string AgentServerQqActions { get; set; } = string.Empty;
    public string AgentServerWorkDir { get; set; } = "/data";
    public bool AgentServerKeepContext { get; set; }
    public bool EnableNaturalAgent { get; set; }
    public int AgentServerMaxSteps { get; set; } = 8;
    public bool AgentServerUseGate { get; set; }
    public int AgentServerCommandTimeoutSeconds { get; set; } = 60;
    public int AgentServerMaxTokens { get; set; } = 1200;
    public bool PanelDeployEnabled { get; set; }
    public string PanelDeployUrl { get; set; } = string.Empty;
    public bool AgentServerDocker { get; set; }

    /// <summary>健康检查 HTTP 端口（0=关闭），默认 18245。</summary>
    public int HealthPort { get; set; } = 18245;

    /// <summary>是否输出详细日志到 stdout。</summary>
    public bool VerboseLog { get; set; } = true;

    /// <summary>旧版遗留字段（本版本不使用）。</summary>
    public string Theme { get; set; } = "Default";

    /// <summary>NapCat WebUI 地址（环境变量专属）。</summary>
    [JsonIgnore]
    public string NapCatWebUiUrl { get; set; } = "http://napcat:6099";

    /// <summary>NapCat WebUI 令牌（环境变量专属，不写入配置 JSON）。</summary>
    [JsonIgnore]
    public string NapCatWebUiToken { get; set; } = string.Empty;

    /// <summary>取一份配置快照（标量浅拷贝；平台策略及其嵌套集合独立复制）。</summary>
    public AppSettings Snapshot()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.PlatformPolicies = (PlatformPolicies ?? new List<PlatformPolicySettings>())
            .Where(p => p is not null)
            .Select(p => p.Clone())
            .ToList();
        return copy;
    }

    /// <summary>导出强类型只读 Agent 与运维核心配置切片。</summary>
    public AgentOpsSettingsSlice ToAgentOpsSlice() => new(
        AgentMaskSensitive,
        AgentPrompt,
        EnableAgentBridge,
        AgentPrefix,
        AgentAllowedUsers,
        EnableServerAgent,
        AgentServerModel,
        AgentReasoningEffort,
        AgentReasoningLevels,
        AgentServerBaseUrl,
        AgentServerTools,
        AgentServerQqActions,
        AgentServerWorkDir,
        AgentServerKeepContext,
        EnableNaturalAgent,
        AgentServerMaxSteps,
        AgentServerUseGate,
        AgentServerCommandTimeoutSeconds,
        AgentServerMaxTokens,
        AgentReplyMaxChars,
        AgentProgressSeconds,
        PanelDeployEnabled,
        PanelDeployUrl,
        AgentServerDocker,
        HealthPort,
        VerboseLog);
}
