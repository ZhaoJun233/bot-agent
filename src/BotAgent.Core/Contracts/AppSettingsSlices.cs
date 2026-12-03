using BotAgent.Domain.Reply;

namespace BotAgent.Services;

/// <summary>主模型与自适应采样核心配置切片（强类型只读视图）。</summary>
public sealed record ModelSettingsSlice(
    string ModelBaseUrl,
    string Model,
    bool FastReply,
    string FastModel,
    string ReplyModel,
    int MaxTokens,
    string ThinkingBudget,
    string ThinkingCustomBudget,
    string FastThinkingBudget,
    string FastThinkingCustomBudget,
    AdaptiveSamplingConfig Sampling);

/// <summary>回复节奏、群聊行为、审批与上下文核心配置切片（强类型只读视图）。</summary>
public sealed record BehaviorSettingsSlice(
    int GroupInterjectionProbability,
    int GroupInterjectionCooldownSeconds,
    int GroupContinuationWaitSeconds,
    double PrivateContinuationWaitSeconds,
    int SuitabilityThreshold,
    string ScenarioPreset,
    bool EnableApprovals,
    string ApprovalApprovers,
    bool EnableQuestions,
    string BotPersona,
    bool AiModeEnabled,
    bool SplitReplies,
    bool EnableProactive,
    int ProactiveQuietSeconds,
    bool IgnoreBracketMessages,
    bool FilterActionNarration,
    int SegmentDelayMs,
    int MaxContextMessages,
    int MaxMessagesPerConversation,
    int MaxConcurrentReplies,
    int MaxAgentSteps);

/// <summary>运维、Agent 执行器与部署核心配置切片（强类型只读视图）。</summary>
public sealed record AgentOpsSettingsSlice(
    bool AgentMaskSensitive,
    string AgentPrompt,
    bool EnableAgentBridge,
    string AgentPrefix,
    string AgentAllowedUsers,
    bool EnableServerAgent,
    string AgentServerModel,
    string AgentReasoningEffort,
    string AgentReasoningLevels,
    string AgentServerBaseUrl,
    string AgentServerTools,
    string AgentServerQqActions,
    string AgentServerWorkDir,
    bool AgentServerKeepContext,
    bool EnableNaturalAgent,
    int AgentServerMaxSteps,
    bool AgentServerUseGate,
    int AgentServerCommandTimeoutSeconds,
    int AgentServerMaxTokens,
    int AgentReplyMaxChars,
    int AgentProgressSeconds,
    bool PanelDeployEnabled,
    string PanelDeployUrl,
    bool AgentServerDocker,
    int HealthPort,
    bool VerboseLog);
