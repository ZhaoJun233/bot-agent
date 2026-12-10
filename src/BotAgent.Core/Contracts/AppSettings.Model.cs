using System.Text.Json.Serialization;
using BotAgent.Domain.Platforms;

namespace BotAgent.Services;

/// <summary>
/// 机器人配置（headless）。
/// 字段与旧版 <c>settings.json</c> 兼容：老的 runtime/data/settings.json 直接挂进容器即可复用。
///
/// ⚠ 所有权规则（避免“改了却没生效”）：
///   • **密钥**（ApiKey / OneBotToken / PanelToken）：只从环境变量读，**不落盘**，因此不进 settings.json。
///     好处：配置文件可以随便备份/分享/贴日志，不会泄密。
///   • **基础设施**（模型地址、模型名、OneBot 地址、端口…）：环境变量始终覆盖。
///   • **行为**（人设、白名单、阈值、限流…）：settings.json 是唯一所有者；环境变量只在首次部署当种子。
/// </summary>
public sealed partial class AppSettings : global::BotAgent.Platforms.PlatformOptions
{
    // ---------- Agent 大脑（OpenAI 兼容） ----------

    public string ModelBaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>模型密钥。环境变量专属（BOTAGENT_API_KEY），不写入 settings.json。</summary>
    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = "gpt-4o-mini";

    /// <summary>面板里改过的模型端点；空 = 用环境变量 BOTAGENT_BASE_URL。</summary>
    public string? ModelBaseUrlOverride { get; set; }

    /// <summary>面板里改过的模型名；空 = 用环境变量 BOTAGENT_MODEL。</summary>
    public string? ModelOverride { get; set; }

    /// <summary>
    /// 快速回复档（面板开关）：开 = 聊天回复改用 <see cref="FastModel"/>（轻量模型）。
    /// 只影响聊天回复这一路；后台摘要/画像/表情包描述仍用主模型。
    /// </summary>
    public bool FastReply { get; set; }

    /// <summary>快速档用哪个模型（面板可改）。留空 = 快速档不生效（仍旧用主模型）。</summary>
    public string FastModel { get; set; } = string.Empty;

    /// <summary>聊天回复实际发给模型的名字：快速档开且填了模型 → 用它，否则主模型。</summary>
    [JsonIgnore]
    public string ReplyModel =>
        FastReply && !string.IsNullOrWhiteSpace(FastModel) ? FastModel.Trim() : Model;

    /// <summary>面板里填的 API Key（不落 settings.json，单独存 secrets 表）。</summary>
    [JsonIgnore]
    public string? ApiKeyOverride { get; set; }

    public int MaxTokens { get; set; } = 2048;

    /// <summary>主模型思考深度：off / low / medium / high / xhigh，默认 medium。</summary>
    public string ThinkingBudget { get; set; } = "medium";

    /// <summary>主模型自定义思考深度/预算（当 ThinkingBudget 为 custom 时生效）。</summary>
    public string ThinkingCustomBudget { get; set; } = "4096";

    /// <summary>快速档模型思考深度预设：off / low / medium / high / xhigh / custom，默认 low。</summary>
    public string FastThinkingBudget { get; set; } = "low";

    /// <summary>快速档模型自定义思考深度/预算（当 FastThinkingBudget 为 custom 时生效）。</summary>
    public string FastThinkingCustomBudget { get; set; } = "1024";

    /// <summary>解析当前生效的思考程度档位与 Token 预算（可指定是否为快速档模型）。</summary>
    public (string Effort, int BudgetTokens) ResolveThinkingBudget(bool isFastModel = false)
        => BotAgent.Model.ThinkingBudgetResolver.ResolveBudget(
            isFastModel ? FastThinkingBudget : ThinkingBudget,
            isFastModel ? FastThinkingCustomBudget : ThinkingCustomBudget, isFastModel);

    /// <summary>解析快速档模型生效的思考程度档位与 Token 预算。</summary>
    public (string Effort, int BudgetTokens) ResolveFastThinkingBudget() => ResolveThinkingBudget(isFastModel: true);

    // ---------- 自适应采样超参数 (理性/感性动态温度与 top_p) ----------
    /// <summary>是否开启动态自适应采样（理性问题降温提准确率，感性互动升温保灵动）。默认开。</summary>
    public bool AdaptiveSamplingEnabled { get; set; } = true;
    /// <summary>理性问题目标温度（0.0 ~ 2.0），默认 0.3。</summary>
    public double RationalTemperature { get; set; } = 0.3;
    /// <summary>理性问题收窄采样 Top_P（0.0 ~ 1.0），默认 0.3。</summary>
    public double RationalTopP { get; set; } = 0.3;
    /// <summary>感性互动目标温度（0.0 ~ 2.0），默认 0.85。</summary>
    public double EmotionalTemperature { get; set; } = 0.85;
    /// <summary>感性互动放宽采样 Top_P（0.0 ~ 1.0），默认 0.9。</summary>
    public double EmotionalTopP { get; set; } = 0.9;
    /// <summary>基准默认温度（未开自适应或中性时的温度），默认 0.7。</summary>
    public double DefaultTemperature { get; set; } = 0.7;
    /// <summary>基准默认 Top_P（未开自适应或中性时），默认 0.85。</summary>
    public double DefaultTopP { get; set; } = 0.85;

    /// <summary>构造当前生效的自适应采样配置契约。</summary>
    public Domain.Reply.AdaptiveSamplingConfig ToSamplingConfig() => new(
        AdaptiveSamplingEnabled,
        RationalTemperature,
        RationalTopP,
        EmotionalTemperature,
        EmotionalTopP,
        DefaultTemperature,
        DefaultTopP);

    /// <summary>导出强类型只读模型与采样切片。</summary>
    public ModelSettingsSlice ToModelSlice() => new(
        ModelBaseUrl,
        Model,
        FastReply,
        FastModel,
        ReplyModel,
        MaxTokens,
        ThinkingBudget,
        ThinkingCustomBudget,
        FastThinkingBudget,
        FastThinkingCustomBudget,
        ToSamplingConfig());
}
