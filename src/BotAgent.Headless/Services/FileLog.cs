using System.IO;
using System.Text;

namespace BotAgent.Services;

/// <summary>
/// 应用日志（headless）：同时写 stdout（容器友好，docker logs 可读）与 logs/botagent.log。
/// 设 BOTAGENT_LOG_FILE=0 可只输出到 stdout。
///
/// 除了“写出去”，这里还是**面板日志页唯一的数据源**：
///   • 每行都进一个内存环形缓冲（<see cref="RecentCapacity" /> 行），面板首屏用 /api/logs 拉它；
///   • 启动时用 <see cref="PreloadRecent" /> 从日志文件尾部回填一段 —— 这样**刷新页面 / 重启进程之后
///     日志页也不是空的**（以前日志只活在浏览器内存里：一刷新就“被清空”，管理员反馈过）。
///   • 通过 <see cref="LineWritten" /> 把同一份文本推给面板（SSE 实时流）。
///
/// 日志会按天滚动（<see cref="MaxLogBytes" /> 写满也滚动一次），旧档 gzip 后保留
/// <see cref="RetentionDays" /> 天再删。保留期按**天**不按份数：日志里有群聊正文，
/// 那是隐私约束（见 AGENTS.md 第 1 节），不是磁盘策略。滚动的实际文件操作在
/// <see cref="LogRotation" /> 里 —— 抽出去是为了让探针能直接验（见 ProductionSpecProbe）。
/// </summary>
public static class FileLog
{
    private static readonly object Gate = new();
    private static readonly object CompressionGate = new();
    private static readonly Queue<string> PendingCompression = new();
    private static Task? _compressionWorker;

    /// <summary>环形缓冲里最多的行数（面板首屏最多也就拉这么多）。</summary>
    public const int RecentCapacity = 600;

    private static readonly Queue<(long Time, string Text, bool CanClassify)> Recent = new();
    private static readonly RuntimeLogFeedBuffer RuntimeFeed = new();

    /// <summary>一条新日志（文本含级别标签、不含时间戳；时间为本地时间毫秒）。面板用它做实时推送。</summary>
    public static event Action<long, string>? LineWritten;

    private static string LogPath => Path.Combine(AppPaths.LogsDir, LogRotation.ActiveFileName);

    /// <summary>单文件上限：写满就滚动一次（10 MiB 约十万行，够排障窗口）。</summary>
    private const long MaxLogBytes = LogRotation.DefaultMaxBytes;

    /// <summary>归档保留天数。按天不按份数：日志里有群聊正文（AGENTS.md 第 1 节），保留期是隐私约束。</summary>
    private const int RetentionDays = LogRotation.DefaultRetentionDays;

    /// <summary>当前 botagent.log 已写字节（-1 = 还没探过）。</summary>
    private static long _activeBytes = -1;

    /// <summary>当前 botagent.log 归属的本地日期（滚动按天）。</summary>
    private static DateOnly _activeDay;

    /// <summary>上次清理归档的日期（一天只扫一次目录）。</summary>
    private static DateOnly? _sweptDay;

    /// <summary>当前日志文件路径（健康日报要报它的大小；文件可能不存在）。</summary>
    public static string LogFilePath => LogPath;

    /// <summary>是否同时写文件（托管侧可关闭）。</summary>
    public static bool WriteToFile { get; set; } = true;

    /// <summary>控制台冗余度：Quiet 只输出 Warning/Error 及以上。</summary>
    public static bool Verbose { get; set; } = true;

    public static void Write(string message) => WriteCore(null, message, warn: false);

    public static void Write(string tag, string message) => WriteCore(tag, message, warn: false);

    /// <summary>警告：无论 Verbose 与否都输出到 stderr。</summary>
    public static void Warn(string tag, string message) => WriteCore(tag, message, warn: true);

    /// <summary>最近若干行（新的在后）。面板 /api/logs 用。</summary>
    public static IReadOnlyList<(long Time, string Text)> RecentLines(int limit)
    {
        lock (Gate)
        {
            var take = Math.Clamp(limit, 1, RecentCapacity);
            return Recent.TakeLast(take).Select(entry => (entry.Time, entry.Text)).ToArray();
        }
    }

