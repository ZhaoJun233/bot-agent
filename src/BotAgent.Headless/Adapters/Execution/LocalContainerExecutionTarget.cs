using System.Text;
using BotAgent.Domain.Agent;
using BotAgent.Domain.Ports;
using BotAgent.Services.Agent;

namespace BotAgent.Headless.Adapters.Execution;

/// <summary>
/// Phase B local container execution target implementing IExecutionTarget:
/// bounded read/write, exact edit_file, bounded async shell/write_stdin, and Q6 workspace discovery.
/// Owns all direct filesystem/process IO cleanly inside Adapters/Execution/.
/// </summary>
public sealed class LocalContainerExecutionTarget : IExecutionTarget, IDisposable
{
    public const int MaxReadBytes = 64 * 1024;
    public const int MaxWriteBytes = 2 * 1024 * 1024;
    public const int MaxEditFileBytes = 1024 * 1024;

    private readonly Func<string> _defaultWorkingRoot;
    private readonly BoundedAsyncProcessManager _processes;
    private readonly SkillDiscoveryAdapter _discovery;
    private long _epochCounter = 1;

    public LocalContainerExecutionTarget(
        Func<string>? defaultWorkingRoot = null,
        BoundedAsyncProcessManager? processes = null,
        SkillDiscoveryAdapter? discovery = null)
    {
        _defaultWorkingRoot = defaultWorkingRoot ?? (() => "/data");
        _processes = processes ?? new BoundedAsyncProcessManager();
        _discovery = discovery ?? new SkillDiscoveryAdapter();
    }

    public string TargetId => "local.container";

    public ExecutionTargetCapabilities Capabilities { get; } = new(
        SupportsShell: true,
        SupportsFileRead: true,
        SupportsFileWrite: true,
        SupportsEditFile: true,
        SupportsAsyncProcess: true,
        SupportsDocker: true);

    public ValueTask<ExecutionBinding> BindAsync(string requestedCwd, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var root = string.IsNullOrWhiteSpace(_defaultWorkingRoot()) ? "/data" : _defaultWorkingRoot().Trim();
        var cwd = string.IsNullOrWhiteSpace(requestedCwd) ? root : requestedCwd.Trim();
        var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "bash";
        var epoch = Interlocked.Read(ref _epochCounter);
        return ValueTask.FromResult(new ExecutionBinding(TargetId, cwd, shell, epoch, root));
    }

