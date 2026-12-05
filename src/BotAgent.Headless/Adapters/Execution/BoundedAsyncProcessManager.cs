using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>
/// Bounded async process registry enforcing bot-host memory budgets:
/// &lt;= 2 MiB per process output ring buffer, &lt;= 16 MiB global output budget, &lt;= 16 concurrent handles.
/// </summary>
public sealed class BoundedAsyncProcessManager : IDisposable
{
    public const int MaxBufferBytesPerProcess = 2 * 1024 * 1024;
    public const int MaxGlobalBufferBytes = 16 * 1024 * 1024;
    public const int MaxConcurrentProcesses = 16;

    private readonly ConcurrentDictionary<string, ProcessEntry> _processes = new(StringComparer.Ordinal);
    private readonly string _shellExecutable;
    private readonly string _shellArgFlag;
    private long _globalBufferBytes;
    private bool _disposed;

    public BoundedAsyncProcessManager(string? shellExecutable = null, string? shellArgFlag = null)
    {
        if (!string.IsNullOrWhiteSpace(shellExecutable))
        {
            _shellExecutable = shellExecutable;
            _shellArgFlag = shellArgFlag ?? "-lc";
        }
        else if (OperatingSystem.IsWindows())
        {
            _shellExecutable = "cmd.exe";
            _shellArgFlag = "/c";
        }
        else
        {
            _shellExecutable = "/bin/bash";
            _shellArgFlag = "-lc";
        }
    }

    public int ActiveCount => _processes.Count;
    public long CurrentGlobalBufferBytes => Interlocked.Read(ref _globalBufferBytes);

    public async ValueTask<TargetProcessStartResult> StartAsync(
        ExecutionBinding binding, string command, string? workDirOverride, TimeSpan waitTimeout, bool background, CancellationToken ct)
    {
        if (_disposed) return new(false, null, null, "", "", false, false, "execution_target_disposed");
        if (string.IsNullOrWhiteSpace(command)) return new(false, null, null, "", "", true, false, "command_required");
        if (_processes.Count >= MaxConcurrentProcesses) return new(false, null, null, "", "", false, false, "too_many_async_processes");

        var workDir = !string.IsNullOrWhiteSpace(workDirOverride) ? workDirOverride : binding.Cwd;
        var resolvedDir = Directory.Exists(workDir) ? workDir : (Directory.Exists(binding.Cwd) ? binding.Cwd : Directory.GetCurrentDirectory());

        var psi = new ProcessStartInfo(_shellExecutable)
        {
            WorkingDirectory = resolvedDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(_shellArgFlag);
        psi.ArgumentList.Add(command);

        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return new(false, null, null, "", "", true, false, "process_start_failed");
            }
        }
        catch (Exception ex)
        {
            process.Dispose();
            return new(false, null, null, "", "", true, false, "process_start_failed:" + ex.GetType().Name);
        }

        var handleId = Guid.NewGuid().ToString("N")[..12];
        var entry = new ProcessEntry(handleId, binding.TargetId, binding.TargetEpoch, process, this);
        _processes[handleId] = entry;
        entry.StartPumps();

