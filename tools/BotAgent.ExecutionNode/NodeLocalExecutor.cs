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
        public readonly TaskCompletionSource StdoutEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource StderrEof = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
    private readonly string _realWorkRoot;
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
        _realWorkRoot = TryResolveRealDirectoryPath(_workRoot) ?? _workRoot;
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
        if (HasEscapingSymlinkInChain(resolved)) return new(false, string.Empty, 0, false, "path_outside_work_root");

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
        if (HasEscapingSymlinkInChain(resolved)) return new(false, 0, "path_outside_work_root");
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
        if (HasEscapingSymlinkInChain(resolved)) return new(false, 0, "path_outside_work_root");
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
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) entry.StdoutEof.TrySetResult();
            else entry.Append(entry.Stdout, e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) entry.StderrEof.TrySetResult();
            else entry.Append(entry.Stderr, e.Data);
        };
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
                await WaitStreamEofBoundedAsync(entry).ConfigureAwait(false);
                var (o, e, trunc, _, code) = entry.Drain();
                _processes.TryRemove(handleId, out _);
                entry.Dispose();
                return new(true, null, code ?? 0, o, e, Completed: true, trunc, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (entry.Exited)
                {
                    await WaitStreamEofBoundedAsync(entry).ConfigureAwait(false);
                    var (eo, ee, etrunc, _, ecode) = entry.Drain();
                    _processes.TryRemove(handleId, out _);
                    entry.Dispose();
                    return new(true, null, ecode ?? 0, eo, ee, Completed: true, etrunc, null);
                }

                if (!req.Background)
                {
                    // Kill timed-out synchronous commands so failed sync waits cannot exhaust process slots.
                    _processes.TryRemove(handleId, out _);
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                    await WaitStreamEofBoundedAsync(entry).ConfigureAwait(false);
                    var (to, te, ttrunc, _, _) = entry.Drain();
                    entry.Dispose();
                    return new(false, null, null, to, te, Completed: false, ttrunc, "command_timeout");
                }

                var (o, e, trunc, _, _) = entry.Drain();
                return new(true, handleId, null, o, e, Completed: false, trunc, null);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _processes.TryRemove(handleId, out _);
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            entry.Dispose();
            throw;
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

        if (entry.Exited)
        {
            await WaitStreamEofBoundedAsync(entry).ConfigureAwait(false);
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
        var agentsInfo = new FileInfo(agentsPath);
        if (agentsInfo.Exists || agentsInfo.LinkTarget is not null)
        {
            if (HasEscapingSymlinkInChain(agentsPath))
                return new(Array.Empty<SkillMetadata>(), null, string.Empty, true, "agents_md_symlink_escape");

            if (agentsInfo.Exists && agentsInfo.Length <= MaxEditFileBytes)
            {
                try
                {
                    var raw = File.ReadAllText(agentsPath, Encoding.UTF8);
                    hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
                    escaped = MessageMarkers.EscapeExternalControlTags(raw);
                }
                catch (IOException)
                {
                    return new(Array.Empty<SkillMetadata>(), null, string.Empty, true, "agents_md_io_error");
                }
            }
        }
        return new(Array.Empty<SkillMetadata>(), escaped, hash, false, null);
    }

    public TargetDirectoryListResult ListDirectories(NodeListDirectoriesRequest req)
    {
        var suggested = SensitiveDirectoryFilter.IsSensitivePath(_workRoot) || SensitiveDirectoryFilter.IsUncOrDevicePath(_workRoot)
            ? Array.Empty<string>()
            : new[] { _workRoot };
        if (!string.IsNullOrEmpty(req.RequestedPath) && SensitiveDirectoryFilter.HasInvalidPathChars(req.RequestedPath))
            return new(false, _targetId, string.Empty, null, suggested, Array.Empty<TargetDirectoryEntry>(), "invalid_path");
        if (SensitiveDirectoryFilter.IsUncOrDevicePath(req.RequestedPath) || SensitiveDirectoryFilter.IsSensitivePath(req.RequestedPath))
            return new(false, _targetId, string.Empty, null, suggested, Array.Empty<TargetDirectoryEntry>(), "path_forbidden");

        var resolved = ResolveContainedPath(req.RequestedPath, allowMissing: false, defaultToRoot: true, baseDir: _workRoot);
        if (resolved is null)
            return new(false, _targetId, string.Empty, null, suggested, Array.Empty<TargetDirectoryEntry>(), "path_outside_work_root");
        if (SensitiveDirectoryFilter.IsUncOrDevicePath(resolved) || SensitiveDirectoryFilter.IsSensitivePath(resolved))
            return new(false, _targetId, string.Empty, null, suggested, Array.Empty<TargetDirectoryEntry>(), "path_forbidden");
        if (!TryResolveContainedRealDirectory(resolved, out var realDir, out var resolveError) || realDir is null)
            return new(false, _targetId, string.Empty, null, suggested, Array.Empty<TargetDirectoryEntry>(), resolveError ?? "path_forbidden");

        var dirInfo = new DirectoryInfo(realDir);
        if (!dirInfo.Exists)
            return new(false, _targetId, resolved, null, suggested, Array.Empty<TargetDirectoryEntry>(), "directory_not_found");

        var entries = new List<TargetDirectoryEntry>();
        try
        {
            foreach (var sub in dirInfo.EnumerateDirectories())
            {
                if (SensitiveDirectoryFilter.IsSensitiveDirectoryName(sub.Name)
                    || SensitiveDirectoryFilter.IsUncOrDevicePath(sub.FullName)
                    || SensitiveDirectoryFilter.IsSensitivePath(sub.FullName)
                    || HasEscapingSymlinkInChain(sub.FullName)
                    || !TryResolveContainedRealDirectory(sub.FullName, out var subReal, out _)
                    || string.IsNullOrWhiteSpace(subReal))
                {
                    continue;
                }
                entries.Add(new TargetDirectoryEntry(sub.Name, sub.FullName, HasNodeWorkspaceMarker(sub)));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Keep partial safe directory list on access boundary.
        }

        entries.Sort(static (a, b) =>
        {
            var markerCmp = b.HasWorkspaceMarker.CompareTo(a.HasWorkspaceMarker);
            return markerCmp != 0 ? markerCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        if (entries.Count > 80) entries.RemoveRange(80, entries.Count - 80);

        var normalizedCurrent = NormalizeDir(dirInfo.FullName);
        string? parentPath = null;
        if (!IsSameDir(normalizedCurrent, _workRoot) && dirInfo.Parent is { } parent)
        {
            var normalizedParent = NormalizeDir(parent.FullName);
            if (IsWithinWorkRoot(normalizedParent) && !SensitiveDirectoryFilter.IsSensitivePath(normalizedParent))
                parentPath = normalizedParent;
        }

        return new(true, _targetId, dirInfo.FullName, parentPath, suggested, entries, null);
    }

    private static bool HasNodeWorkspaceMarker(DirectoryInfo sub)
    {
        try
        {
            if (new DirectoryInfo(Path.Combine(sub.FullName, ".git")).Exists) return true;
            if (new FileInfo(Path.Combine(sub.FullName, "AGENTS.md")).Exists) return true;
            if (new FileInfo(Path.Combine(sub.FullName, "package.json")).Exists) return true;
            return sub.EnumerateFiles("*.sln", SearchOption.TopDirectoryOnly).Any()
                || sub.EnumerateFiles("*.slnx", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSameDir(string a, string b)
        => string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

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
        if (!IsWithinWorkRoot(normalized) || HasEscapingSymlinkInChain(candidate))
        {
            return null;
        }
        if (!allowMissing && !File.Exists(candidate) && !Directory.Exists(candidate))
            return candidate;
        return candidate;
    }

    private bool IsWithinWorkRoot(string normalizedPath)
        => IsUnderPrefix(normalizedPath, _workRoot) || IsUnderPrefix(normalizedPath, _realWorkRoot);

    private static bool IsUnderPrefix(string candidate, string root)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(candidate, root, cmp)
            || candidate.StartsWith(root + Path.DirectorySeparatorChar, cmp);
    }

    private bool HasEscapingSymlinkInChain(string candidateFullPath)
    {
        var hops = 0;
        return !TryResolveContainedRealPathCore(
            candidateFullPath,
            directoryOnly: false,
            requireSensitiveCheck: false,
            ref hops,
            out _,
            out _);
    }

    private bool TryResolveContainedRealDirectory(string candidateFullPath, out string? realPath, out string? errorCode)
    {
        var hops = 0;
        return TryResolveContainedRealPathCore(
            candidateFullPath,
            directoryOnly: true,
            requireSensitiveCheck: true,
            ref hops,
            out realPath,
            out errorCode);
    }

    private bool TryResolveContainedRealPathCore(
        string candidateFullPath,
        bool directoryOnly,
        bool requireSensitiveCheck,
        ref int hops,
        out string? realPath,
        out string? errorCode)
    {
        realPath = null;
        errorCode = null;
        var full = NormalizeDir(candidateFullPath);
        if (!IsWithinWorkRoot(full))
        {
            errorCode = "path_outside_work_root";
            return false;
        }
        if (requireSensitiveCheck && (SensitiveDirectoryFilter.IsUncOrDevicePath(full) || SensitiveDirectoryFilter.IsSensitivePath(full)))
        {
            errorCode = "path_forbidden";
            return false;
        }

        var baseRoot = IsUnderPrefix(full, _workRoot) ? _workRoot : _realWorkRoot;
        var relative = Path.GetRelativePath(baseRoot, full);
        if (relative == ".")
        {
            realPath = baseRoot;
            return true;
        }

        var current = baseRoot;
        var parentMissing = false;
        foreach (var seg in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                errorCode = "path_outside_work_root";
                return false;
            }

            current = Path.Combine(current, seg);
            if (requireSensitiveCheck && (SensitiveDirectoryFilter.IsUncOrDevicePath(current) || SensitiveDirectoryFilter.IsSensitivePath(current)))
            {
                errorCode = "path_forbidden";
                return false;
            }
            if (parentMissing) continue;

            var dirInfo = new DirectoryInfo(current);
            var fileInfo = directoryOnly ? null : new FileInfo(current);
            var isLink = IsLinkSegment(current, fileInfo, dirInfo, directoryOnly);
            if (!isLink)
            {
                var exists = directoryOnly ? dirInfo.Exists : (fileInfo!.Exists || dirInfo.Exists);
                if (!exists) parentMissing = true;
                continue;
            }

            if (++hops > 16 || !TryFollowContainedLinkHop(
                    fileInfo, dirInfo, directoryOnly, requireSensitiveCheck, ref hops, out var resolvedTarget, out errorCode))
            {
                errorCode ??= directoryOnly ? "path_forbidden" : "path_outside_work_root";
                return false;
            }

            current = resolvedTarget!;
        }

        if (!IsWithinWorkRoot(current))
        {
            errorCode = "path_outside_work_root";
            return false;
        }
        if (requireSensitiveCheck && (SensitiveDirectoryFilter.IsUncOrDevicePath(current) || SensitiveDirectoryFilter.IsSensitivePath(current)))
        {
            errorCode = "path_forbidden";
            return false;
        }

        realPath = current;
        return true;
    }

    private static bool IsLinkSegment(string current, FileInfo? fileInfo, DirectoryInfo dirInfo, bool directoryOnly)
    {
        if (dirInfo.LinkTarget is not null || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            return true;
        if (!directoryOnly)
            return fileInfo!.LinkTarget is not null || (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint));
        var probeFile = new FileInfo(current);
        return probeFile.LinkTarget is not null || (probeFile.Exists && probeFile.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    private bool TryFollowContainedLinkHop(
        FileInfo? fileInfo,
        DirectoryInfo dirInfo,
        bool directoryOnly,
        bool requireSensitiveCheck,
        ref int hops,
        out string? resolvedTarget,
        out string? errorCode)
    {
        resolvedTarget = null;
        errorCode = null;
        FileSystemInfo? resolved;
        try
        {
            resolved = !directoryOnly && fileInfo is not null && (fileInfo.LinkTarget is not null || fileInfo.Exists)
                ? fileInfo.ResolveLinkTarget(returnFinalTarget: false)
                : dirInfo.ResolveLinkTarget(returnFinalTarget: false);
        }
        catch (Exception)
        {
            errorCode = directoryOnly ? "path_forbidden" : "path_outside_work_root";
            return false;
        }

        if (resolved is null || !SensitiveDirectoryFilter.TryNormalizeLinkTargetPath(resolved.FullName, out var normalizedTarget))
        {
            errorCode = directoryOnly ? "path_forbidden" : "path_outside_work_root";
            return false;
        }

        var targetFull = NormalizeDir(normalizedTarget);
        if (!TryResolveContainedRealPathCore(targetFull, directoryOnly, requireSensitiveCheck, ref hops, out var nextResolved, out errorCode)
            || string.IsNullOrWhiteSpace(nextResolved))
        {
            return false;
        }

        if (directoryOnly && !new DirectoryInfo(nextResolved).Exists)
        {
            errorCode = "path_forbidden";
            return false;
        }

        resolvedTarget = nextResolved;
        return true;
    }

    private static string? TryResolveRealDirectoryPath(string dirPath)
    {
        var hops = 0;
        return TryResolveRealDirectoryPathCore(dirPath, ref hops);
    }

    private static string? TryResolveRealDirectoryPathCore(string dirPath, ref int hops)
    {
        try
        {
            var full = Path.GetFullPath(dirPath);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var current = root;
            var relative = Path.GetRelativePath(root, full);
            if (relative == ".") return NormalizeDir(current);

            foreach (var seg in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                current = Path.Combine(current, seg);
                var dir = new DirectoryInfo(current);
                if (!dir.Exists) break;
                if (dir.LinkTarget is not null || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (++hops > 16) return null;
                    var resolved = dir.ResolveLinkTarget(returnFinalTarget: false);
                    if (resolved is null
                        || !SensitiveDirectoryFilter.TryNormalizeLinkTargetPath(resolved.FullName, out var normalizedTarget))
                    {
                        return null;
                    }
                    var next = TryResolveRealDirectoryPathCore(normalizedTarget, ref hops);
                    if (next is null) return null;
                    current = next;
                }
            }
            return NormalizeDir(current);
        }
        catch
        {
            return null;
        }
    }

    private static async Task WaitStreamEofBoundedAsync(ProcessEntry entry)
    {
        try
        {
            await Task.WhenAll(entry.StdoutEof.Task, entry.StderrEof.Task)
                .WaitAsync(TimeSpan.FromMilliseconds(500))
                .ConfigureAwait(false);
        }
        catch (TimeoutException) { /* bounded wait for trailing async stream lines */ }
    }

    private static string NormalizeDir(string dir)
        => Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
