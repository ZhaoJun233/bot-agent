using System.IO;
using BotAgent.Domain.Ports;

namespace BotAgent.Adapters.Persistence;

/// <summary>
/// 听过的歌的音频留档（默认**不留**，只有开了开关才写盘 —— 服务器上不攒版权内容）。
/// 落盘细节集中在这里：key 里带平台前缀（<c>163:12345</c>），文件名要把 ':' 这类字符换掉，
/// 否则 Windows 上直接写不出来。
/// </summary>
public class AudioCache : IAudioCache
{
    /// <summary>默认音频缓存目录配额（100 MiB）：按最后写入时间升序淘汰最旧文件。</summary>
    public const long DefaultQuotaBytes = 100L * 1024 * 1024;

    private readonly long _quotaBytes;

    public AudioCache() : this(DefaultQuotaBytes) { }

    public AudioCache(long quotaBytes)
    {
        _quotaBytes = quotaBytes > 0 ? quotaBytes : DefaultQuotaBytes;
    }

    /// <summary>把音频写进 <paramref name="dir" />，返回落盘路径并维持目录总配额。</summary>
    public string Save(string dir, string key, byte[] data)
    {
        Directory.CreateDirectory(dir);
        var safe = new string(key.Select(c => char.IsLetterOrDigit(c) || c is '-' or ':' or '_' ? c : '_').ToArray())
            .Replace(':', '_');
        var path = Path.Combine(dir, safe + ".mp3");
        File.WriteAllBytes(path, data);
        EnforceQuota(dir, path);
        return path;
    }

    private void EnforceQuota(string dir, string keepPath)
    {
        var directory = new DirectoryInfo(dir);
        if (!directory.Exists)
        {
            return;
        }

        var files = directory.GetFiles("*", SearchOption.TopDirectoryOnly);
        long total = 0;
        for (var i = 0; i < files.Length; i++)
        {
            total += files[i].Length;
        }

        if (total <= _quotaBytes)
        {
            return;
        }

        var keepFull = Path.GetFullPath(keepPath);
        Array.Sort(files, static (a, b) =>
        {
            var cmp = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        foreach (var file in files)
        {
            if (total <= _quotaBytes)
            {
                break;
            }

            if (string.Equals(file.FullName, keepFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var length = file.Length;
                file.Delete();
                total -= length;
            }
            catch
            {
                // 并发占用或已被删时跳过，继续淘汰下一个最旧文件。
            }
        }
    }
}