    public async ValueTask<TargetFileReadResult> ReadFileAsync(
        ExecutionBinding binding, string path, int maxChars, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var resolved = ResolvePath(path, binding.Cwd);
        if (resolved is null) return new(false, string.Empty, 0, false, "missing_path");

        var info = new FileInfo(resolved);
        if (!info.Exists) return new(false, string.Empty, 0, false, "file_not_found");

        var boundedChars = Math.Clamp(maxChars, 64, 64_000);
        try
        {
            await using var stream = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var sb = new StringBuilder(Math.Min(boundedChars + 1, 4096));
            var buf = new char[1024];
            while (sb.Length <= boundedChars && stream.Position < MaxReadBytes)
            {
                var remaining = boundedChars + 1 - sb.Length;
                var n = await reader.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, remaining)), ct).ConfigureAwait(false);
                if (n <= 0) break;
                sb.Append(buf, 0, n);
            }

            var truncated = sb.Length > boundedChars || stream.Length > MaxReadBytes;
            var content = sb.Length > boundedChars ? sb.ToString(0, boundedChars) : sb.ToString();
            return new(true, content, info.Length, truncated, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(false, string.Empty, 0, false, "file_not_found");
        }
        catch (Exception ex)
        {
            return new(false, string.Empty, 0, false, "file_read_failed:" + ex.GetType().Name);
        }
    }

    public async ValueTask<TargetFileWriteResult> WriteFileAsync(
        ExecutionBinding binding, string path, string content, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var resolved = ResolvePath(path, binding.Cwd);
        if (resolved is null || content is null) return new(false, 0, "missing_path_or_content");

        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes > MaxWriteBytes) return new(false, bytes, "write_size_limit_exceeded");

        return await WriteUtf8TextAsync(resolved, content, ct).ConfigureAwait(false);
    }

    public async ValueTask<TargetFileWriteResult> EditFileAsync(
        ExecutionBinding binding, string path, string oldText, string newText, bool replaceAll, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var resolved = ResolvePath(path, binding.Cwd);
        if (resolved is null || string.IsNullOrEmpty(oldText) || newText is null)
        {
            return new(false, 0, "invalid_edit_arguments");
        }

        var info = new FileInfo(resolved);
        if (!info.Exists) return new(false, 0, "file_not_found");
        if (info.Length > MaxEditFileBytes) return new(false, 0, "edit_file_too_large");

        string existing;
        try
        {
            await using var stream = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            existing = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(false, 0, "file_not_found");
        }

        var firstIdx = existing.IndexOf(oldText, StringComparison.Ordinal);
        if (firstIdx < 0) return new(false, 0, "edit_target_not_found");

        if (!replaceAll)
        {
            var secondIdx = existing.IndexOf(oldText, firstIdx + oldText.Length, StringComparison.Ordinal);
            if (secondIdx >= 0) return new(false, 0, "edit_target_ambiguous");
        }

        var updated = replaceAll
            ? existing.Replace(oldText, newText, StringComparison.Ordinal)
            : string.Concat(existing.AsSpan(0, firstIdx), newText, existing.AsSpan(firstIdx + oldText.Length));

        if (Encoding.UTF8.GetByteCount(updated) > MaxWriteBytes)
        {
            return new(false, 0, "write_size_limit_exceeded");
        }

        return await WriteUtf8TextAsync(resolved, updated, ct).ConfigureAwait(false);
    }

    public ValueTask<TargetProcessStartResult> StartCommandAsync(
        ExecutionBinding binding, string command, string? workDirOverride, TimeSpan waitTimeout, bool background, CancellationToken ct = default)
    {
        if (!string.Equals(binding.TargetId, TargetId, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(new TargetProcessStartResult(false, null, null, "", "", false, false, "binding_mismatch"));
        }

        return _processes.StartAsync(binding, command, workDirOverride, waitTimeout, background, ct);
    }

    public ValueTask<TargetProcessIoResult> WriteStdinAsync(
        ExecutionBinding binding, string processHandleId, string? stdinText, bool closeStdin, TimeSpan waitTimeout, CancellationToken ct = default)
        => _processes.WriteStdinAsync(binding, processHandleId, stdinText, closeStdin, waitTimeout, ct);

    public ValueTask<bool> TerminateProcessAsync(ExecutionBinding binding, string processHandleId, CancellationToken ct = default)
        => _processes.TerminateAsync(binding, processHandleId);

    public ValueTask<WorkspaceDiscoveryResult> DiscoverWorkspaceAsync(
        ExecutionBinding binding, IReadOnlyList<string> allowlistedRoots, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_discovery.Discover(binding.Cwd, allowlistedRoots));
    }

    public ValueTask<TargetDirectoryListResult> ListDirectoriesAsync(string? requestedPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(LocalDirectoryProbe.ListDirectories(TargetId, _defaultWorkingRoot(), requestedPath));
    }

    public void Dispose() => _processes.Dispose();

    private static async ValueTask<TargetFileWriteResult> WriteUtf8TextAsync(string resolvedPath, string content, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var bytes = Encoding.UTF8.GetBytes(content);
        var info = new FileInfo(resolvedPath);
        await using var stream = info.Open(FileMode.Create, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        return new(true, bytes.LongLength, null);
    }

    private static string? ResolvePath(string? path, string workDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim().Trim('"');
        var baseDir = string.IsNullOrWhiteSpace(workDir) ? Directory.GetCurrentDirectory() : workDir;
        return Path.IsPathRooted(trimmed) ? Path.GetFullPath(trimmed) : Path.GetFullPath(Path.Combine(baseDir, trimmed));
    }
}
