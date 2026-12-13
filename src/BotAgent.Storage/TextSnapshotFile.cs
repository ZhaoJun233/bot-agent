using System.Text;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// UTF-8 state snapshots with BOM-compatible reads and same-directory atomic replacement.
/// Missing files return null; permission, format and size failures remain distinguishable.
/// The caller owns directory creation and schema validation. Cancellation is checked before publication.
/// </summary>
public static class TextSnapshotFile
{
    private const int BufferSize = 16384;
    private static readonly Encoding OutputEncoding = new UTF8Encoding(false);
    private static readonly object PublicationGate = new();

    /// <summary>Exclusive writer ownership for a snapshot; caller creates the parent directory.</summary>
    public static IDisposable AcquireExclusiveWriter(string path)
        => OpenFile(Path.GetFullPath(path) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Shared process ownership; excludes an offline writer until all holders exit.</summary>
    public static IDisposable AcquireSharedReader(string path)
        => OpenFile(Path.GetFullPath(path) + ".lock", FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read | FileShare.Delete);

    public static string? Read(string path, long maxBytes = long.MaxValue)
    {
        using var input = OpenSnapshot(path, maxBytes);
        if (input is null) return null;
        using var bytes = new MemoryStream();
        var buffer = new byte[BufferSize];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            AppendBounded(bytes, buffer, count, maxBytes);
        return Decode(bytes);
    }

    public static string ReadRequired(string path, long maxBytes = long.MaxValue)
        => Read(path, maxBytes) ?? throw new FileNotFoundException("snapshot_missing", path);

    public static async Task<string?> ReadAsync(string path, long maxBytes = long.MaxValue,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var input = OpenSnapshot(path, maxBytes);
        if (input is null) return null;
        using var bytes = new MemoryStream();
        var buffer = new byte[BufferSize];
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            AppendBounded(bytes, buffer, count, maxBytes);
        return Decode(bytes);
    }

    public static void Write(string path, string content) => Write(path, content, temporaryPath: null);

    /// <summary>Same-volume atomic rename of a legacy snapshot without removing source bytes.</summary>
    public static void Rename(string sourcePath, string destinationPath)
        => Publish(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath));

    /// <summary>
    /// 同目录原子写。<paramref name="temporaryPath" /> 只给**合成故障注入**用：确定性临时路径
    /// 才能让测试用“占住这个路径”的方式制造写失败（随机名会让注入失效）。
    /// 产品路径一律传 null，临时名随机生成，避免并发写互相覆盖。
    /// </summary>
    public static void Write(string path, string content, string? temporaryPath)
        => WriteCore(path, content, temporaryPath, exclusive: false);

    /// <summary>Caller holds an exclusive writer lease and does not require replacement under open readers.</summary>
    public static void WriteExclusive(string path, string content)
        => WriteCore(path, content, null, exclusive: true);

    private static void WriteCore(string path, string content, string? temporaryPath, bool exclusive)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = Path.GetFullPath(path);
        var temporary = temporaryPath is null
            ? target + "." + Guid.NewGuid().ToString("N") + ".tmp"
            : Path.GetFullPath(temporaryPath);
        try
        {
            using (var output = CreateSnapshot(temporary))
            {
                using var writer = new StreamWriter(output, OutputEncoding, BufferSize, leaveOpen: true);
                writer.Write(content);
                writer.Flush();
                output.Flush(flushToDisk: true);
            }
            Publish(temporary, target, exclusive);
        }
        finally { RemoveTemporary(temporary); }
    }

    public static async Task WriteAsync(string path, string content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();
        var target = Path.GetFullPath(path);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = CreateSnapshot(temporary))
            {
                await using var writer = new StreamWriter(output, OutputEncoding, BufferSize, leaveOpen: true);
                await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            Publish(temporary, target);
        }
        finally { RemoveTemporary(temporary); }
    }

    private static FileStream? OpenSnapshot(string path, long maxBytes)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        FileStream input;
        try
        {
            input = OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        try
        {
            if (input.Length > maxBytes) throw new InvalidDataException("snapshot_too_large");
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private static FileStream CreateSnapshot(string temporary)
        => OpenFile(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    private static FileStream OpenFile(string path, FileMode mode, FileAccess access, FileShare share)
        => new FileStream(path, mode, access, share, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static void AppendBounded(MemoryStream bytes, byte[] buffer, int count, long maxBytes)
    {
        if (count > maxBytes - bytes.Length) throw new InvalidDataException("snapshot_too_large");
        bytes.Write(buffer, 0, count);
    }

    private static string Decode(MemoryStream bytes)
    {
        bytes.Position = 0;
        using var reader = new StreamReader(bytes, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            BufferSize, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static void Publish(string temporary, string target, bool exclusive = false)
    {
        // Windows ReplaceFile can leave both names temporary on process death. Only
        // an exclusive writer can use an overwrite rename without disrupting shared readers.
        var overwrite = exclusive && OperatingSystem.IsWindows();
        lock (PublicationGate)
        {
            if (!overwrite)
            {
                try { File.Replace(temporary, target, destinationBackupFileName: null); return; }
                catch (FileNotFoundException) { /* First publication must not overwrite a racing creator. */ }
            }
            File.Move(temporary, target, overwrite);
        }
    }

    private static void RemoveTemporary(string temporary)
    {
        try { File.Delete(temporary); }
        catch (IOException) { /* A cleanup failure must not hide the publication outcome. */ }
        catch (UnauthorizedAccessException) { }
    }
}
