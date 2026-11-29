using System.Net;
using System.Net.Http;
using System.Text;

namespace BotAgent.Model.Net;

/// <summary>
/// Bounded HTTP response readers to protect low-memory hosts against oversized upstream bodies.
/// </summary>
public static class HttpContentBounds
{
    public const int DefaultModelTextLimitBytes = 4 * 1024 * 1024;
    public const int DefaultMediaLimitBytes = 20 * 1024 * 1024;

    public static async Task<(bool Ok, byte[] Data, bool TooLarge)> TryReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            return (false, [], true);

        using var sink = new BoundedWriteStream(maxBytes, throwOnOverflow: true);
        try
        {
            await content.CopyToAsync(sink, context: null, ct).ConfigureAwait(false);
        }
        catch (BoundedOverflowException)
        {
            return (false, [], true);
        }

        return (true, sink.ToArray(), false);
    }

    public static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        var (ok, data, tooLarge) = await TryReadBoundedBytesAsync(content, maxBytes, ct).ConfigureAwait(false);
        if (!ok || tooLarge)
            throw new InvalidDataException($"http_body_too_large:{maxBytes}");
        return DecodeString(data, content.Headers.ContentType?.CharSet);
    }

    public static async Task<string> ReadBoundedPrefixStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

        using var sink = new BoundedWriteStream(maxBytes, throwOnOverflow: false);
        try
        {
            await content.CopyToAsync(sink, context: null, ct).ConfigureAwait(false);
        }
        catch (BoundedOverflowException)
        {
            // Prefix reader stops cleanly once maxBytes bytes have been buffered.
        }

        return DecodeString(sink.ToArray(), content.Headers.ContentType?.CharSet);
    }

    private static string DecodeString(byte[] data, string? charset)
    {
        if (data.Length == 0) return string.Empty;
        var encoding = ResolveEncoding(charset);
        using var ms = new MemoryStream(data, writable: false);
        using var reader = new StreamReader(ms, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(charset.Trim().Trim('"'));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    private sealed class BoundedOverflowException : Exception;

    private sealed class BoundedWriteStream(int maxBytes, bool throwOnOverflow) : Stream
    {
        private readonly MemoryStream _buffer = new(Math.Min(maxBytes, 8192));
        private int _total;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _total;
        public override long Position { get => _total; set => throw new NotSupportedException(); }

        public byte[] ToArray() => _buffer.ToArray();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            var remaining = maxBytes - _total;
            if (remaining <= 0)
                throw new BoundedOverflowException();
            if (count > remaining)
            {
                if (!throwOnOverflow)
                {
                    _buffer.Write(buffer, offset, remaining);
                    _total += remaining;
                }
                throw new BoundedOverflowException();
            }

            _buffer.Write(buffer, offset, count);
            _total += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 0) return;
            var remaining = maxBytes - _total;
            if (remaining <= 0)
                throw new BoundedOverflowException();
            if (buffer.Length > remaining)
            {
                if (!throwOnOverflow)
                {
                    _buffer.Write(buffer[..remaining]);
                    _total += remaining;
                }
                throw new BoundedOverflowException();
            }

            _buffer.Write(buffer);
            _total += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _buffer.Dispose();
            base.Dispose(disposing);
        }
    }
}