        try
        {
            if (!background)
            {
                await WaitBoundedAsync(entry, waitTimeout, ct).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(Math.Min(50, (int)Math.Max(0, waitTimeout.TotalMilliseconds)), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CleanupEntryAsync(handleId).ConfigureAwait(false);
            throw;
        }

        var timedOut = !background && !entry.HasExited;
        if (timedOut)
        {
            await entry.TerminateAndWaitPumpsAsync().ConfigureAwait(false);
        }

        var (stdout, stderr, truncated) = entry.DrainIncremental();
        var completed = !timedOut && entry.HasExited;
        int? exitCode = completed ? entry.SafeExitCode : null;
        if (completed || timedOut)
        {
            await CleanupEntryAsync(handleId).ConfigureAwait(false);
            return timedOut
                ? new(false, null, null, stdout, stderr, false, truncated, "command_timeout")
                : new(true, null, exitCode, stdout, stderr, true, truncated, null);
        }

        return new(true, handleId, null, stdout, stderr, false, truncated, null);
    }

    public async ValueTask<TargetProcessIoResult> WriteStdinAsync(
        ExecutionBinding binding, string processHandleId, string? stdinText, bool closeStdin, TimeSpan waitTimeout, CancellationToken ct)
    {
        if (!_processes.TryGetValue(processHandleId, out var entry))
        {
            return new(false, true, null, "", "", false, "process_not_found");
        }

        if (!entry.MatchesBinding(binding))
        {
            return new(false, false, null, "", "", false, "binding_mismatch");
        }

        if (!string.IsNullOrEmpty(stdinText))
        {
            try
            {
                await entry.WriteStdinAsync(stdinText, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return new(false, entry.HasExited, entry.SafeExitCode, "", "", false, "stdin_write_failed");
            }
        }

        if (closeStdin)
        {
            entry.CloseStdin();
        }

        await WaitBoundedAsync(entry, waitTimeout, ct).ConfigureAwait(false);
        var (stdout, stderr, truncated) = entry.DrainIncremental();
        var exited = entry.HasExited;
        var exitCode = exited ? entry.SafeExitCode : (int?)null;
        if (exited)
        {
            await CleanupEntryAsync(processHandleId).ConfigureAwait(false);
        }

        return new(true, exited, exitCode, stdout, stderr, truncated, null);
    }

    public async ValueTask<bool> TerminateAsync(ExecutionBinding binding, string processHandleId)
    {
        if (!_processes.TryGetValue(processHandleId, out var entry)) return false;
        if (!entry.MatchesBinding(binding)) return false;
        await CleanupEntryAsync(processHandleId).ConfigureAwait(false);
        return true;
    }

    private static async Task WaitBoundedAsync(ProcessEntry entry, TimeSpan waitTimeout, CancellationToken ct)
    {
        var bounded = TimeSpan.FromMilliseconds(Math.Clamp((long)waitTimeout.TotalMilliseconds, 0, 30_000));
        if (bounded <= TimeSpan.Zero || entry.HasExited) return;
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delayCts.CancelAfter(bounded);
        try
        {
            await entry.ExitTask.WaitAsync(delayCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Process is still running after bounded wait; leave live handle for write_stdin.
        }
    }

    private async Task CleanupEntryAsync(string handleId)
    {
        if (_processes.TryRemove(handleId, out var entry))
        {
            await entry.DisposeAndReclaimAsync().ConfigureAwait(false);
        }
    }

    private int ReserveGlobalBytes(int requested)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _globalBufferBytes);
            var available = (int)Math.Max(0, MaxGlobalBufferBytes - current);
            var granted = Math.Min(requested, available);
            if (granted == 0) return 0;
            if (Interlocked.CompareExchange(ref _globalBufferBytes, current + granted, current) == current)
                return granted;
        }
    }

