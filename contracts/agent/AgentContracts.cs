using BotAgent.Domain.Plugins;

namespace BotAgent.Services.Agent;

/// <summary>Admission decision separating QQ owner/allowlist admission from Web control-plane admission.</summary>
public sealed record AgentAdmissionDecision(bool Allowed, string ReasonCode);

/// <summary>
/// Generation-bound agent command admission, recovery key resolution, and tool allowlist policy
/// owned by <c>system.agent</c>. Task approval receipts and durable ledgers stay host-owned.
/// </summary>
public interface IAgentRuntimeContribution : IPluginContribution
{
    AgentAdmissionDecision EvaluateAdmission(string channelKind, bool isOwner, bool isAllowedUser, bool isWebSession);

    string ResolveRecoveryKey(string? originalKey, string fallbackKey);

    string[] FilterAllowedTools(IReadOnlyList<string> configuredTools, bool dockerSwitchEnabled, bool dockerAvailable);
}

/// <summary>
/// Generation-bound MCP and Python tool-source lease discovery contribution
/// owned by <c>system.mcp-tools</c>.
/// </summary>
public interface IMcpToolsContribution : IPluginContribution
{
    bool ValidateToolSourceName(string serverName);

    string[] MergeToolSources(IEnumerable<string> configuredServers, IEnumerable<string> pluginPythonSources);
}

public sealed record ExecutionTargetDescriptor(
    string TargetId,
    string Kind,
    string DisplayName,
    bool SupportsAsyncProcess,
    bool SupportsEditFile);

/// <summary>向 Agent 暴露附加执行目标元信息（由 system.agent 或扩展执行包实现）。</summary>
public interface IExecutionTargetDescriptor : IPluginContribution
{
    IReadOnlyList<ExecutionTargetDescriptor> DescribeTargets();
}

public sealed record SkillContributionItem(
    string SkillId,
    string Name,
    string Description,
    string Scope,
    string EntryPath);

/// <summary>由受信任插件声明只读内置技能目录条目（遵循 Q6 分级信任边界）。</summary>
public interface ISkillProviderContribution : IPluginContribution
{
    IReadOnlyList<SkillContributionItem> GetDeclaredSkills();
}

/// <summary>可选覆盖默认留存/并发配额上限（仅允许收窄，不允许突破宿主全局硬顶）。</summary>
public interface IAgentSessionPolicyContribution : IPluginContribution
{
    int? MaxStepsCap => null;
    int? MaxActiveSubagentsCap => null;
}
