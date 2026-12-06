using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using BotAgent.Domain.Mcp;
using BotAgent.Domain.Memory;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Tools;
using BotAgent.Model.Net;
using BotAgent.Services.Mcp;
using BotAgent.Services.Memory;
using BotAgent.Services.Tools;

namespace BotAgent.Services.Agent;

internal sealed class QqActionRunState
{
    private readonly List<string> _denials = [];
    private readonly List<string> _failures = [];
    public int Count { get; set; }
    public bool Uncertain { get; private set; }

    public void Record(ToolOutcome? outcome)
    {
        if (outcome is not { Ok: false }) return;
        Uncertain |= outcome.ReasonCode == "delivery_unknown";
        var entries = IsProhibitedQqActionOutcome(outcome) ? _denials : _failures;
        entries.Add((outcome.ModelText ?? outcome.ReasonCode).Trim());
    }

    public string AppendTo(string final)
    {
        var denied = _denials.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        var failed = _failures.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        if (denied.Length > 0)
        {
            final += "\n\n未执行的 QQ 动作：\n" + string.Join("\n", denied);
        }
        if (failed.Length > 0)
        {
            final += "\n\n执行未成功的 QQ 动作：\n" + string.Join("\n", failed);
        }
        return final;
    }

    private static bool IsProhibitedQqActionOutcome(ToolOutcome outcome)
        => outcome.ReasonCode is "action_not_allowed" or "tool_denied" or "plugin_denied"
            or "platform_mismatch" or "platform_unavailable" or "capability_denied" or "source_retired"
            or "invalid_arguments" or "unknown_action" or "context_missing" or "structured_executor_missing" or "platform_action_unsupported"
            or "action_budget_exceeded" or "previous_outcome_unknown";
}

/// <summary>
/// 服务器内置 agent 的单步工具分发器（MCP / 同源插件 / QQ / bash / fetch / docker，文件原语经委托由 Runner 持有）。
/// </summary>
internal sealed class ServerAgentToolDispatcher
{
    private const int MaxQqActionsPerTask = ServerAgentPromptBuilder.MaxQqActionsPerTask;

    private readonly SettingsBox _box;
    private readonly IHttpFetcher _http;
    private readonly Action<string> _log;
    private readonly McpToolUseCase? _mcp;
    private readonly Func<string, string, JsonObject, CancellationToken, Task<ToolOutcome?>>? _sameScopePluginTool;
    private readonly Func<string?, string, CancellationToken, Task<string>> _readFile;
    private readonly Func<string?, string?, string, CancellationToken, Task<string>> _writeFile;

    public ServerAgentToolDispatcher(
        SettingsBox box,
        IHttpFetcher http,
        Action<string> log,
        McpToolUseCase? mcp,
        Func<string, string, JsonObject, CancellationToken, Task<ToolOutcome?>>? sameScopePluginTool,
        Func<string?, string, CancellationToken, Task<string>> readFile,
        Func<string?, string?, string, CancellationToken, Task<string>> writeFile)
    {
        _box = box;
        _http = http;
        _log = log;
        _mcp = mcp;
        _sameScopePluginTool = sameScopePluginTool;
        _readFile = readFile;
        _writeFile = writeFile;
    }

    private AppSettings Settings => _box.Current;

    public async Task<bool> RunMemoryRestrictedToolStepAsync(
        AgentTask task,
        int step,
        ServerAgentStepCall step0,
        string raw,
        bool allowSameScopePlugin,
        ServerToolAccess access,
        List<(string Role, string Content)> messages,
        Action<AgentTask>? notifyProgress,
        CancellationToken ct)
    {
        var toolId = step0.Tool!;
        var isSameScope = allowSameScopePlugin
            && access.Scope.Allows(toolId)
            && MemoryTaintPolicy.ClassifyTool(toolId, readOnly: true) == ToolEgressClass.SameScopeRead;
        if (!isSameScope || !MemoryUseScope.CanUse)
        {
            task.Fail("受控记忆任务不能调用外部工具或未授权工具；请另开不使用记忆的任务。");
            return false;
        }

        var pluginArgs = ServerAgentProtocol.BuildPluginArguments(step0.Raw);
        var pluginOutcome = await _sameScopePluginTool!(task.SourceKey, toolId, pluginArgs, ct).ConfigureAwait(false);
        if (!MemoryUseScope.CanUse)
        {
            task.Fail("记忆授权已失效或被撤销，任务已中止。");
            return false;
        }
        if (pluginOutcome is null)
        {
            task.Fail("受控记忆任务不能调用外部工具；请另开不使用记忆的任务。");
            return false;
        }
        var pluginOut = pluginOutcome.Ok ? (pluginOutcome.ModelText ?? string.Empty) : $"工具执行拒绝：{pluginOutcome.ReasonCode}";
        task.ToolCalls = step;
        task.LastNote = "同源只读 " + toolId;
        notifyProgress?.Invoke(task);
        messages.Add(("assistant", raw));
        messages.Add(("user", $"工具输出（{toolId}）：\n{pluginOut}\n\n（继续：要么给出 final）"));
        return true;
    }

