using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Engine.Agent;

/// <summary>
/// Built-in IAgentTool adapters backed by IExecutionTargetRegistry with per-handle target affinity.
/// </summary>
public static class BuiltinExecutionTools
{
    public static IReadOnlyList<IAgentTool> CreateAll(
        IExecutionTarget target,
        IReadOnlySet<string>? allowedToolNames = null,
        TimeSpan? defaultCommandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        return CreateAll(new SingleTargetRegistry(target), allowedToolNames, defaultCommandTimeout, handleAffinity: null);
    }

    public static IReadOnlyList<IAgentTool> CreateAll(
        IExecutionTargetRegistry targets,
        IReadOnlySet<string>? allowedToolNames = null,
        TimeSpan? defaultCommandTimeout = null,
        ProcessHandleAffinityMap? handleAffinity = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var timeout = defaultCommandTimeout ?? TimeSpan.FromSeconds(30);
        var all = new IAgentTool[]
        {
            new ReadTool(targets),
            new WriteTool(targets),
            new EditFileTool(targets),
            new BashTool(targets, timeout),
            new ExecCommandTool(targets, timeout, handleAffinity),
            new WriteStdinTool(targets, timeout, handleAffinity),
            new DockerTool(targets, timeout),
        };
        if (allowedToolNames is null) return all;
        return all.Where(t => allowedToolNames.Contains(t.Schema.Name)).ToArray();
    }

    private sealed class SingleTargetRegistry(IExecutionTarget target) : IExecutionTargetRegistry
    {
        public bool TryGet(string targetId, out IExecutionTarget? resolved)
        {
            if (string.Equals(targetId, target.TargetId, StringComparison.Ordinal))
            {
                resolved = target;
                return true;
            }
            resolved = null;
            return false;
        }

        public IReadOnlyList<Services.Agent.ExecutionTargetDescriptor> ListDescriptors()
            => Array.Empty<Services.Agent.ExecutionTargetDescriptor>();
    }

    private static bool TryResolveTarget(
        IExecutionTargetRegistry targets,
        ExecutionBinding binding,
        out IExecutionTarget target)
    {
        if (targets.TryGet(binding.TargetId, out var found) && found is not null)
        {
            target = found;
            return true;
        }
        target = null!;
        return false;
    }

    internal static bool TryParseObject(string? json, out Dictionary<string, JsonElement> props)
    {
        props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in doc.RootElement.EnumerateObject()) props[p.Name] = p.Value.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static string? GetString(IReadOnlyDictionary<string, JsonElement> props, string key)
        => props.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static bool GetBool(IReadOnlyDictionary<string, JsonElement> props, string key, bool fallback = false)
        => props.TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    internal static int GetInt(IReadOnlyDictionary<string, JsonElement> props, string key, int fallback)
        => props.TryGetValue(key, out var v) && v.TryGetInt32(out var val) ? val : fallback;

