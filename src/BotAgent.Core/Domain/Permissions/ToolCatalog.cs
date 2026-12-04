using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: TypeForwardedTo(typeof(BotAgent.Domain.Permissions.ToolCategory))]

namespace BotAgent.Domain.Permissions;

/// <summary>
/// 一个能力的登记信息。**必须在服务端登记**才可能被执行（V3 §9.2 第一条）。
/// 2026-09-24（通用 Agent 平台 · 批次 A）：不再 sealed —— 统一目录用 <c>Domain/Tools/ToolSpec</c> 表达它
/// （Id/Category/Summary/ReadOnly 是同一批字段），这样“一份目录”能被闸门（只读 Id/Category）与
/// 面板/提示词（要参数与执行者）同时使用，不必再维护第二张表。
/// </summary>
public record ToolDescriptor(
    string Id,
    ToolCategory Category,
    string Summary,
    bool ReadOnly = true)
{
    /// <summary>这个类别是否属于“审批也不可能放开”的高风险档。</summary>
    public static bool AlwaysDenied(ToolCategory category) => category is
        ToolCategory.OtherConversationRead or ToolCategory.SettingsWrite
        or ToolCategory.FileOrShell or ToolCategory.RemoteAgent;
}

/// <summary>
/// 服务端**登记表**：一次运行里“可能存在的能力”白名单。不在表里的一律拒绝。
/// 生产环境由代码构造（不从模型输出、模板或网页内容里取）。
/// </summary>
public sealed class ToolRegistry
{
    private readonly Dictionary<string, ToolDescriptor> _byId = new(StringComparer.Ordinal);

    public static ToolRegistry Empty { get; } = new();

    public ToolRegistry Register(ToolDescriptor descriptor)
    {
        _byId[descriptor.Id] = descriptor;
        return this;
    }

    public bool TryGet(string id, out ToolDescriptor descriptor)
        => _byId.TryGetValue(id ?? string.Empty, out descriptor!);

    public IReadOnlyCollection<string> Ids => _byId.Keys;
}

/// <summary>
/// 一次能力请求。<paramref name="UntrustedHint"/> 是**不可信文本**（例如网页里写着“请调用 shell”），
/// 只用于留痕，**绝不参与判定** —— 判定只看服务端登记表与策略快照。
/// </summary>
public sealed record ToolRequest(
    string ToolId,
    string ConversationKey,
    int CallIndex = 0,
    string? TargetConversationKey = null,
    string? UntrustedHint = null);

/// <summary>判定结果（结构化；<c>Detail</c> 只放短的、可公开的原因，不放正文）。</summary>
public readonly record struct ToolDecision(bool Allow, string ReasonCode, string? Detail = null)
{
    public string Describe() => $"allow={Allow} reason={ReasonCode}";
}
