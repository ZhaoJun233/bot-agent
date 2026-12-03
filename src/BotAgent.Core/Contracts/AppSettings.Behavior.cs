namespace BotAgent.Services;

public sealed partial class AppSettings
{
    // ---------- 行为与对话节奏 ----------

    /// <summary>普通群聊插话的真实参与概率，单位百分比，范围 0–100；明确请求豁免。</summary>
    public int GroupInterjectionProbability { get; set; } = 20;

    /// <summary>群内任一次完整机器人聊天回复最后一段成功发完后的主动插话冷却秒数，范围 0–3600。</summary>
    public int GroupInterjectionCooldownSeconds { get; set; } = 30;

    /// <summary>同一成员群聊连续输入的安静等待秒数，范围 0–30。</summary>
    public int GroupContinuationWaitSeconds { get; set; } = 3;

    /// <summary>私聊连续输入的安静等待秒数，范围 0–30。</summary>
    public double PrivateContinuationWaitSeconds { get; set; } = 1.5;

    /// <summary>发言适合度阈值（0-100）：模型评分低于此值则沉默，默认 10。</summary>
    public int SuitabilityThreshold { get; set; } = 10;

    /// <summary>场景预设：<c>on-demand</c> / <c>research</c> / <c>social</c>；留空 = 跟随现有开关（未知值 Fail-Closed）。</summary>
    public string ScenarioPreset { get; set; } = string.Empty;

    /// <summary>人在回路的审批：默认关。</summary>
    public bool EnableApprovals { get; set; }

    /// <summary>审批人名单（逗号/空格分隔；留空 = 只认群主/管理员）。</summary>
    public string ApprovalApprovers { get; set; } = string.Empty;

    /// <summary>允许提问（<c>action=ask</c>）：默认关。</summary>
    public bool EnableQuestions { get; set; }

    /// <summary>模型人设档案（可选，定义机器人角色的性格/说话风格）。</summary>
    public string BotPersona { get; set; } = string.Empty;

    /// <summary>是否开启 AI 自动回复（容器里无人点按钮，故用配置控制）。</summary>
    public bool AiModeEnabled { get; set; } = true;

    /// <summary>长回复按句末标点分句发送（更像真人打字）。</summary>
    public bool SplitReplies { get; set; } = true;

    /// <summary>主动开口（陪伴感）：群聊安静且满足冷却/概率等多道守卫时生效。</summary>
    public bool EnableProactive { get; set; } = true;

    /// <summary>群里要安静多久才算“安静下来”（秒）：默认 120。</summary>
    public int ProactiveQuietSeconds { get; set; } = 120;

    /// <summary>把群友消息里的“括号旁白”标注成 <c>〔旁白：…〕</c>，纯旁白不单独触发回复。</summary>
    public bool IgnoreBracketMessages { get; set; }

    /// <summary>禁止回复夹带动作/心理描写，发送前仅剥除确认的动作旁白。</summary>
    public bool FilterActionNarration { get; set; }

    /// <summary>分段发送时每段之间的时间基准（毫秒）。</summary>
    public int SegmentDelayMs { get; set; } = 700;

    /// <summary>给模型的最大上下文消息条数。</summary>
    public int MaxContextMessages { get; set; } = 200;

    /// <summary>单个会话在内存/磁盘保留的消息条数（超出部分归档到 archive/*.jsonl）。</summary>
    public int MaxMessagesPerConversation { get; set; } = 500;

    /// <summary>同时向模型发起的最大请求数（按会话串行、跨会话并发）。</summary>
    public int MaxConcurrentReplies { get; set; } = 2;

    /// <summary>
    /// **聊天**这一路的有限步进循环上限：默认 **1** = 一次模型调用 + 一轮动作，
    /// 面板可调 2~3 允许先做只读工具再续问；上限 3。
    /// </summary>
    public int MaxAgentSteps { get; set; } = 1;

    /// <summary>导出强类型只读核心行为配置切片。</summary>
    public BehaviorSettingsSlice ToBehaviorSlice() => new(
        GroupInterjectionProbability,
        GroupInterjectionCooldownSeconds,
        GroupContinuationWaitSeconds,
        PrivateContinuationWaitSeconds,
        SuitabilityThreshold,
        ScenarioPreset,
        EnableApprovals,
        ApprovalApprovers,
        EnableQuestions,
        BotPersona,
        AiModeEnabled,
        SplitReplies,
        EnableProactive,
        ProactiveQuietSeconds,
        IgnoreBracketMessages,
        FilterActionNarration,
        SegmentDelayMs,
        MaxContextMessages,
        MaxMessagesPerConversation,
        MaxConcurrentReplies,
        MaxAgentSteps);
}