    /// <summary>
    /// 启动时从日志文件尾部回填环形缓冲（跨重启的历史）。
    /// 读文件最后一段就够（64KB ≈ 几百行），不整份读 —— 日志文件可能很大。
    /// 解析不出来的行（例如被截断的尾行）原样当文本，时间取“现在”。
    /// </summary>
    public static void PreloadRecent(int limit = 300)
    {
        try
        {
            var path = LogPath;
            if (!File.Exists(path))
            {
                return;
            }

            const int tailBytes = 64 * 1024;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var start = Math.Max(0, stream.Length - tailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[stream.Length - start];
            var read = stream.Read(buffer, 0, buffer.Length);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (start > 0)
            {
                // 从中间截断：丢掉第一段（可能是半个字符/半行）
                var firstBreak = text.IndexOf('\n');
                text = firstBreak >= 0 ? text[(firstBreak + 1)..] : string.Empty;
            }

            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lock (Gate)
            {
                foreach (var raw in lines.TakeLast(Math.Clamp(limit, 1, RecentCapacity)))
                {
                    var line = raw.TrimEnd('\r');
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    var parsed = ParseLine(line);
                    // 持久文本可能含聊天换行伪造的独立前缀，不能再据此前缀分类。
                    Recent.Enqueue((parsed.Time, parsed.Text, false));
                    RuntimeFeed.Append(parsed.Time, parsed.Text, canClassify: false);
                }

                TrimLocked();
            }
        }
        catch
        {
            // 回填失败不影响任何功能（只是首屏少一段历史）
        }
    }

    /// <summary>把文件里的一行拆成（时间毫秒，文本）。解析不了就整行当文本。</summary>
    private static (long Time, string Text) ParseLine(string line)
    {
        // 形如：2026-09-14 23:06:15.683 [Agent] 已启动
        if (line.Length > 24 &&
            DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", null,
                System.Globalization.DateTimeStyles.None, out var at))
        {
            return (new DateTimeOffset(at).ToUnixTimeMilliseconds(), line[24..]);
        }

        return (Clock.Now.ToUnixTimeMilliseconds(), line);
    }

