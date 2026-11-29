using System;
using System.Collections.Generic;
using System.Linq;
using BotAgent.Services.Tools;

namespace BotAgent.Domain.Permissions;

/// <summary>
/// 普通群聊这一路**实际能力**的服务端集合（V3 §9.1 / §9.3）。
///
/// 为什么要有它：聊天回复本来就带着几个“动作”（联网查、发语音、表情包、戳一戳、点歌），
/// 以前这些开关散落在 <c>GenerateReplyAsync</c> 的各个 <c>if</c> 里。这里把它们收成
/// **一份服务端策略快照 + 一张登记表**，判定统一走 <see cref="ToolGate" />，
/// 于是“模型/网页/模板能不能扩大权限”这件事变成可测的（而不是靠读代码数 if）。
///
/// 兼容红线（V3 §5.3）：**没配场景时与改造前逐字一致** ——
/// 白名单直接由现有开关拼出来，预算无限、不需要审批。
/// 只有在面板里显式填了场景名，预设白名单才生效；而且预设只能**收紧**，不能把面板关掉的能力打开。
/// </summary>
public sealed class ChatCapabilitySet
{
    /// <summary>
    /// 聊天这一路允许登记的能力（高风险类别**不登记**，于是连“未知工具”都算不上）。
    /// 2026-09-24（批次 A）：条目本体搬去 <see cref="Domain.Tools.ChatToolSpecs" />（升格成 ToolSpec），
    /// 这里保留原名与顺序，于是既有调用点一行都不用改。
    /// </summary>
    public static readonly ToolRegistry DefaultRegistry = Domain.Tools.ChatToolSpecs.DefaultRegistry;

    public ToolRegistry Registry { get; }

    public ToolPolicy Policy { get; }
    public ChatToolCatalog Catalog { get; }

    private ChatCapabilitySet(ToolRegistry registry, ToolPolicy policy, ChatToolCatalog catalog)
    {
        Registry = registry;
        Policy = policy;
        Catalog = catalog;
    }

    /// <summary>场景名（空 = 跟随现有开关，即改造前的行为）。</summary>
    public string Scenario { get; private init; } = string.Empty;

