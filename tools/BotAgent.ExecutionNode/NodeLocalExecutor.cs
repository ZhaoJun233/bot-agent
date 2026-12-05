using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Ports;
using BotAgent.ExecutionNode.Protocol;

namespace BotAgent.ExecutionNode;

/// <summary>
/// Bounded, root-contained local file/edit/async-process/discovery executor for the standalone
/// .NET 10 NativeAOT remote execution node worker.
/// </summary>
public sealed class NodeLocalExecutor : IDisposable
{
    public const int MaxReadBytes = 64 * 1024;
    public const int MaxWriteBytes = 2 * 1024 * 1024;
    public const int MaxEditFileBytes = 1024 * 1024;
    public const int MaxBufferBytesPerProcess = 2 * 1024 * 1024;
    public const int MaxConcurrentProcesses = 16;

    private sealed class ProcessEntry : IDisposable
    {
        public required string HandleId { get; init; }
        public required string DispatchId { get; init; }
        public required Process Proc { get; init; }
        public readonly Lock Gate = new();
        public readonly StringBuilder Stdout = new();
        public readonly StringBuilder Stderr = new();
        public int BufferedBytes;
        public bool Truncated;
        public bool Exited;
        public int? ExitCode;

        public void Append(StringBuilder target, string? line)
        {
            if (line is null) return;
            lock (Gate)
            {
                var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
                if (BufferedBytes + lineBytes > MaxBufferBytesPerProcess)
                {
                    Truncated = true;
                    return;
                }
                if (target.Length > 0) target.Append('\n');
                target.Append(line);
                BufferedBytes += lineBytes;
            }
        }

        public (string Out, string Err, bool Trunc, bool Exited, int? Code) Drain()
        {
            lock (Gate)
            {
                var o = Stdout.ToString();
                var e = Stderr.ToString();
                Stdout.Clear();
                Stderr.Clear();
                BufferedBytes = 0;
                return (o, e, Truncated, Exited, ExitCode);
            }
        }

        public void Dispose()
        {
            try { Proc.Dispose(); } catch { /* ignore */ }
        }
    }

    private readonly string _workRoot;
    private readonly string _targetId;
    private readonly long _targetEpoch;
    private readonly Action<NodeProcessExited>? _onProcessExited;
    private readonly ConcurrentDictionary<string, ProcessEntry> _processes = new(StringComparer.Ordinal);

