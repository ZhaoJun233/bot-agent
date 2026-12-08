using System.Text;
using System.Threading.Channels;
using BotAgent.Domain.Ports;

namespace BotAgent.Adapters.Panel;

public sealed partial class WebUiServer
{
    internal const int MaxSseClients = 32;
    internal const int SseClientQueueCapacity = 64;
    internal static readonly TimeSpan SseWriteTimeout = TimeSpan.FromSeconds(5);

#pragma warning disable CS0649
    private long _sseClientsEvicted;
#pragma warning restore CS0649

    private void DisconnectSseClients()
    {
        List<SseClient> clients;
        lock (_clientsGate) { clients = _clients.ToList(); _clients.Clear(); }
        foreach (var client in clients) client.Dispose();
    }

    /// <summary>Every queued frame rechecks its originating authorization, not the newest login.</summary>
    internal sealed class SseClient : IDisposable
    {
        private readonly Stream _stream;
        private readonly Func<bool> _authorized;
        private readonly object _authorizationGate;
        private readonly TimeSpan _writeTimeout;
        private readonly bool _disposeStream;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly CancellationTokenSource _closed = new();
        private readonly Channel<string> _queue;
        private int _overflowed;
        private int _disposed;

        public SseClient(Stream stream, Func<bool> authorized) : this(stream, authorized, new object(), SseWriteTimeout) { }
        public SseClient(Stream stream, Func<bool> authorized, object authorizationGate) : this(stream, authorized, authorizationGate, SseWriteTimeout) { }
        internal SseClient(Stream stream, Func<bool> authorized, object authorizationGate, TimeSpan writeTimeout)
            : this(stream, authorized, authorizationGate, writeTimeout, disposeStream: true) { }
        internal SseClient(Stream stream, Func<bool> authorized, object authorizationGate, TimeSpan writeTimeout, bool disposeStream)
            : this(stream, authorized, authorizationGate, writeTimeout, disposeStream, SseClientQueueCapacity) { }
        internal SseClient(Stream stream, Func<bool> authorized, object authorizationGate, TimeSpan writeTimeout, bool disposeStream, int queueCapacity)
        {
            _stream = stream;
            _authorized = authorized;
            _authorizationGate = authorizationGate;
            _writeTimeout = writeTimeout > TimeSpan.Zero ? writeTimeout : SseWriteTimeout;
            _disposeStream = disposeStream;
            _queue = Channel.CreateBounded<string>(
                new BoundedChannelOptions(Math.Max(1, queueCapacity))
                {
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = true,
                    SingleWriter = false,
                    AllowSynchronousContinuations = false
                },
                itemDropped: _ => Interlocked.Exchange(ref _overflowed, 1));
        }

        public CancellationToken ClosedToken => _closed.Token;
        public bool IsAuthorized => Volatile.Read(ref _disposed) == 0 && _authorized();
        public bool IsEvicted => Volatile.Read(ref _overflowed) != 0;

        public Task SendAsync(string @event, string data)
            => WriteRawAsync($"event: {@event}\ndata: {data}\n\n", CancellationToken.None);
        internal Task SendEventAsync(string @event, string data, CancellationToken ct = default)
            => WriteRawAsync($"event: {@event}\ndata: {data}\n\n", ct);
        internal Task SendEventWithIdAsync(long id, string @event, string data, CancellationToken ct = default)
            => WriteRawAsync($"id: {id}\nevent: {@event}\ndata: {data}\n\n", ct);
        public Task SendCommentAsync(string comment) => WriteRawAsync($": {comment}\n\n", CancellationToken.None);

        public bool TryEnqueueEvent(string @event, string data) => TryEnqueueRaw($"event: {@event}\ndata: {data}\n\n");
        public bool TryEnqueueEventWithId(long id, string @event, string data) => TryEnqueueRaw($"id: {id}\nevent: {@event}\ndata: {data}\n\n");
        public bool TryEnqueueComment(string comment) => TryEnqueueRaw($": {comment}\n\n");

        private bool TryEnqueueRaw(string payload)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _overflowed) != 0) return false;
            var accepted = _queue.Writer.TryWrite(payload);
            if (!accepted || Volatile.Read(ref _overflowed) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                // Overflow or concurrent close: evict slow client outside Channel's internal lock.
                Dispose();
                return false;
            }
            return true;
        }

        public async Task RunPumpAsync(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, ct);
            var reader = _queue.Reader;
            try
            {
                while (await reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var payload))
                    {
                        await WriteRawAsync(payload, linked.Token).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                Dispose();
            }
        }

        private async Task WriteRawAsync(string payload, CancellationToken ct)
        {
            using var gateCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, ct);
            await _writeGate.WaitAsync(gateCts.Token).ConfigureAwait(false);
            try
            {
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, ct);
                writeCts.CancelAfter(_writeTimeout);
                var token = writeCts.Token;
                ValueTask write;
                lock (_authorizationGate)
                {
                    if (!IsAuthorized) { Dispose(); throw new UnauthorizedAccessException("sse_session_revoked"); }
                    write = _stream.WriteAsync(Encoding.UTF8.GetBytes(payload), token);
                }
                await write;
                Task flush;
                lock (_authorizationGate)
                {
                    if (!IsAuthorized) { Dispose(); throw new UnauthorizedAccessException("sse_session_revoked"); }
                    flush = _stream.FlushAsync(token);
                }
                await flush;
            }
            catch (OperationCanceledException) when (!_closed.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                Dispose();
                throw new TimeoutException("sse_write_timeout");
            }
            finally { _writeGate.Release(); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _queue.Writer.TryComplete();
            _closed.Cancel();
            if (_disposeStream)
            {
                try { _stream.Dispose(); } catch { /* disconnected */ }
            }
            // Writers may still release the gate; disposing it here races in-flight frames.
        }
    }
}
