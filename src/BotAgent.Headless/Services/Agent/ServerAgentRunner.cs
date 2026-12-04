using System.Text;
using System.Text.Json.Nodes;
using BotAgent.Domain.Mcp;
using BotAgent.Domain.Permissions;
using BotAgent.Domain.Reply;
using BotAgent.Domain.Tools;
using BotAgent.Model.Net;
using BotAgent.Services.Mcp;
using BotAgent.Services.Memory;
using BotAgent.Services.Reply;
using BotAgent.Services.Tools;

namespace BotAgent.Services.Agent;

/// <summary>
/// 服务器内置 agent：运行受控多步工具循环，协调协议解析、工具分发与提示组装。
/// </summary>
public sealed class ServerAgentRunner : IToolExecutor
{
    private const int TaskMaxSeconds = 240;

    // _box 与 _mcp 直接保留在 Runner 上以兼容只读探针测试的未初始化对象/私有字段注入。
    private readonly SettingsBox _box;
    private readonly OpenAiClient _brain;
    private readonly McpToolUseCase? _mcp;
    private readonly IHttpFetcher _http;
    private readonly Action<string> _log;
    private readonly Func<string, string, JsonObject, CancellationToken, Task<ToolOutcome?>>? _sameScopePluginTool;
    private readonly Func<string, IReadOnlyList<string>>? _listSameScopePluginTools;
    private ServerAgentToolDispatcher? _dispatcher;

    public ServerAgentRunner(SettingsBox box, OpenAiClient brain, IHttpFetcher http, Action<string> log,
        McpToolUseCase? mcp = null,
        Func<string, string, JsonObject, CancellationToken, Task<ToolOutcome?>>? sameScopePluginTool = null,
        Func<string, IReadOnlyList<string>>? listSameScopePluginTools = null)
    {
        _box = box;
        _brain = brain;
        _http = http;
        _log = log;
        _mcp = mcp;
        _sameScopePluginTool = sameScopePluginTool;
        _listSameScopePluginTools = listSameScopePluginTools;
    }

    private AppSettings _settings => _box.Current;

    private ServerAgentToolDispatcher Dispatcher => _dispatcher ??= new ServerAgentToolDispatcher(
        _box, _http, _log, _mcp, _sameScopePluginTool, ReadFileToolAsync, WriteFileToolAsync);

    public event Action<AgentTask>? Progress;

    public string Id => ServerToolSpecs.ExecutorAgent;

    public string Implementation => "Services/Agent/ServerAgentRunner.cs（本体就是那个 switch）";

    public bool LegacyPath => false;

    internal IReadOnlyList<string> GetTaskMcpToolNames()
        => _mcp?.Tools.Select(tool => tool.QualifiedName).ToArray() ?? [];

