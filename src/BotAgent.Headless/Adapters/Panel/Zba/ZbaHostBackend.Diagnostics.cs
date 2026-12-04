using System.Text.Json.Nodes;
using BotAgent.Domain.Configuration;
using BotAgent.Domain.Plugins;
using BotAgent.Panel;
using BotAgent.Services;
using BotAgent.Services.Net;

namespace BotAgent.Adapters.Panel.Zba;

internal sealed partial class ZbaHostBackend
{
    public PluginHttpBinding<ConfigurationCaller> CreateDiagnosticsBinding() => DiagnosticsHttpContract.Bind<ConfigurationCaller>(
        (_, ct) => ReadVoiceHealthDiagAsync(ct),
        (_, req, ct) => TestVoiceDiagAsync(req, ct),
        (_, ct) => CreateMusicQrDiagAsync(ct),
        (_, req, ct) => CheckMusicQrDiagAsync(req, ct),
        (_, req, ct) => TestMusicDiagAsync(req, ct));

    private async ValueTask<JsonObject> ReadVoiceHealthDiagAsync(CancellationToken ct)
    {
        var voiceUseCase = _ops?.Voice
            ?? throw new ZbaBackendException(503, "voice_unavailable", "语音服务未初始化。");
        if (!voiceUseCase.IsPluginAvailable)
            throw new ZbaBackendException(503, "voice_plugin_unavailable", "语音插件未启用或不可用。");
        var client = voiceUseCase.Client
            ?? throw new ZbaBackendException(503, "voice_client_unavailable", "语音服务还没初始化。");

        var (ok, payload, error) = await client.HealthAsync(ct).ConfigureAwait(false);
        if (!ok)
            throw new ZbaBackendException(502, "voice_health_failed", error ?? "语音服务健康检查失败。");

        return new JsonObject
        {
            ["ok"] = true,
            ["url"] = client.BaseUrl,
            ["currentVoice"] = client.VoiceName,
            ["voices"] = payload?["voices"]?.DeepClone() ?? new JsonArray(),
            ["default"] = payload?["default"]?.ToString(),
            ["error"] = error,
        };
    }