    public async Task<(string Output, ToolOutcome? QqOutcome)> ExecuteAllowedToolStepAsync(
        AgentTask task,
        int step,
        ServerAgentStepCall step0,
        string name,
        string workDir,
        HashSet<string> allowed,
        HashSet<string> qqAllowed,
        QqActionRunState qqActions,
        ToolPolicy? gatePolicy,
        ServerToolAccess access,
        IQqActionHost? qqHost,
        CancellationToken ct)
    {
        string output;
        ToolOutcome? qqOutcome = null;
        try
        {
            if (_mcp?.IsMcpTool(name) == true && !access.AllowsMcp(name))
            {
                output = $"工具 {name} 不在这次任务的工具作用域里，不能调用。"
                         + "用作用域里允许的工具，或者直接给 final 说明你查到了什么。";
            }
            else if (_mcp?.IsMcpTool(name) == true)
            {
                output = await RunToolAsync(name, step0, workDir, allowed, task.SourceKey, step - 1, ct,
                    task.PythonToolLeases.FirstOrDefault(tool => tool.QualifiedName == name));
            }
            else if (name == "qq" && ++qqActions.Count > MaxQqActionsPerTask)
            {
                output = $"这次已经做了 {MaxQqActionsPerTask} 个 QQ 动作，不再做了（要接着做请再发一条指令）。";
                qqOutcome = ToolOutcome.Failure("action_budget_exceeded", output);
            }
            else if (_sameScopePluginTool is not null
                     && MemoryTaintPolicy.ClassifyTool(name, readOnly: true) == ToolEgressClass.SameScopeRead
                     && !allowed.Contains(name))
            {
                output = await RunSameScopePluginStepAsync(task.SourceKey, name, step0.Raw, access, ct);
            }
            else if (gatePolicy is not null
                     && ServerToolGate.Check(gatePolicy, task.SourceKey, name) is { Allow: false } gateDenied)
            {
                _log($"[ServerAgent] 闸门拒绝 {name}（{gateDenied.ReasonCode}）→ 不执行");
                output = $"这一步被闸门拒绝了（{gateDenied.ReasonCode}）：这次不执行。"
                         + "换个做法，或者直接给 final 说清楚你查到了什么。";
                if (name == "qq") qqOutcome = ToolOutcome.Failure("tool_denied", output, gateDenied.ReasonCode);
            }
            else if (name == "qq")
            {
                qqOutcome = qqActions.Uncertain
                    ? ToolOutcome.Failure("previous_outcome_unknown", "前一个 QQ 动作结果未确认，本任务停止后续 QQ 动作；不要重试。")
                    : await RunQqToolAsync(step0.Raw, allowed, qqAllowed, qqHost, step - 1, ct);
                output = qqOutcome.ModelText ?? qqOutcome.ReasonCode;
            }
            else
            {
                output = await RunToolAsync(name, step0, workDir, allowed, task.SourceKey, step - 1, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (name == "qq")
            {
                output = $"动作结果未确认（{ex.GetType().Name}）；不要自动重试。";
                qqOutcome = ToolOutcome.Failure("delivery_unknown", output);
            }
            else output = $"工具执行出错：{ex.GetType().Name} {ex.Message}";
        }
        return (output, qqOutcome);
    }

    public async Task<string> RunToolAsync(
        string tool,
        ServerAgentStepCall call,
        string workDir,
        HashSet<string> allowed,
        string conversationKey,
        int callIndex,
        CancellationToken ct,
        McpToolInfo? pythonLease = null)
    {
        if (_mcp?.IsMcpTool(tool) == true)
        {
            if (string.IsNullOrWhiteSpace(conversationKey))
            {
                return "MCP 工具需要会话上下文（// 路径）";
            }

            var mcpArgs = ServerAgentProtocol.BuildMcpArguments(call.Raw, ReadMcpSchemaProperties(tool));
            var outcome = pythonLease is null
                ? await _mcp.ExecuteAsync(conversationKey, tool, mcpArgs, callIndex, ct)
                : await _mcp.ExecuteWithLeaseAsync(conversationKey, pythonLease, mcpArgs, callIndex, ct);
            return outcome.ModelText
                   ?? (outcome.Ok ? "（MCP 工具已完成，没有文本输出）" : $"MCP 工具失败（{outcome.ReasonCode}）");
        }

        var arg = call.Arg;
        var command = call.Command;

        if (!allowed.Contains(tool))
        {
            return $"工具 {tool} 没开（当前只允许：{string.Join(", ", allowed)}）";
        }

        switch (tool)
        {
            case "bash":
                return string.IsNullOrWhiteSpace(command)
                    ? "缺少 command 字段"
                    : await RunShellAsync(command!, workDir, ct);

            case "read":
                return await _readFile(arg, workDir, ct);

            case "write":
                return await _writeFile(arg, command, workDir, ct);

            case "fetch":
            {
                if (string.IsNullOrWhiteSpace(arg) || !Uri.TryCreate(arg, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return "fetch 需要一个 http(s) 地址";
                }

                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                var body = await HttpContentBounds.ReadBoundedPrefixStringAsync(response.Content, 512 * 1024, ct);
                return $"HTTP {(int)response.StatusCode}\n" + Truncate(body, 4000, "（正文太长，只给了前 4000 字）");
            }

            case "docker":
            {
                if (string.IsNullOrWhiteSpace(command))
                {
                    return "缺少 command 字段（写 docker 后面那段，例如 ps -a）";
                }

                _log($"[ServerAgent] docker {Shorten(command!, 120)}");
                return await RunShellAsync("docker " + command!, workDir, ct);
            }

            default:
                return $"不认识工具 {tool}（可用：{string.Join(", ", allowed)}）";
        }
    }

    public static string Truncate(string text, int max, string note)
        => text.Length <= max ? text : text[..max] + "\n" + note;

    public static string Shorten(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    private async Task<string> RunSameScopePluginStepAsync(
        string sourceKey, string name, JsonObject raw, ServerToolAccess access, CancellationToken ct)
    {
        if (!access.Scope.Allows(name))
        {
            return $"工具 {name} 未在本次允许的作用域内。";
        }

        var pluginArgs = ServerAgentProtocol.BuildPluginArguments(raw);
        var pluginOutcome = await _sameScopePluginTool!(sourceKey, name, pluginArgs, ct).ConfigureAwait(false);
        return pluginOutcome is null
            ? $"同源只读工具 {name} 不可用或未在当前会话启用。"
            : pluginOutcome.Ok
                ? (pluginOutcome.ModelText ?? "（已完成，没有文本输出）")
                : $"同源只读工具执行失败（{pluginOutcome.ReasonCode}）";
    }

    private static async Task<ToolOutcome> RunQqToolAsync(JsonObject arguments, HashSet<string> allowed,
        HashSet<string> qqAllowed, IQqActionHost? host, int callIndex, CancellationToken ct)
    {
        if (!allowed.Contains("qq")) return ToolOutcome.Failure("tool_denied", "qq 工具本次未启用。");
        if (host is null) return ToolOutcome.Failure("context_missing", "qq 工具这次没有会话上下文（不在 QQ 会话里跑），用不了。");
        var asked = arguments["action"] is JsonValue value && value.TryGetValue<string>(out var name) ? name.Trim() : null;
        var spec = QqActionCatalog.Find(asked);
        if (spec is null) return ToolOutcome.Failure("unknown_action", $"不认识的动作（本次允许：{string.Join(", ", qqAllowed)}）");
        if (!qqAllowed.Contains(spec.Name))
            return ToolOutcome.Failure("action_not_allowed", $"动作 {spec.Name} 没开（本次允许：{string.Join(", ", qqAllowed)}）。"
                + "如果确实要做，让管理员在面板「服务器 agent 的 QQ 动作」里把它写上。");
        if (host is not IToolExecutor executor)
            return ToolOutcome.Failure("structured_executor_missing", "动作宿主未接入结构化执行，本次动作未执行。");
        return await executor.ExecuteAsync(new ToolCall("qq." + spec.Name, arguments, callIndex), ct);
    }

    private async Task<string> RunShellAsync(string command, string workDir, CancellationToken ct)
    {
        var timeout = Math.Clamp(Settings.AgentServerCommandTimeoutSeconds, 5, 300);
        var psi = new ProcessStartInfo("bash")
        {
            WorkingDirectory = Directory.Exists(workDir) ? workDir : "/",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-lc");
        psi.ArgumentList.Add(command);

        var result = await BoundedShellProcess.RunAsync(psi, TimeSpan.FromSeconds(timeout), ct);
        if (result.Failure is { } failure)
        {
            var truncation = result.Truncated ? "（此前输出已截断，未保留超出部分）" : string.Empty;
            return (failure == "command_timeout"
                ? $"命令超时（{timeout}s），已请求终止进程树。"
                : $"命令失败（{failure}），已请求终止进程树。") + truncation;
        }

        var text = result.Stdout;
        if (result.Stderr.Length > 0)
            text += (text.Length > 0 ? "\n" : string.Empty) + "[stderr] " + result.Stderr;
        text = text.Trim();
        if (text.Length == 0) return $"(命令退出码 {result.ExitCode}，没有输出)";
        var truncated = result.Truncated || text.Length > 4000;
        var prefix = text.Length > 4000 ? text[..4000] : text;
        return $"退出码 {result.ExitCode}\n" + prefix +
            (truncated ? "\n（输出已截断；仅保留前 4000 字，超出部分未保存在内存中）" : string.Empty);
    }

    private IReadOnlySet<string>? ReadMcpSchemaProperties(string toolName)
    {
        var tool = _mcp?.Tools.FirstOrDefault(t => string.Equals(t.QualifiedName, toolName, StringComparison.Ordinal));
        if (tool is null || string.IsNullOrWhiteSpace(tool.InputSchemaJson))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(tool.InputSchemaJson) is JsonObject schema
                && schema["properties"] is JsonObject props)
            {
                return props.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            }
        }
        catch
        {
        }

        return null;
    }
}