    private void ReleaseGlobalBytes(int released)
    {
        if (released <= 0) return;
        Interlocked.Add(ref _globalBufferBytes, -released);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var key in _processes.Keys.ToArray())
        {
            if (_processes.TryRemove(key, out var entry))
            {
                entry.ForceKillSync();
            }
        }
    }

    private sealed class ProcessEntry
    {
        private readonly string _handleId;
        private readonly string _targetId;
        private readonly long _targetEpoch;
        private readonly Process _process;
        private readonly BoundedAsyncProcessManager _owner;
        private readonly object _lock = new();
        private readonly StringBuilder _stdout = new();
        private readonly StringBuilder _stderr = new();
        private int _reservedBytes;
        private bool _truncated;
        private bool _disposed;
        private Task? _stdoutPump;
        private Task? _stderrPump;

        public ProcessEntry(string handleId, string targetId, long targetEpoch, Process process, BoundedAsyncProcessManager owner)
        {
            _handleId = handleId;
            _targetId = targetId;
            _targetEpoch = targetEpoch;
            _process = process;
            _owner = owner;
            ExitTask = WaitForProcessExitAsync();
        }

        public Task ExitTask { get; }
        public bool HasExited { get { try { return _process.HasExited; } catch { return true; } } }
        public int? SafeExitCode { get { try { return _process.HasExited ? _process.ExitCode : null; } catch { return null; } } }

        public bool MatchesBinding(ExecutionBinding b)
            => string.Equals(_targetId, b.TargetId, StringComparison.Ordinal) && _targetEpoch == b.TargetEpoch;

        public void StartPumps()
        {
            _stdoutPump = PumpStreamAsync(_process.StandardOutput, isStdout: true);
            _stderrPump = PumpStreamAsync(_process.StandardError, isStdout: false);
        }

        public async Task WriteStdinAsync(string text, CancellationToken ct)
        {
            await _process.StandardInput.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }

        public void CloseStdin()
        {
            try { _process.StandardInput.Close(); } catch { }
        }

        public (string Stdout, string Stderr, bool Truncated) DrainIncremental()
        {
            lock (_lock)
            {
                var outText = _stdout.ToString();
                var errText = _stderr.ToString();
                var truncated = _truncated;
                _stdout.Clear();
                _stderr.Clear();
                _truncated = false;
                var drainedBytes = Encoding.UTF8.GetByteCount(outText) + Encoding.UTF8.GetByteCount(errText);
                var release = Math.Min(_reservedBytes, drainedBytes);
                _reservedBytes -= release;
                _owner.ReleaseGlobalBytes(release);
                return (outText, errText, truncated);
            }
        }

        public async Task TerminateAndWaitPumpsAsync()
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            try
            {
                if (_stdoutPump is not null) await _stdoutPump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                if (_stderrPump is not null) await _stderrPump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch { }
        }

        public async Task DisposeAndReclaimAsync()
        {
            ForceKillSync();
            try
            {
                if (_stdoutPump is not null) await _stdoutPump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                if (_stderrPump is not null) await _stderrPump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch { }
        }

        public void ForceKillSync()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            try { _process.Dispose(); } catch { }
            lock (_lock)
            {
                _stdout.Clear();
                _stderr.Clear();
                _owner.ReleaseGlobalBytes(_reservedBytes);
                _reservedBytes = 0;
            }
        }

        private async Task WaitForProcessExitAsync()
        {
            try
            {
                await _process.WaitForExitAsync().ConfigureAwait(false);
                if (_stdoutPump is not null) await _stdoutPump.ConfigureAwait(false);
                if (_stderrPump is not null) await _stderrPump.ConfigureAwait(false);
            }
            catch { }
        }

        private async Task PumpStreamAsync(StreamReader reader, bool isStdout)
        {
            var buf = new char[2048];
            try
            {
                while (true)
                {
                    var n = await reader.ReadAsync(buf.AsMemory()).ConfigureAwait(false);
                    if (n == 0) break;
                    var chunk = new string(buf, 0, n);
                    var bytes = Encoding.UTF8.GetByteCount(chunk);
                    lock (_lock)
                    {
                        var perProcRemaining = MaxBufferBytesPerProcess - _reservedBytes;
                        var grant = perProcRemaining > 0 ? _owner.ReserveGlobalBytes(Math.Min(bytes, perProcRemaining)) : 0;
                        if (grant <= 0)
                        {
                            _truncated = true;
                            continue;
                        }
                        if (grant < bytes)
                        {
                            _truncated = true;
                        }
                        _reservedBytes += grant;
                        var sb = isStdout ? _stdout : _stderr;
                        sb.Append(chunk);
                    }
                }
            }
            catch { }
        }
    }
}