    private async ValueTask<JsonObject> TestVoiceDiagAsync(ZbaDiagnosticsVoiceTestRequest req, CancellationToken ct)
    {
        var voiceUseCase = _ops?.Voice
            ?? throw new ZbaBackendException(503, "voice_unavailable", "语音服务未初始化。");
        var text = (req.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
            throw new ZbaBackendException(400, "voice_text_required", "请填 text（要说的一句话）。");
        if (text.Length > 300)
            throw new ZbaBackendException(400, "voice_text_too_long", $"文本太长（{text.Length} > 300），长文本请改用文字。");

        var (data, error) = await voiceUseCase.TestAsync(text, req.Voice?.Trim(), req.Speed, ct).ConfigureAwait(false);
        if (data is null)
            throw new ZbaBackendException(502, "voice_synthesis_failed", error ?? "合成失败。");

        return new JsonObject
        {
            ["ok"] = true,
            ["contentType"] = "audio/wav",
            ["byteLength"] = data.Length,
            ["audioBase64"] = Convert.ToBase64String(data),
        };
    }

    private async ValueTask<JsonObject> CreateMusicQrDiagAsync(CancellationToken ct)
    {
        var ops = RequireOps();
        var music = ops.Music ?? throw new ZbaBackendException(503, "music_unavailable", "音乐服务未初始化。");
        if (!music.IsPluginAvailable)
            throw new ZbaBackendException(503, "music_plugin_unavailable", "音乐插件未启用或不可用。");
        var http = ops.NeteaseHttp ?? throw new ZbaBackendException(503, "music_http_unavailable", "网易云登录通道未初始化。");

        var baseUrl = _box.Current.NeteaseBaseUrl.TrimEnd('/');
        var stamp = _now().ToUnixTimeMilliseconds();
        var keyJson = await FetchJsonAsync(http, $"{baseUrl}/login/qr/key?timestamp={stamp}", ct).ConfigureAwait(false);
        var unikey = keyJson?["data"]?["unikey"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(unikey))
            throw new ZbaBackendException(502, "music_qr_key_failed", "拿不到二维码 key（自建网易云接口不可用？）");

        var qrJson = await FetchJsonAsync(http,
            $"{baseUrl}/login/qr/create?key={Uri.EscapeDataString(unikey)}&qrimg=true&timestamp={stamp}", ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["key"] = unikey,
            ["qrimg"] = qrJson?["data"]?["qrimg"]?.GetValue<string>() ?? string.Empty,
            ["qrurl"] = qrJson?["data"]?["qrurl"]?.GetValue<string>() ?? string.Empty,
        };
    }

    private async ValueTask<JsonObject> CheckMusicQrDiagAsync(ZbaDiagnosticsMusicQrCheckRequest req, CancellationToken ct)
    {
        var ops = RequireOps();
        var music = ops.Music ?? throw new ZbaBackendException(503, "music_unavailable", "音乐服务未初始化。");
        if (!music.IsPluginAvailable)
            throw new ZbaBackendException(503, "music_plugin_unavailable", "音乐插件未启用或不可用。");
        var http = ops.NeteaseHttp ?? throw new ZbaBackendException(503, "music_http_unavailable", "网易云登录通道未初始化。");

        var key = (req.Key ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
            throw new ZbaBackendException(400, "music_qr_key_required", "缺少 key。");

        var baseUrl = _box.Current.NeteaseBaseUrl.TrimEnd('/');
        var stamp = _now().ToUnixTimeMilliseconds();
        var check = await FetchJsonAsync(http,
            $"{baseUrl}/login/qr/check?key={Uri.EscapeDataString(key)}&timestamp={stamp}", ct).ConfigureAwait(false);
        if (TryReadMusicInt(check?["code"]) == 803
            && check?["cookie"] is JsonValue cookieValue
            && cookieValue.TryGetValue<string>(out var freshCookie)
            && !string.IsNullOrWhiteSpace(freshCookie)
            && ops.Secrets is not null)
        {
            var saved = ops.Secrets.SaveNeteaseCookie(freshCookie);
            _hotReload.PatchSettings(s => s.NeteaseCookie = freshCookie);
            check["saved"] = saved;
            FileLog.Write("Music", saved
                ? $"网易云扫码登录成功，登录态已存进库里（{freshCookie.Length} 字）"
                : "网易云扫码登录成功，但登录态落盘失败");
        }

        return check?.AsObject() ?? new JsonObject { ["error"] = "上游无响应" };
    }

    private async ValueTask<JsonObject> TestMusicDiagAsync(ZbaDiagnosticsMusicTestRequest req, CancellationToken ct)
    {
        var music = _ops?.Music ?? throw new ZbaBackendException(503, "music_unavailable", "音乐服务未初始化。");
        if (!music.IsPluginAvailable)
            throw new ZbaBackendException(503, "music_plugin_unavailable", "音乐插件未启用或不可用。");

        var song = (req.Song ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(song) || song.Length > 60)
            throw new ZbaBackendException(400, "music_song_invalid", "请填 song（歌名，可带歌手，≤ 60 字）。");

        var note = await music.TestByNameAsync(song, ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = note is not null,
            ["song"] = music.LastTestHeader,
            ["note"] = note ?? "没搜到，或这首歌没拿到音源且没有歌词",
        };
    }

    private static async Task<JsonNode?> FetchJsonAsync(IHttpFetcher http, string url, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try { return JsonNode.Parse(text); }
        catch (Exception) { return new JsonObject { ["raw"] = text.Length > 300 ? text[..300] : text }; }
    }

    private static int? TryReadMusicInt(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        return value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed) ? parsed : null;
    }
}
