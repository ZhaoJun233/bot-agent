using BotAgent.Services.Memory;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace BotAgent.Services.OneBot;

/// <summary>
/// HTTP 模式：动作走 POST {base}/{action}；
/// 事件通过 get_latest_events 轮询获取（NapCat / LLOneBot 等均支持该动作）。
/// </summary>
public sealed class HttpTransport : IOneBotTransport
{
    private readonly string _baseUrl;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private int _failCount;
    private int _stopRequested;
    private int _disposed;

    public event Action<string>? OnText;
    public event Action<bool>? OnStateChanged;

    public bool IsConnected { get; private set; }

    public HttpTransport(string address, string? token)
    {
        _baseUrl = address.TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        if (!string.IsNullOrWhiteSpace(token))
        {
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
    }

    public Task StartAsync()
    {
        if (Volatile.Read(ref _stopRequested) != 0) throw new InvalidOperationException("transport_stopped");
        if (_loopTask is null || _loopTask.IsCompleted)
        {
            _loopTask = Task.Run(PollLoopAsync);
        }

        return Task.CompletedTask;
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
        _cts.Cancel();
        SetConnected(false);
    }

    public void Dispose()
    {
        Stop();
        var loop = _loopTask;
        if (loop is null || loop.IsCompleted)
        {
            DisposeResources();
            return;
        }

        _ = loop.ContinueWith(
            static (_, state) => ((HttpTransport)state!).DisposeResources(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Stop();
        if (_loopTask is { } loop)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        DisposeResources();
    }

    private void DisposeResources()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Dispose();
        _http.Dispose();
    }

    public async Task SendActionAsync(string action, string paramsJson, string echo, CancellationToken ct = default)
    {
        if (paramsJson.Length == 0)
        {
            paramsJson = "{}";
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
        using var response = await PostAsync(action, paramsJson, linked.Token);
        var json = await response.Content.ReadAsStringAsync(linked.Token);
        using var result = JsonDocument.Parse(json);
        if (result.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("invalid_onebot_action_result");

        // HTTP endpoints do not have to return echo. Correlate with this request, never a peer-supplied echo.
        using var completed = new MemoryStream();
        using (var writer = new Utf8JsonWriter(completed))
        {
            writer.WriteStartObject();
            foreach (var property in result.RootElement.EnumerateObject())
            {
                if (!property.NameEquals("echo")) property.WriteTo(writer);
            }
            writer.WriteString("echo", echo);
            writer.WriteEndObject();
        }
        linked.Token.ThrowIfCancellationRequested();
        OnText?.Invoke(Encoding.UTF8.GetString(completed.ToArray()));
    }

    private async Task PollLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var response = await PostAsync("get_latest_events", "{}", _cts.Token);
                var json = await response.Content.ReadAsStringAsync(_cts.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    _failCount = 0;
                    SetConnected(true);
                    foreach (var item in data.EnumerateArray())
                    {
                        OnText?.Invoke(item.GetRawText());
                    }
                }
                else
                {
                    _failCount++;
                    SetConnected(_failCount < 3);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                _failCount++;
                SetConnected(_failCount < 3);
            }

            try
            {
                await Clock.Delay(1000, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<HttpResponseMessage> PostAsync(string action, string paramsJson, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/" + action)
        {
            Content = new StringContent(paramsJson, Encoding.UTF8, "application/json")
        };
        var response = await MemoryUseScope.UseForDelivery(() => _http.SendAsync(request, ct));
        response.EnsureSuccessStatusCode();
        return response;
    }

    private void SetConnected(bool connected)
    {
        if (IsConnected == connected)
        {
            return;
        }

        IsConnected = connected;
        OnStateChanged?.Invoke(connected);
    }
}