    private static void WriteCore(string? tag, string message, bool warn)
    {
        var text = tag is null
            ? message
            : warn ? $"[{tag}] WARN {message}" : $"[{tag}] {message}";
        var now = Clock.Now;
        var line = $"{Clock.LocalDateTime:yyyy-MM-dd HH:mm:ss.fff} {text}";

        // 1) stdout/stderr：容器日志（第三方 dalvik 等以 stdout 为准）
        if (warn)
        {
            Console.Error.WriteLine(line);
        }
        else if (Verbose)
        {
            Console.WriteLine(line);
        }

        // 2) 文件：便于事后排查
        string? pendingArchiveToCompress = null;
        if (WriteToFile)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(AppPaths.LogsDir);
                    pendingArchiveToCompress = RollIfNeeded();
                    var payload = line + Environment.NewLine;
                    File.AppendAllText(LogPath, payload, Encoding.UTF8);
                    _activeBytes += Encoding.UTF8.GetByteCount(payload);
                }
            }
            catch
            {
                // 日志失败不影响主流程
            }
        }

        if (pendingArchiveToCompress is not null)
        {
            EnqueueCompression(pendingArchiveToCompress);
        }

        // 3) 内存环形缓冲 + 面板实时推送（都放在文件写入之后：面板挂掉也拖不慢主流程）
        lock (Gate)
        {
            Recent.Enqueue((now.ToUnixTimeMilliseconds(), text, true));
            // Separately supplied tags prove the prefix belongs to the logger, not free-form text.
            var trustedTag = tag is not null && tag.IndexOfAny(['[', ']', '\r', '\n']) < 0;
            RuntimeFeed.Append(now.ToUnixTimeMilliseconds(), text, trustedTag);
            TrimLocked();
        }

        try
        {
            LineWritten?.Invoke(now.ToUnixTimeMilliseconds(), text);
        }
        catch
        {
            // UI 推送失败不影响主流程
        }
    }

    /// <summary>
    /// 该滚就滚、该清就清（只在写文件的 <see cref="Gate" /> 锁内调用，所以不必再锁）。
    /// 具体怎么滚、怎么清在 <see cref="LogRotation" /> 里 —— 那里是纯文件操作，探针能直接验。
    /// </summary>
    private static string? RollIfNeeded()
    {
        var today = DateOnly.FromDateTime(Clock.LocalDateTime);
        if (_activeBytes < 0)
        {
            var info = new FileInfo(LogPath);
            _activeBytes = info.Exists ? info.Length : 0;
            _activeDay = info.Exists ? DateOnly.FromDateTime(info.LastWriteTime) : today;
        }

        string? plainArchive = null;
        if (_activeDay != today || _activeBytes >= MaxLogBytes)
        {
            plainArchive = Roll(today);
        }

        SweepIfNeeded(today);
        return plainArchive;
    }

    /// <summary>锁内仅做同目录原子重命名；实际 GZip 压缩在释放 Gate 后由串行后台任务完成。</summary>
    private static string? Roll(DateOnly today)
    {
        // 先把状态推到“新的一天 / 0 字节”再动手：下面 catch 里的 Warn 会再进一次 WriteCore，
        // 若状态还没更新，它会立刻再滚一次 —— 递归。
        _activeBytes = 0;
        _activeDay = today;
        try
        {
            return LogRotation.RenameActiveForRoll(AppPaths.LogsDir, today);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[Log] WARN 日志滚动失败（继续写同一个文件）：{exception.Message}");
            return null;
        }
    }

    internal static void EnqueueCompression(string plainPath)
    {
        if (string.IsNullOrWhiteSpace(plainPath))
        {
            return;
        }

        lock (CompressionGate)
        {
            PendingCompression.Enqueue(plainPath);
            if (_compressionWorker is null || _compressionWorker.IsCompleted)
            {
                _compressionWorker = Task.Run(DrainCompressionLoop);
            }
        }
    }

    private static void DrainCompressionLoop()
    {
        while (true)
        {
            string next;
            lock (CompressionGate)
            {
                if (PendingCompression.Count == 0)
                {
                    return;
                }

                next = PendingCompression.Dequeue();
            }

            try
            {
                LogRotation.CompressPlainArchive(next, System.IO.Compression.CompressionLevel.Fastest);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[Log] WARN 异步压缩归档失败：{exception.Message}");
            }
        }
    }

    /// <summary>停机收尾：等待在途后台压缩任务排空，并扫尾压缩日志目录遗留的未压明文归档。</summary>
    public static async Task FlushAsync(CancellationToken ct = default)
    {
        Task? worker;
        lock (CompressionGate)
        {
            worker = _compressionWorker;
        }

        if (worker is not null)
        {
            try
            {
                await worker.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // 后台压缩失败不影响停机收口
            }
        }

        if (ct.IsCancellationRequested || !WriteToFile)
        {
            return;
        }

        try
        {
            await Task.Run(() => LogRotation.CompressPendingPlainArchives(AppPaths.LogsDir), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[Log] WARN 停机压缩遗留归档失败：{exception.Message}");
        }
    }

    /// <summary>清掉超过保留期的归档。一天只扫一次目录（写日志在热路径上，别每条都枚举）。</summary>
    private static void SweepIfNeeded(DateOnly today)
    {
        if (_sweptDay == today)
        {
            return;
        }

        _sweptDay = today;
        try
        {
            LogRotation.Sweep(AppPaths.LogsDir, Clock.Now, RetentionDays);
        }
        catch (Exception exception)
        {
            // 清理失败不影响写日志；下一天会再试。这里不能走 Warn —— 会再进 WriteCore。
            Console.Error.WriteLine($"[Log] WARN 清理过期日志失败：{exception.Message}");
        }
    }

    /// <summary>安全查看器快照：仅本进程完整写入的行可分类，磁盘回填只给隐藏占位。</summary>
    public static IReadOnlyList<(long Time, string Text, bool CanClassify)> RecentRuntimeLines(int limit)
    {
        lock (Gate) return Recent.TakeLast(Math.Clamp(limit, 1, RecentCapacity)).ToArray();
    }

    /// <summary>Safe rows and cursor are captured atomically with the append sequence under Gate.</summary>
    public static BotAgent.Panel.ZbaLogFeedPage ReadRuntimeFeed(BotAgent.Panel.ZbaLogFeedCursor? cursor)
    {
        lock (Gate) return RuntimeFeed.Read(cursor);
    }

    private static void TrimLocked()
    {
        while (Recent.Count > RecentCapacity)
        {
            Recent.Dequeue();
        }
    }
}