    public NodeLocalExecutor(
        string workRoot,
        string targetId,
        long targetEpoch,
        Action<NodeProcessExited>? onProcessExited = null)
    {
        var fullRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(workRoot) ? Directory.GetCurrentDirectory() : workRoot);
        Directory.CreateDirectory(fullRoot);
        _workRoot = NormalizeDir(fullRoot);
        _targetId = targetId;
        _targetEpoch = targetEpoch;
        _onProcessExited = onProcessExited;
    }

    public string WorkRoot => _workRoot;

    public ExecutionBinding Bind(string? requestedCwd)
    {
        var cwd = ResolveContainedPath(requestedCwd, allowMissing: false, defaultToRoot: true) ?? _workRoot;
        if (!Directory.Exists(cwd)) cwd = _workRoot;
        var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "sh";
        return new ExecutionBinding(_targetId, cwd, shell, _targetEpoch, _workRoot);
    }

    public async ValueTask<TargetFileReadResult> ReadFileAsync(NodeFileReadRequest req, CancellationToken ct)
    {
        if (!MatchesBinding(req.Binding)) return new(false, string.Empty, 0, false, "binding_mismatch");
        var resolved = ResolveContainedPath(req.Path, allowMissing: false, baseDir: req.Binding.Cwd);
        if (resolved is null) return new(false, string.Empty, 0, false, "path_outside_work_root");

        var info = new FileInfo(resolved);
        if (!info.Exists) return new(false, string.Empty, 0, false, "file_not_found");
        if (IsSymlinkEscapingRoot(info)) return new(false, string.Empty, 0, false, "path_outside_work_root");

        var bounded = Math.Clamp(req.MaxChars, 64, 64_000);
        await using var stream = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var sb = new StringBuilder(Math.Min(bounded + 1, 4096));
        var buf = new char[1024];
        while (sb.Length <= bounded && stream.Position < MaxReadBytes)
        {
            var remaining = bounded + 1 - sb.Length;
            var n = await reader.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, remaining)), ct).ConfigureAwait(false);
            if (n <= 0) break;
            sb.Append(buf, 0, n);
        }
        var truncated = sb.Length > bounded || stream.Length > MaxReadBytes;
        var content = sb.Length > bounded ? sb.ToString(0, bounded) : sb.ToString();
        return new(true, content, info.Length, truncated, null);
    }

    public async ValueTask<TargetFileWriteResult> WriteFileAsync(NodeFileWriteRequest req, CancellationToken ct)
    {
        if (!MatchesBinding(req.Binding)) return new(false, 0, "binding_mismatch");
        var resolved = ResolveContainedPath(req.Path, allowMissing: true, baseDir: req.Binding.Cwd);
        if (resolved is null || req.Content is null) return new(false, 0, "path_outside_work_root");
        var bytes = Encoding.UTF8.GetByteCount(req.Content);
        if (bytes > MaxWriteBytes) return new(false, bytes, "write_size_limit_exceeded");

        var parent = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        await File.WriteAllTextAsync(resolved, req.Content, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return new(true, bytes, null);
    }

    public async ValueTask<TargetFileWriteResult> EditFileAsync(NodeFileEditRequest req, CancellationToken ct)
    {
        if (!MatchesBinding(req.Binding)) return new(false, 0, "binding_mismatch");
        var resolved = ResolveContainedPath(req.Path, allowMissing: false, baseDir: req.Binding.Cwd);
        if (resolved is null) return new(false, 0, "path_outside_work_root");
        var info = new FileInfo(resolved);
        if (!info.Exists) return new(false, 0, "file_not_found");
        if (info.Length > MaxEditFileBytes) return new(false, 0, "edit_file_too_large");

        var text = await File.ReadAllTextAsync(resolved, Encoding.UTF8, ct).ConfigureAwait(false);
        var idx = text.IndexOf(req.OldText, StringComparison.Ordinal);
        if (idx < 0) return new(false, 0, "old_text_not_found");
        if (!req.ReplaceAll && text.IndexOf(req.OldText, idx + req.OldText.Length, StringComparison.Ordinal) >= 0)
            return new(false, 0, "old_text_not_unique");

        var next = req.ReplaceAll
            ? text.Replace(req.OldText, req.NewText, StringComparison.Ordinal)
            : string.Concat(text.AsSpan(0, idx), req.NewText, text.AsSpan(idx + req.OldText.Length));
        var bytes = Encoding.UTF8.GetByteCount(next);
        if (bytes > MaxWriteBytes) return new(false, bytes, "write_size_limit_exceeded");

        await File.WriteAllTextAsync(resolved, next, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return new(true, bytes, null);
    }

    public async ValueTask<TargetProcessStartResult> StartCommandAsync(NodeCommandDispatch req, CancellationToken ct)
    {
        if (!MatchesBinding(req.Binding))
            return new(false, null, null, string.Empty, string.Empty, true, false, "binding_mismatch");
        if (_processes.Count >= MaxConcurrentProcesses)
            return new(false, null, null, string.Empty, string.Empty, true, false, "max_concurrent_processes_exceeded");

        var workDir = ResolveContainedPath(req.WorkDir, allowMissing: false, defaultToRoot: true, baseDir: req.Binding.Cwd);
        if (workDir is null || !Directory.Exists(workDir)) workDir = _workRoot;

        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(req.Command);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(req.Command);
        }

        if (!string.IsNullOrWhiteSpace(req.EphemeralApiBearerToken))
        {
            psi.Environment[ExecutionNodeProtocolLimits.EphemeralTokenEnvVar] = req.EphemeralApiBearerToken;
        }
        else
        {
            psi.Environment.Remove(ExecutionNodeProtocolLimits.EphemeralTokenEnvVar);
        }

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var handleId = "proc-" + Guid.NewGuid().ToString("N")[..12];
        var entry = new ProcessEntry { HandleId = handleId, DispatchId = req.DispatchId, Proc = proc };
        proc.OutputDataReceived += (_, e) => entry.Append(entry.Stdout, e.Data);
        proc.ErrorDataReceived += (_, e) => entry.Append(entry.Stderr, e.Data);
        proc.Exited += (_, _) =>
        {
            lock (entry.Gate)
            {
                entry.Exited = true;
                try { entry.ExitCode = proc.ExitCode; } catch { /* ignore */ }
            }
            _onProcessExited?.Invoke(new NodeProcessExited(entry.DispatchId, entry.HandleId, entry.ExitCode));
        };

        _processes[handleId] = entry;
        try
        {
            if (!proc.Start())
            {
                _processes.TryRemove(handleId, out _);
                entry.Dispose();
                return new(false, null, null, string.Empty, string.Empty, true, false, "process_start_failed");
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var waitTimeout = req.Background
                ? TimeSpan.FromMilliseconds(Math.Min(150, Math.Max(0, req.Timeout.TotalMilliseconds)))
                : (req.Timeout > TimeSpan.Zero ? req.Timeout : TimeSpan.FromSeconds(30));

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(waitTimeout);
            try
            {
                await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                var (o, e, trunc, _, code) = entry.Drain();
                _processes.TryRemove(handleId, out _);
                entry.Dispose();
                return new(true, null, code ?? 0, o, e, Completed: true, trunc, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var (o, e, trunc, exited, code) = entry.Drain();
                if (exited)
                {
                    _processes.TryRemove(handleId, out _);
                    entry.Dispose();
                    return new(true, null, code ?? 0, o, e, Completed: true, trunc, null);
                }
                return new(true, handleId, null, o, e, Completed: false, trunc, null);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _processes.TryRemove(handleId, out _);
            entry.Dispose();
            return new(false, null, null, string.Empty, string.Empty, true, false, ex.GetType().Name);
        }
    }

    public async ValueTask<TargetProcessIoResult> WriteStdinAsync(NodeWriteStdinRequest req, CancellationToken ct)
    {
        if (!MatchesBinding(req.Binding)) return new(false, true, null, string.Empty, string.Empty, false, "binding_mismatch");
        if (!_processes.TryGetValue(req.ProcessHandleId, out var entry))
            return new(false, true, null, string.Empty, string.Empty, false, "process_not_found");

        if (!string.IsNullOrEmpty(req.StdinText) && !entry.Exited)
        {
            await entry.Proc.StandardInput.WriteAsync(req.StdinText.AsMemory(), ct).ConfigureAwait(false);
            await entry.Proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        if (req.CloseStdin && !entry.Exited)
        {
            entry.Proc.StandardInput.Close();
        }

        if (req.WaitMs > 0 && !entry.Exited)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(Math.Clamp(req.WaitMs, 10, 30_000));
            try { await entry.Proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var (o, e, trunc, exited, code) = entry.Drain();
        if (exited)
        {
            _processes.TryRemove(req.ProcessHandleId, out _);
            entry.Dispose();
        }
        return new(true, exited, code, o, e, trunc, null);
    }

    public bool TerminateProcess(NodeTerminateProcessRequest req)
    {
        if (!MatchesBinding(req.Binding) || !_processes.TryRemove(req.ProcessHandleId, out var entry)) return false;
        try
        {
            if (!entry.Proc.HasExited) entry.Proc.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
        entry.Dispose();
        return true;
    }

    public WorkspaceDiscoveryResult DiscoverWorkspace(NodeDiscoverRequest req)
    {
        if (!MatchesBinding(req.Binding))
            return new(Array.Empty<SkillMetadata>(), null, string.Empty, true, "binding_mismatch");

        var cwd = ResolveContainedPath(req.Binding.Cwd, allowMissing: false, defaultToRoot: true);
        if (cwd is null || !Directory.Exists(cwd))
            return new(Array.Empty<SkillMetadata>(), null, string.Empty, true, "cwd_not_allowlisted");

        var agentsPath = Path.Combine(cwd, "AGENTS.md");
        string? escaped = null;
        var hash = string.Empty;
        if (File.Exists(agentsPath))
        {
            var info = new FileInfo(agentsPath);
            if (!IsSymlinkEscapingRoot(info) && info.Length <= MaxEditFileBytes)
            {
                var raw = File.ReadAllText(agentsPath, Encoding.UTF8);
                hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
                escaped = MessageMarkers.EscapeExternalControlTags(raw);
            }
        }
        return new(Array.Empty<SkillMetadata>(), escaped, hash, false, null);
    }

    public void KillAllProcesses()
    {
        foreach (var key in _processes.Keys.ToArray())
        {
            if (_processes.TryRemove(key, out var entry))
            {
                try { if (!entry.Proc.HasExited) entry.Proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                entry.Dispose();
            }
        }
    }

    public void Dispose() => KillAllProcesses();

    private bool MatchesBinding(ExecutionBinding? binding)
        => binding is not null
           && string.Equals(binding.TargetId, _targetId, StringComparison.Ordinal)
           && binding.TargetEpoch == _targetEpoch;

    private string? ResolveContainedPath(
        string? path,
        bool allowMissing,
        bool defaultToRoot = false,
        string? baseDir = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return defaultToRoot ? _workRoot : null;

        var trimmed = path.Trim();
        var rootBase = string.IsNullOrWhiteSpace(baseDir) ? _workRoot : NormalizeDir(baseDir);
        var candidate = Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(rootBase, trimmed));
        var normalized = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(normalized, _workRoot, cmp)
            && !normalized.StartsWith(_workRoot + Path.DirectorySeparatorChar, cmp))
        {
            return null;
        }
        if (!allowMissing && !File.Exists(candidate) && !Directory.Exists(candidate))
            return candidate;
        return candidate;
    }

    private bool IsSymlinkEscapingRoot(FileInfo info)
    {
        if (string.IsNullOrEmpty(info.LinkTarget)) return false;
        var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
        if (resolved is null) return true;
        var full = resolved.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return !string.Equals(full, _workRoot, cmp)
            && !full.StartsWith(_workRoot + Path.DirectorySeparatorChar, cmp);
    }

    private static string NormalizeDir(string dir)
        => Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