    internal async Task EnsureMcpCatalogReadyAsync(CancellationToken ct = default)
    {
        if (_mcp is not { Enabled: true, ToolCount: 0 }) return;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await RefreshMcpAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Fail-closed: discovery timeout leaves empty MCP catalog for TaskApprovalGate.
        }
    }

    internal IReadOnlyList<string> GetTaskReadOnlyMcpToolNames()
        => _mcp?.Tools.Where(t => !t.IsLocalProcess && t.ReadOnlyConfirmed).Select(t => t.QualifiedName).ToArray() ?? [];

    internal IReadOnlyList<string> GetSameScopeReadPluginToolIds(string sourceKey)
        => (_listSameScopePluginTools?.Invoke(sourceKey) ?? [])
            .Select(ServerAgentProtocol.ExtractPluginToolId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    internal IReadOnlyList<McpToolInfo> CaptureTaskPythonLeases(IEnumerable<string> names)
        => _mcp?.CaptureLocalLeases(names) ?? [];

    public static HashSet<string> ResolveAllowedTools(AppSettings settings, bool dockerAvailable)
        => ServerToolAccess.ConfiguredTools(settings, dockerAvailable);

    public async Task<ToolOutcome> ExecuteAsync(ToolCall call, CancellationToken ct = default)
    {
        var tool = call?.ToolId ?? string.Empty;
        if (string.Equals(tool, "qq", StringComparison.Ordinal))
        {
            return ToolOutcome.Failure(
                "wrong_executor", "QQ 动作由会话宿主执行（要会话现场才能解析 sender/me/this）。");
        }

        if (_mcp?.IsMcpTool(tool) == true)
        {
            return ToolOutcome.Failure(
                "no_conversation", "MCP 工具只能在 // 会话路径执行（需要会话 key 做审计与预算）。");
        }

        var workDir = string.IsNullOrWhiteSpace(_settings.AgentServerWorkDir) ? "/data" : _settings.AgentServerWorkDir.Trim();
        var access = ServerToolAccess.Resolve(_settings, DockerAvailability.IsAvailable);
        var allowed = access.Tools;

        if (!allowed.Contains(tool))
        {
            return ToolOutcome.Failure(
                "not_allowlisted", $"工具 {tool} 没开（当前只允许：{string.Join(", ", allowed.OrderBy(x => x))}）");
        }

        var step = new ServerAgentStepCall(
            tool,
            call!.Arguments?["path"]?.GetValue<string>()
                ?? call.Arguments?["url"]?.GetValue<string>()
                ?? call.Arguments?["file"]?.GetValue<string>(),
            call.Arguments?["command"]?.GetValue<string>(),
            null,
            call.Arguments ?? new JsonObject());

        var output = await Dispatcher.RunToolAsync(tool, step, workDir, allowed,
            conversationKey: string.Empty, callIndex: call.CallIndex, ct);

        return ToolOutcome.Success(output, $"服务器工具 {tool}");
    }

    public async Task RunAsync(AgentTask task, CancellationToken ct)
    {
        var workDir = string.IsNullOrWhiteSpace(_settings.AgentServerWorkDir) ? "/data" : _settings.AgentServerWorkDir.Trim();
        var maxSteps = Math.Clamp(_settings.AgentServerMaxSteps, 1, 30);
        var access = ServerToolAccess.Resolve(_settings, DockerAvailability.IsAvailable, task.ToolScope);
        var allowed = access.Tools;
        var qqAllowed = access.QqActions;
        var gatePolicy = _settings.AgentServerUseGate ? ServerToolGate.BuildPolicy(allowed) : null;
        var qqHost = task.QqHost;
        var qqActions = new QqActionRunState();

        var memoryPrompt = UnifiedMemoryTurn.Current?.ReadPrompt(task.Prompt);
        var memoryRestricted = MemoryUseScope.HasMemory;
        if (memoryRestricted) task.MemoryDerived = true;
        var allowSameScopePlugin = memoryRestricted
            && _sameScopePluginTool is not null
            && MemoryUseScope.AllowsEgress(Domain.Memory.ToolEgressClass.SameScopeRead);
        if (!memoryRestricted) await RefreshMcpAsync(ct);
        var effectiveAccess = memoryRestricted ? access.WithoutBuiltinTools() : access;
        var system = AppendMemoryTaskNotice(
            BuildTaskSystemPrompt(task, effectiveAccess, workDir), memoryRestricted, allowSameScopePlugin, memoryPrompt);

        var messages = ServerAgentProtocol.BuildTurnMessages(task);
        var started = Clock.Now;
        var nudged = 0;

        try
        {
            var startedAt = Clock.Now;
            for (var step = 1; step <= maxSteps; step++)
            {
                if (ct.IsCancellationRequested || task.CancelRequested)
                {
                    task.Fail("已取消");
                    return;
                }

                var spent = Clock.Now - startedAt;
                if (spent > TimeSpan.FromSeconds(TaskMaxSeconds))
                {
                    task.Fail($"跑了 {spent.TotalSeconds:F0} 秒还没收敛，先停下来（第 {step} 步）"
                              + "——把已经查到的东西说清楚比继续翻更值钱。要接着做就再发一条指令。");
                    return;
                }

                if (memoryRestricted && !MemoryUseScope.CanUse)
                {
                    task.Fail("记忆授权已失效或被撤销，任务已中止。");
                    return;
                }

                var raw = await _brain.CompleteChatWithReasoningAsync(
                    _settings.AgentServerModel, system, messages, _settings.AgentServerMaxTokens, 0.3,
                    _settings.AgentReasoningEffort, ct,
                    baseUrlOverride: _settings.AgentServerBaseUrl, apiKeyOverride: _settings.AgentServerApiKey);

                if (string.IsNullOrWhiteSpace(raw))
                {
                    task.Fail("模型没有返回内容（看日志的 Agent 行）");
                    return;
                }

                var call = ParseStep(raw);
                if (call is null)
                {
                    if (nudged == 0 && (allowed.Count > 0 || _mcp is { ToolCount: > 0 }))
                    {
                        nudged++;
                        messages.Add(("assistant", raw.Trim()));
                        messages.Add(("user",
                            "你上面那句不是 JSON。请只输出一行 JSON：要干活就写带 tool 的那一行（真的去调工具），要回话就写带 final 的那一行。不要用散文回答。"));
                        continue;
                    }

                    messages.Add(("assistant", raw.Trim()));
                    task.Succeeded(qqActions.AppendTo(raw.Trim()));
                    return;
                }

                var step0 = call.Value;
                if (step0.Final is { Length: > 0 })
                {
                    task.ToolCalls = step - 1;
                    messages.Add(("assistant", step0.Final.Trim()));
                    task.Succeeded(qqActions.AppendTo(step0.Final.Trim()));
                    return;
                }

                if (step0.Tool is null)
                {
                    messages.Add(("assistant", raw.Trim()));
                    task.Succeeded(qqActions.AppendTo(raw.Trim()));
                    return;
                }

                if (memoryRestricted)
                {
                    if (!await Dispatcher.RunMemoryRestrictedToolStepAsync(
                            task, step, step0, raw, allowSameScopePlugin, access, messages, t => Progress?.Invoke(t), ct)
                        .ConfigureAwait(false))
                        return;
                    continue;
                }

                var name = step0.Tool;
                task.LastNote = _mcp?.IsMcpTool(name) == true
                    ? "MCP " + name
                    : ServerAgentPromptBuilder.DescribeTool(name, step0.Command, step0.Arg, step0.Raw);
                task.ToolCalls = step;
                Progress?.Invoke(task);

                var (output, qqOutcome) = await Dispatcher.ExecuteAllowedToolStepAsync(
                    task, step, step0, name, workDir, allowed, qqAllowed, qqActions, gatePolicy, access, qqHost, ct)
                    .ConfigureAwait(false);

                qqActions.Record(qqOutcome);
                LogToolOutput(step, task.LastNote, name, output, qqOutcome);

                messages.Add(("assistant", raw));
                messages.Add(("user", $"工具输出（{name}）：\n{output}\n\n（继续：要么再调工具，要么给 final）"));
            }

            task.Fail($"跑了 {maxSteps} 步还没给出结论（把活拆小一点，或者让我再试一次）");
        }
        catch (OperationCanceledException)
        {
            task.Fail("已取消或超时");
        }
        catch (Exception ex)
        {
            task.Fail($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            task.Conversation = messages;
            if (task.DurationMs == 0)
            {
                task.DurationMs = (long)(Clock.Now - started).TotalMilliseconds;
            }
        }
    }

    private string BuildTaskSystemPrompt(AgentTask task, ServerToolAccess access, string workDir)
    {
        var mcpNames = (_mcp?.Tools ?? []).Where(tool => access.AllowsMcp(tool.QualifiedName)
            && (!tool.IsLocalProcess || task.PythonToolLeases.Contains(tool)))
            .Select(tool => tool.QualifiedName).ToArray();
        var mcpScope = ToolScope.FromIds(mcpNames.Length > 0 ? mcpNames : ["__deny_all_mcp__"]);
        var pluginTools = (_listSameScopePluginTools?.Invoke(task.SourceKey) ?? [])
            .Where(item => access.Scope.Allows(ServerAgentProtocol.ExtractPluginToolId(item)))
            .ToArray();
        return ServerAgentPromptBuilder.BuildSystemPrompt(
            _settings, _mcp, workDir, access.Tools, access.QqActions, task.QqHost, mcpScope, pluginTools)
            + (task.Natural ? ServerAgentPromptBuilder.NaturalTone : string.Empty);
    }

    private static string AppendMemoryTaskNotice(
        string system, bool memoryRestricted, bool allowSameScopePlugin, string? memoryPrompt)
    {
        if (!memoryRestricted) return system;
        return system + "\n" + memoryPrompt + (allowSameScopePlugin
            ? "\n本任务使用 L1/L2 受控记忆，仅允许调用同源只读插件工具（如 chat.digest / doc.read / kb.search / kb.list），严禁外发、写文件或调用系统/QQ工具。"
            : "\n本任务使用受控记忆，只能直接回答；不要调用任何工具、外发、写文件或产生持久化派生内容。");
    }

    private void LogToolOutput(int step, string? note, string name, string output, ToolOutcome? qqOutcome)
        => _log(qqOutcome is not null
            ? $"[ServerAgent] 第 {step} 步 QQ ok={qqOutcome.Ok} reason={qqOutcome.ReasonCode}"
            : $"[ServerAgent] 第 {step} 步 {note} → " + (_mcp?.IsMcpTool(name) == true
                ? "MCP（内容不回显）" : ServerAgentToolDispatcher.Shorten(output.Replace('\n', ' '), 110)));

    private async Task RefreshMcpAsync(CancellationToken ct)
    {
        if (_mcp is not { Enabled: true })
        {
            return;
        }

        try
        {
            await _mcp.RefreshAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"[ServerAgent] MCP 发现失败（{ex.GetType().Name}）");
        }
    }

    // 所有直接文件 IO 保留在 Runner 内以维持 Baseline.FileIoAllowedFiles 唯一例外至 Phase B 迁出。
    private async Task<string> ReadFileToolAsync(string? arg, string workDir, CancellationToken ct)
    {
        var path = Resolve(arg, workDir);
        if (path is null)
        {
            return "缺少 path 字段";
        }

        try
        {
            var text = await ReadBoundedFilePrefixAsync(path, 64 * 1024, 4000, ct);
            return ServerAgentToolDispatcher.Truncate(text, 4000, "（文件太大，只给了前 4000 字）");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return $"文件不存在：{path}";
        }
    }

    private async Task<string> WriteFileToolAsync(string? arg, string? command, string workDir, CancellationToken ct)
    {
        var path = Resolve(arg, workDir);
        if (path is null || command is null)
        {
            return "write 需要 path 和 content";
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(path, command, ct);
        return $"已写入 {path}（{command.Length} 字）";
    }

    private static string? Resolve(string? path, string workDir)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim().Trim('"');
        return Path.IsPathRooted(trimmed) ? Path.GetFullPath(trimmed) : Path.GetFullPath(Path.Combine(workDir, trimmed));
    }

    private static async Task<string> ReadBoundedFilePrefixAsync(string path, int maxBytes, int maxChars, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var sb = new StringBuilder(Math.Min(maxChars + 1, 4096));
        var buffer = new char[1024];
        while (sb.Length <= maxChars && stream.Position < maxBytes)
        {
            var remainingChars = maxChars + 1 - sb.Length;
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remainingChars)), ct).ConfigureAwait(false);
            if (read <= 0) break;
            sb.Append(buffer, 0, read);
        }

        return sb.ToString();
    }

    // 保留私有静态转发供 McpProbe 与 Step22HostTests 反射用例直接调用。
    private static ServerAgentStepCall? ParseStep(string raw) => ServerAgentProtocol.ParseStep(raw);
    private static JsonObject McpArguments(JsonObject raw) => ServerAgentProtocol.McpArguments(raw);
    private static JsonObject BuildMcpArguments(JsonObject raw, IReadOnlySet<string>? declaredProperties)
        => ServerAgentProtocol.BuildMcpArguments(raw, declaredProperties);
}