    /// <summary>本集合的“一票否决”集合：这次没开的能力，任何模板/模型输出都开不出来。</summary>
    public static ChatCapabilitySet FromSwitches(
        bool enableWebSearch,
        bool enableMusic,
        bool enableVoice,
        bool enableStickers,
        bool enablePoke,
        string? scenario,
        int policyVersion = 1,
        bool approvalsEnabled = false,
        bool questionsEnabled = false,
        ChatToolCatalog? catalog = null,
        bool enableDocuments = false,
        bool enableDigest = false,
        bool enableKnowledge = false,
        bool enableExternalMcpRead = true,
        bool enableScheduler = false,
        bool enablePersonalTodo = false)
    {
        catalog ??= ChatToolCatalog.Builtin;
        var registry = new ToolRegistry();
        foreach (var spec in catalog.Specs) registry.Register(spec);
        // #115：id→开关 的表只留一份（ToolSpec.FeatureKey + ToolSwitches），这里不再抄第二份。
        var switches = new Domain.Tools.ToolSwitchState(
            enableWebSearch, enableMusic, enableVoice, enableStickers, enablePoke,
            Approvals: approvalsEnabled, Questions: questionsEnabled,
            Documents: enableDocuments, Digest: enableDigest, Knowledge: enableKnowledge,
            Scheduler: enableScheduler, PersonalTodo: enablePersonalTodo);
        bool SwitchAllows(string id)
            => catalog.Find(id) is { } spec && !ToolDescriptor.AlwaysDenied(spec.Category)
                && Domain.Tools.ToolSwitches.Enabled(spec, switches)
                && !(spec.Origin == Domain.Tools.ToolOrigin.Mcp && spec.ReadOnly && !enableExternalMcpRead)
                && !(!spec.ReadOnly && spec.Origin == Domain.Tools.ToolOrigin.Plugin && !approvalsEnabled);

        var realApprovableIds = catalog.Specs
            .Where(s => !s.ReadOnly
                && !ToolDescriptor.AlwaysDenied(s.Category)
                && !string.Equals(s.Id, ApprovalFlow.FixedToolId, StringComparison.Ordinal)
                && (s.FeatureKey == Domain.Tools.ToolFeature.Approval
                    || (approvalsEnabled && SwitchAllows(s.Id)
                        && (s.FeatureKey is Domain.Tools.ToolFeature.Scheduler
                            or Domain.Tools.ToolFeature.PersonalTodo
                            or Domain.Tools.ToolFeature.Knowledge
                            || Domain.Tools.ToolSwitches.IsCustomPluginFeature(s)))))
            .Select(s => s.Id)
            .ToArray();

        var token = (scenario ?? string.Empty).Trim().ToLowerInvariant();
        if (token.Length == 0)
        {
            // 审批假工具与「提问」也由各自的 FeatureKey（approval / question）决定是否入名单：
            // 开关关时它们不在 allowed 里，开了才进 —— 与改造前两条 if 逐字等价（#115 收进元数据）。
            var allowed = registry.Ids.Where(SwitchAllows).ToHashSet(StringComparer.Ordinal);
            var requiredTools = approvalsEnabled
                ? new HashSet<string>(realApprovableIds, StringComparer.Ordinal) { ApprovalFlow.FixedToolId }
                : null;
            var approvableTools = approvalsEnabled && realApprovableIds.Length > 0
                ? new HashSet<string>(realApprovableIds, StringComparer.Ordinal)
                : null;

            return new ChatCapabilitySet(
                registry,
                new ToolPolicy(
                    allowed,
                    MaxCallsPerRun: int.MaxValue,   // 沿用旧行为：一轮里可以同时触发多个动作
                    ApprovableCategories: approvalsEnabled
                        ? new HashSet<ToolCategory> { ToolCategory.SendMessage }
                        : new HashSet<ToolCategory>(),
                    PolicyVersion: policyVersion,
                    // **显式空集** = 明确“这个类别不需要审批” → 与改造前逐字一致（V3 §5.3 兼容红线）。
                    // 不写这个字段的话会落到 ToolPolicy 的默认口径（SendMessage 要审批），那就会改变既有行为。
                    ApprovalRequiredCategories: new HashSet<ToolCategory>(),
                    ApprovalRequiredTools: requiredTools,
                    ApprovableTools: approvableTools), catalog)
            {
                Scenario = string.Empty,
            };
        }

        // 配了场景：预设白名单 ∩ 面板开关（预设不能把面板关掉的能力打开）
        var preset = ScenarioPresets.Resolve(token, policyVersion);
        var narrowed = preset.AllowedTools.Where(SwitchAllows).ToHashSet(StringComparer.Ordinal);
        if (token == ScenarioPresets.Research)
        {
            foreach (var spec in catalog.Specs.Where(s => s.Origin == Domain.Tools.ToolOrigin.Plugin && s.ReadOnly))
            {
                if (SwitchAllows(spec.Id)) narrowed.Add(spec.Id);
            }
        }
        if (token is ScenarioPresets.Research or ScenarioPresets.Social && enableExternalMcpRead)
        {
            foreach (var spec in catalog.Specs.Where(s => s.Origin == Domain.Tools.ToolOrigin.Mcp && s.ReadOnly))
            {
                if (SwitchAllows(spec.Id)) narrowed.Add(spec.Id);
            }
        }

        // 审批要求**只按工具名**表达：预设里显式写空集，不然会落到 ToolPolicy 的默认口径
        // （“SendMessage 一律要审批”）—— 那样 ask.question 永远开不出票、social 里的
        // 语音/表情/戳也全部变成不可批准的 approval_required，与预设注释里
        // “审批只覆盖点名的固定假工具”的意图矛盾（V3 §9.3 / §9.4）。
        preset = preset with { ApprovalRequiredCategories = new HashSet<ToolCategory>() };

        if (approvalsEnabled)
        {
            narrowed.Add(ApprovalFlow.FixedToolId);
            foreach (var id in realApprovableIds)
            {
                if (SwitchAllows(id)) narrowed.Add(id);
            }
            var presetRequired = new HashSet<string>(realApprovableIds.Where(SwitchAllows), StringComparer.Ordinal)
            {
                ApprovalFlow.FixedToolId,
            };
            var presetApprovable = realApprovableIds.Length > 0
                ? new HashSet<string>(realApprovableIds.Where(SwitchAllows), StringComparer.Ordinal)
                : null;
            preset = preset with
            {
                ApprovalRequiredTools = presetRequired,
                // 批准要能真的放开它：固定假工具属 SendMessage，而 on-demand 的
                // ApprovableCategories 是空集、research 只有 WebRead —— 不并进去就会出现
                // “批过了仍然 approval_cannot_grant”，演示闭环在两种预设下走不通。
                ApprovableCategories = new HashSet<ToolCategory>(
                    preset.ApprovableCategories ?? new HashSet<ToolCategory>())
                {
                    ToolCategory.SendMessage,
                },
                ApprovableTools = presetApprovable,
            };
        }

        if (questionsEnabled)
        {
            narrowed.Add(ApprovalFlow.QuestionToolId);
        }

        return new ChatCapabilitySet(registry, preset with { AllowedTools = narrowed }, catalog)
        {
            Scenario = token,
        };
    }

    /// <summary>判定一次能力请求（登记表 + 策略快照 + 可选票据）。</summary>
    public ToolDecision Check(
        string toolId,
        string conversationKey,
        int callIndex = 0,
        string? targetConversationKey = null,
        string? untrustedHint = null,
        ApprovalTicket? ticket = null)
        => ToolGate.Evaluate(
            Registry,
            Policy,
            new ToolRequest(toolId, conversationKey, callIndex, targetConversationKey, untrustedHint),
            ticket);

    /// <summary>只给日志/面板看的单行摘要（能力名，不含正文）。</summary>
    public string Describe()
        => $"scene={(Scenario.Length == 0 ? "(跟随开关)" : Scenario)}"
            + $" caps=[{string.Join(",", Policy.AllowedTools.OrderBy(x => x, StringComparer.Ordinal))}]"
            + $" budget={Policy.MaxCallsPerRun} v{Policy.PolicyVersion}"
            + (Policy.ApprovalRequiredTools is { Count: > 0 } need
                ? $" needApproval=[{string.Join(",", need.OrderBy(x => x, StringComparer.Ordinal))}]"
                : string.Empty);

    /// <summary>
    /// 策略**指纹**（登记表 + 策略内容）。用途：`BotAgentHost` 只在指纹真的变了时才换策略版本 ——
    /// 面板上保存一次无关键（比如改了个阈值）不该把在途审批单弄失效。
    /// </summary>
    public string PolicyFingerprint
        => "catalog[" + Catalog.Fingerprint + "] " + Policy.Fingerprint();
}
