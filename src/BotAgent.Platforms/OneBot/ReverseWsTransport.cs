using BotAgent.Services.Memory;
using System.Collections.Concurrent;
using BotAgent.Domain.Reply;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BotAgent.Services.OneBot;

/// <summary>
/// 反向 WebSocket：本程序作服务端（TcpListener），等协议端（NapCat 等的「反向 WS」）主动连入。
/// 按 RFC6455 手写握手与帧收发，不依赖第三方包。
/// </summary>
public sealed class ReverseWsTransport : IOneBotTransport
{
    private readonly IPAddress _ip;
    private readonly int _port;
    private readonly string? _token;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _connectionLock = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private const int MaxPendingHandshakes = 16;
    private int _pendingHandshakes;
    private TcpListener? _listener;
    private volatile WsConnection? _connection;
    private Task? _loopTask;
    private readonly ConcurrentDictionary<long, Task> _handlers = new();
    private long _nextHandler;
    private int _stopRequested;
    private int _disposed;

    public event Action<string>? OnText;
    public event Action<bool>? OnStateChanged;

    public bool IsConnected => _connection?.IsOpen == true;

    public ReverseWsTransport(string address, string? token)
    {
        var uri = new Uri(address);
        _ip = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            ? IPAddress.Loopback
            : uri.Host is "0.0.0.0" or "*" ? IPAddress.Any : IPAddress.Parse(uri.Host.Trim('[', ']'));
        _port = uri.Port;
        _token = string.IsNullOrWhiteSpace(token) ? null : token;
    }

    public Task StartAsync()
    {
        if (Volatile.Read(ref _stopRequested) != 0) throw new InvalidOperationException("transport_stopped");
        if (_loopTask is { IsCompleted: false }) return Task.CompletedTask;
        _listener = new TcpListener(_ip, _port);
        _listener.Start();

        if (_loopTask is null || _loopTask.IsCompleted)
        {
            _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        return Task.CompletedTask;
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
        _cts.Cancel();
        WsConnection? previous;
        lock (_connectionLock)
        {
            previous = _connection;
            _connection = null;
        }
        previous?.Close();
        OnStateChanged?.Invoke(false);

        foreach (var client in _clients.Keys)
        {
            client.Dispose();
        }

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略
        }

    }

    public void Dispose() => Stop();

    public async Task StopAsync(CancellationToken ct = default)
    {
        Stop();
        if (_loopTask is { } loop)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        // The accept loop is now finished, so the handler set cannot grow again.
        await Task.WhenAll(_handlers.Values).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _cts.Dispose();
    }