    private sealed class ReadTool(IExecutionTargetRegistry targets) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("read", "Read bounded UTF-8 file prefix",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"max_chars\":{\"type\":\"integer\"}},\"required\":[\"path\"]}",
            Exclusive: false);
        public bool IsHighRisk => false;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p) || string.IsNullOrWhiteSpace(GetString(p, "path")))
            {
                errorCode = "missing_path";
                return false;
            }
            var maxChars = Math.Clamp(GetInt(p, "max_chars", 4000), 64, 64_000);
            normalizedArgsJson = JsonSerializer.Serialize(new { path = GetString(p, "path")!.Trim(), max_chars = maxChars });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (!TryResolveTarget(targets, binding, out var target))
                return (false, "read_failed:execution_target_unavailable", false, "execution_target_unavailable");
            TryParseObject(call.ArgumentsJson, out var p);
            var path = GetString(p, "path") ?? string.Empty;
            var maxChars = Math.Clamp(GetInt(p, "max_chars", 4000), 64, 64_000);
            var res = await target.ReadFileAsync(binding, path, maxChars, ct).ConfigureAwait(false);
            return res.Ok ? (true, res.Content, res.Truncated, null) : (false, $"read_failed:{res.ErrorCode}", false, res.ErrorCode);
        }
    }

    private sealed class WriteTool(IExecutionTargetRegistry targets) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("write", "Write UTF-8 file content",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"required\":[\"path\",\"content\"]}",
            Exclusive: true);
        public bool IsHighRisk => true;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p) || string.IsNullOrWhiteSpace(GetString(p, "path")) || GetString(p, "content") is null)
            {
                errorCode = "missing_path_or_content";
                return false;
            }
            normalizedArgsJson = JsonSerializer.Serialize(new { path = GetString(p, "path")!.Trim(), content = GetString(p, "content")! });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (!TryResolveTarget(targets, binding, out var target))
                return (false, "write_failed:execution_target_unavailable", false, "execution_target_unavailable");
            TryParseObject(call.ArgumentsJson, out var p);
            var path = GetString(p, "path") ?? string.Empty;
            var content = GetString(p, "content") ?? string.Empty;
            var res = await target.WriteFileAsync(binding, path, content, ct).ConfigureAwait(false);
            return res.Ok ? (true, $"written {res.BytesWritten} bytes", false, null) : (false, $"write_failed:{res.ErrorCode}", false, res.ErrorCode);
        }
    }

    private sealed class EditFileTool(IExecutionTargetRegistry targets) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("edit_file", "Replace exact text within an existing file",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"old_text\":{\"type\":\"string\"},\"new_text\":{\"type\":\"string\"},\"replace_all\":{\"type\":\"boolean\"}},\"required\":[\"path\",\"old_text\",\"new_text\"]}",
            Exclusive: true);
        public bool IsHighRisk => true;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p)
                || string.IsNullOrWhiteSpace(GetString(p, "path"))
                || string.IsNullOrEmpty(GetString(p, "old_text"))
                || GetString(p, "new_text") is null)
            {
                errorCode = "invalid_edit_arguments";
                return false;
            }
            normalizedArgsJson = JsonSerializer.Serialize(new
            {
                path = GetString(p, "path")!.Trim(),
                old_text = GetString(p, "old_text")!,
                new_text = GetString(p, "new_text")!,
                replace_all = GetBool(p, "replace_all"),
            });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (!TryResolveTarget(targets, binding, out var target))
                return (false, "edit_failed:execution_target_unavailable", false, "execution_target_unavailable");
            TryParseObject(call.ArgumentsJson, out var p);
            var res = await target.EditFileAsync(
                binding,
                GetString(p, "path") ?? string.Empty,
                GetString(p, "old_text") ?? string.Empty,
                GetString(p, "new_text") ?? string.Empty,
                GetBool(p, "replace_all"),
                ct).ConfigureAwait(false);
            return res.Ok ? (true, $"edited {res.BytesWritten} bytes", false, null) : (false, $"edit_failed:{res.ErrorCode}", false, res.ErrorCode);
        }
    }

    private sealed class BashTool(IExecutionTargetRegistry targets, TimeSpan defaultTimeout) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("bash", "Run a bounded shell command",
            "{\"type\":\"object\",\"properties\":{\"command\":{\"type\":\"string\"},\"workdir\":{\"type\":\"string\"},\"timeout_seconds\":{\"type\":\"integer\"}},\"required\":[\"command\"]}",
            Exclusive: true);
        public bool IsHighRisk => true;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p) || string.IsNullOrWhiteSpace(GetString(p, "command")))
            {
                errorCode = "missing_command";
                return false;
            }
            normalizedArgsJson = JsonSerializer.Serialize(new
            {
                command = GetString(p, "command")!,
                workdir = GetString(p, "workdir") ?? string.Empty,
                timeout_seconds = Math.Clamp(GetInt(p, "timeout_seconds", (int)defaultTimeout.TotalSeconds), 1, 300),
            });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (!TryResolveTarget(targets, binding, out var target))
                return (false, "process_failed:execution_target_unavailable", false, "execution_target_unavailable");
            TryParseObject(call.ArgumentsJson, out var p);
            var cmd = GetString(p, "command") ?? string.Empty;
            var workdir = GetString(p, "workdir");
            var sec = Math.Clamp(GetInt(p, "timeout_seconds", (int)defaultTimeout.TotalSeconds), 1, 300);
            var res = await target.StartCommandAsync(binding, cmd, workdir, TimeSpan.FromSeconds(sec), background: false, ct).ConfigureAwait(false);
            if (res.Ok && !res.Completed && !string.IsNullOrWhiteSpace(res.ProcessHandleId))
            {
                await target.TerminateProcessAsync(binding, res.ProcessHandleId, CancellationToken.None).ConfigureAwait(false);
                return (false, $"process_failed:command_timeout\n{res.Stdout}".TrimEnd(), res.Truncated, "command_timeout");
            }
            return FormatProcessStart(res);
        }
    }

    private sealed class ExecCommandTool(
        IExecutionTargetRegistry targets,
        TimeSpan defaultTimeout,
        ProcessHandleAffinityMap? handleAffinity) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("exec_command", "Start a command optionally yielding an async process handle for write_stdin",
            "{\"type\":\"object\",\"properties\":{\"command\":{\"type\":\"string\"},\"workdir\":{\"type\":\"string\"},\"wait_ms\":{\"type\":\"integer\"},\"background\":{\"type\":\"boolean\"}},\"required\":[\"command\"]}",
            Exclusive: true);
        public bool IsHighRisk => true;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p) || string.IsNullOrWhiteSpace(GetString(p, "command")))
            {
                errorCode = "missing_command";
                return false;
            }
            normalizedArgsJson = JsonSerializer.Serialize(new
            {
                command = GetString(p, "command")!,
                workdir = GetString(p, "workdir") ?? string.Empty,
                wait_ms = Math.Clamp(GetInt(p, "wait_ms", (int)defaultTimeout.TotalMilliseconds), 0, 30_000),
                background = GetBool(p, "background"),
            });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (!TryResolveTarget(targets, binding, out var target))
                return (false, "process_failed:execution_target_unavailable", false, "execution_target_unavailable");
            TryParseObject(call.ArgumentsJson, out var p);
            var waitMs = Math.Clamp(GetInt(p, "wait_ms", (int)defaultTimeout.TotalMilliseconds), 0, 30_000);
            var res = await target.StartCommandAsync(
                binding, GetString(p, "command") ?? string.Empty, GetString(p, "workdir"),
                TimeSpan.FromMilliseconds(waitMs), GetBool(p, "background"), ct).ConfigureAwait(false);
            if (res.Ok && !res.Completed && !string.IsNullOrWhiteSpace(res.ProcessHandleId))
            {
                handleAffinity?.Bind(res.ProcessHandleId, binding);
            }
            return FormatProcessStart(res);
        }
    }

    private sealed class WriteStdinTool(
        IExecutionTargetRegistry targets,
        TimeSpan defaultTimeout,
        ProcessHandleAffinityMap? handleAffinity) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("write_stdin", "Write stdin and/or drain output of a running async process handle",
            "{\"type\":\"object\",\"properties\":{\"process_handle_id\":{\"type\":\"string\"},\"stdin\":{\"type\":\"string\"},\"close_stdin\":{\"type\":\"boolean\"},\"wait_ms\":{\"type\":\"integer\"}},\"required\":[\"process_handle_id\"]}",
            Exclusive: true);
        public bool IsHighRisk => true;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p) || string.IsNullOrWhiteSpace(GetString(p, "process_handle_id")))
            {
                errorCode = "missing_process_handle_id";
                return false;
            }
            normalizedArgsJson = JsonSerializer.Serialize(new
            {
                process_handle_id = GetString(p, "process_handle_id")!.Trim(),
                stdin = GetString(p, "stdin") ?? string.Empty,
                close_stdin = GetBool(p, "close_stdin"),
                wait_ms = Math.Clamp(GetInt(p, "wait_ms", Math.Min(2000, (int)defaultTimeout.TotalMilliseconds)), 0, 30_000),
            });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            TryParseObject(call.ArgumentsJson, out var p);
            var handleId = GetString(p, "process_handle_id") ?? string.Empty;
            var effectiveBinding = handleAffinity is not null && handleAffinity.TryGet(handleId, out var pinned) && pinned is not null
                ? pinned
                : binding;
            if (!TryResolveTarget(targets, effectiveBinding, out var target))
                return (false, "write_stdin_failed:execution_target_unavailable", false, "execution_target_unavailable");

            var waitMs = Math.Clamp(GetInt(p, "wait_ms", 2000), 0, 30_000);
            var res = await target.WriteStdinAsync(
                effectiveBinding, handleId, GetString(p, "stdin"),
                GetBool(p, "close_stdin"), TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
            if (res.Exited || string.Equals(res.ErrorCode, "process_not_found", StringComparison.Ordinal))
            {
                handleAffinity?.Remove(handleId);
            }
            if (!res.Ok) return (false, $"write_stdin_failed:{res.ErrorCode}", res.Truncated, res.ErrorCode);
            var body = $"exited={res.Exited} exit_code={res.ExitCode?.ToString() ?? "null"}\n{res.Stdout}" +
                       (string.IsNullOrEmpty(res.Stderr) ? string.Empty : $"\n[stderr] {res.Stderr}");
            return (true, body.TrimEnd(), res.Truncated, null);
        }
    }

    private sealed class DockerTool(IExecutionTargetRegistry targets, TimeSpan defaultTimeout) : IAgentTool
    {
        public AgentToolSchema Schema { get; } = new("docker", "Execute a docker subcommand",
            "{\"type\":\"object\",\"properties\":{\"command\":{\"type\":\"string\"}},\"required\":[\"command\"]}",
            Exclusive: true);
        public bool IsHighRisk => true;

        public bool TryPrepare(AgentToolCall call, ExecutionBinding binding, out string normalizedArgsJson, out string? errorCode)
        {
            normalizedArgsJson = "{}";
            if (!TryParseObject(call.ArgumentsJson, out var p) || string.IsNullOrWhiteSpace(GetString(p, "command")))
            {
                errorCode = "missing_command";
                return false;
            }
            normalizedArgsJson = JsonSerializer.Serialize(new { command = GetString(p, "command")! });
            errorCode = null;
            return true;
        }

        public async ValueTask<(bool Ok, string Output, bool Truncated, string? ErrorCode)> ExecuteAsync(
            AgentToolCall call, ExecutionBinding binding, CancellationToken ct)
        {
            if (!TryResolveTarget(targets, binding, out var target))
                return (false, "process_failed:execution_target_unavailable", false, "execution_target_unavailable");
            TryParseObject(call.ArgumentsJson, out var p);
            var res = await target.StartCommandAsync(
                binding, "docker " + (GetString(p, "command") ?? string.Empty), null, defaultTimeout, background: false, ct).ConfigureAwait(false);
            if (res.Ok && !res.Completed && !string.IsNullOrWhiteSpace(res.ProcessHandleId))
            {
                await target.TerminateProcessAsync(binding, res.ProcessHandleId, CancellationToken.None).ConfigureAwait(false);
                return (false, $"process_failed:command_timeout\n{res.Stdout}".TrimEnd(), res.Truncated, "command_timeout");
            }
            return FormatProcessStart(res);
        }
    }

    private static (bool Ok, string Output, bool Truncated, string? ErrorCode) FormatProcessStart(TargetProcessStartResult res)
    {
        if (!res.Ok) return (false, $"process_failed:{res.ErrorCode}", res.Truncated, res.ErrorCode);
        var header = res.Completed
            ? $"exit_code={res.ExitCode}"
            : $"process_handle_id={res.ProcessHandleId} completed=false";
        var text = header + "\n" + res.Stdout + (string.IsNullOrEmpty(res.Stderr) ? string.Empty : $"\n[stderr] {res.Stderr}");
        return (true, text.TrimEnd(), res.Truncated, null);
    }
}