    public Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct = default)
        => SendActionAsync(action, paramsJson, echo, ct, isChatCommit: false);

    public async Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct, bool isChatCommit)
    {
        var connection = _connection ?? throw new InvalidOperationException("协议端尚未连接");
        var json = "{\"action\":" + Json(action) + ",\"params\":" + (paramsJson.Length == 0 ? "{}" : paramsJson) +
                   ",\"echo\":" + Json(echo) + "}";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
        await connection.SendTextAsync(json, linked.Token, isChatCommit);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(ct);
                if (Interlocked.Increment(ref _pendingHandshakes) > MaxPendingHandshakes)
                {
                    Interlocked.Decrement(ref _pendingHandshakes);
                    client.Dispose();
                    continue;
                }

                _clients.TryAdd(client, 0);
                // Never let a silent/partial handshake hold the listener's accept loop.
                var id = Interlocked.Increment(ref _nextHandler);
                var handler = HandleClientAsync(client, ct);
                _handlers[id] = handler;
                _ = handler.ContinueWith(completed => { _handlers.TryRemove(id, out var ignored); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Listener stopped or accept failed: do not busy-loop during shutdown.
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        WsConnection? connection = null;
        bool pending = true;
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // ReadTimeout only bounds synchronous reads; this is an absolute async budget.
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                connection = await WsConnection.AcceptAsync(client, _token, handshake.Token);
            }

            Interlocked.Decrement(ref _pendingHandshakes);
            pending = false;
            WsConnection? previous;
            lock (_connectionLock)
            {
                ct.ThrowIfCancellationRequested();
                previous = _connection;
                connection.TextReceived += text =>
                {
                    if (ReferenceEquals(_connection, connection)) OnText?.Invoke(text);
                };
                _connection = connection;
            }
            previous?.Close();
            if (ReferenceEquals(_connection, connection)) OnStateChanged?.Invoke(true);

            await connection.RunAsync(ct);
        }
        catch
        {
            // Timeout, invalid authorization/headers, disconnect, or stop: close only this client.
        }
        finally
        {
            if (pending) Interlocked.Decrement(ref _pendingHandshakes);
            connection?.Close();
            client.Dispose();
            _clients.TryRemove(client, out _);
            var disconnected = false;
            lock (_connectionLock)
            {
                if (connection is not null && ReferenceEquals(_connection, connection))
                {
                    _connection = null;
                    disconnected = true;
                }
            }
            if (disconnected) OnStateChanged?.Invoke(false);
        }
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    /// <summary>最小 RFC6455 服务端连接：HTTP 升级握手 + 帧收发。</summary>
    private sealed class WsConnection
    {
        private const string Magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        /// <summary>收到的完整文本（由 AcceptLoop 桥接到外层事件）。</summary>
        public event Action<string>? TextReceived;

        public bool IsOpen { get; private set; } = true;

        private WsConnection(Stream stream) => _stream = stream;

        public static async Task<WsConnection> AcceptAsync(TcpClient client, string? token, CancellationToken ct)
        {
            var stream = client.GetStream();

            // 读取请求头直到空行
            var headerBytes = new List<byte>();
            var buffer = new byte[4096];
            while (true)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(0, 1), ct);
                if (n <= 0)
                {
                    throw new EndOfStreamException("客户端关闭连接");
                }

                headerBytes.Add(buffer[0]);
                if (headerBytes.Count >= 4 &&
                    headerBytes[^4] == '\r' && headerBytes[^3] == '\n' &&
                    headerBytes[^2] == '\r' && headerBytes[^1] == '\n')
                {
                    break;
                }

                if (headerBytes.Count > 16 * 1024)
                {
                    throw new InvalidOperationException("请求头过大");
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
            }

            if (!string.Equals(headers.GetValueOrDefault("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("非 WebSocket 升级请求");
            }

            if (token is not null &&
                !string.Equals((headers.GetValueOrDefault("Authorization") ?? string.Empty).Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase), token, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("AccessToken 校验失败");
            }

            var key = headers.GetValueOrDefault("Sec-WebSocket-Key") ?? string.Empty;
            var acceptKey = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + Magic)));

            var response = "HTTP/1.1 101 Switching Protocols\r\n" +
                           "Upgrade: websocket\r\n" +
                           "Connection: Upgrade\r\n" +
                           "Sec-WebSocket-Accept: " + acceptKey + "\r\n\r\n";
            var responseBytes = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(responseBytes, ct);
            await stream.FlushAsync(ct);

            return new WsConnection(stream);
        }

        public async Task RunAsync(CancellationToken ct)
        {
            using var frames = new ReverseWsFrameReader(_stream);
            try
            {
                while (IsOpen && !ct.IsCancellationRequested)
                {
                    var (opcode, payload, text) = await frames.ReadAsync(ct);
                    if (opcode == 8) break;
                    if (opcode == 9)
                        await SendRawAsync(new byte[] { 0x8A, (byte)payload.Length }, payload, ct);
                    if (text is not null) TextReceived?.Invoke(text);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常关闭
            }
            catch
            {
                // 连接异常断开
            }
            finally
            {
                IsOpen = false;
            }
        }

        public async Task SendTextAsync(string text, CancellationToken ct, bool isChatCommit = false)
        {
            var payload = Encoding.UTF8.GetBytes(text);
            var header = new byte[10];
            int offset = 0;
            header[offset++] = 0x81; // FIN + text

            if (payload.Length <= 125)
            {
                header[offset++] = (byte)payload.Length;
            }
            else if (payload.Length <= 0xFFFF)
            {
                header[offset++] = 126;
                header[offset++] = (byte)(payload.Length >> 8);
                header[offset++] = (byte)(payload.Length & 0xFF);
            }
            else
            {
                header[offset++] = 127;
                var len = (ulong)payload.Length;
                for (int i = 7; i >= 0; i--)
                {
                    header[offset++] = (byte)(len >> (i * 8));
                }
            }

            var frame = new byte[offset + payload.Length];
            header.AsSpan(0, offset).CopyTo(frame);
            payload.CopyTo(frame, offset);
            while (true)
            {
                // Do not hold the transport lock while pacing releases/reacquires the model scheduler.
                if (isChatCommit) await ReplyCommitBoundary.BeforePrepareAsync();
                await _writeLock.WaitAsync(ct);
                try
                {
                    if (isChatCommit && !ReplyCommitBoundary.TryBeforeSend()) continue;
                    // Validate after queueing; commit the whole frame, never just its header.
                    await MemoryUseScope.UseForDelivery(() => _stream.WriteAsync(frame.AsMemory(), ct));
                    await _stream.FlushAsync(ct);
                    return;
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }

        private async Task SendRawAsync(byte[] header, byte[] payload, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await _stream.WriteAsync(header, ct);
                await _stream.WriteAsync(payload, ct);
                await _stream.FlushAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Close()
        {
            IsOpen = false;
            try
            {
                _stream.Dispose();
            }
            catch
            {
                // 忽略
            }
        }
    }
}
