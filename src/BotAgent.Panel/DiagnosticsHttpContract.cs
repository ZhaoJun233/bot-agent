using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BotAgent.Domain.Plugins;

namespace BotAgent.Panel;

public sealed record ZbaDiagnosticsVoiceTestRequest(
    [property: JsonRequired] string Text,
    string? Voice = null,
    int? Speed = null);

public sealed record ZbaDiagnosticsMusicQrCheckRequest([property: JsonRequired] string Key);

public sealed record ZbaDiagnosticsMusicTestRequest([property: JsonRequired] string Song);

/// <summary>Safe ZBA diagnostics contract (<c>owner = "system.diagnostics"</c>) for voice and music self-tests.</summary>
public static class DiagnosticsHttpContract
{
    public const string OwnerId = "system.diagnostics";

    public static PluginHttpDescription Describe() => new(OwnerId, Array.AsReadOnly(new PluginHttpRoute[]
    {
        new("GET", "/zba/v1/diagnostics/voice", false, "diagnostics.voice.health", "Read TTS service health and available voices", null, "ZbaDiagnosticsJsonPayload"),
        new("POST", "/zba/v1/diagnostics/voice/test", true, "diagnostics.voice.test", "Synthesize a test WAV audio clip without sending to chat", "ZbaDiagnosticsVoiceTestRequest", "ZbaDiagnosticsJsonPayload"),
        new("POST", "/zba/v1/diagnostics/music/qr", true, "diagnostics.music.qr", "Request a Netease login QR code key and URL", null, "ZbaDiagnosticsJsonPayload"),
        new("POST", "/zba/v1/diagnostics/music/qr/check", true, "diagnostics.music.qr_check", "Check Netease QR login state and persist secret cookie on success", "ZbaDiagnosticsMusicQrCheckRequest", "ZbaDiagnosticsJsonPayload"),
        new("POST", "/zba/v1/diagnostics/music/test", true, "diagnostics.music.test", "Run end-to-end music search, lyric, and audio diagnostics", "ZbaDiagnosticsMusicTestRequest", "ZbaDiagnosticsJsonPayload")
    }), Schemas().ToJsonString());

    public static PluginHttpBinding<TCaller> Bind<TCaller>(
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> readVoiceHealth,
        Func<TCaller, ZbaDiagnosticsVoiceTestRequest, CancellationToken, ValueTask<JsonObject>> testVoice,
        Func<TCaller, CancellationToken, ValueTask<JsonObject>> createMusicQr,
        Func<TCaller, ZbaDiagnosticsMusicQrCheckRequest, CancellationToken, ValueTask<JsonObject>> checkMusicQr,
        Func<TCaller, ZbaDiagnosticsMusicTestRequest, CancellationToken, ValueTask<JsonObject>> testMusic)
        => new(Describe(), async (operation, caller, body, ct) => operation switch
        {
            "diagnostics.voice.health" => await readVoiceHealth(caller, ct).ConfigureAwait(false),
            "diagnostics.voice.test" => await testVoice(caller, body.Read<ZbaDiagnosticsVoiceTestRequest>(), ct).ConfigureAwait(false),
            "diagnostics.music.qr" => await createMusicQr(caller, ct).ConfigureAwait(false),
            "diagnostics.music.qr_check" => await checkMusicQr(caller, body.Read<ZbaDiagnosticsMusicQrCheckRequest>(), ct).ConfigureAwait(false),
            "diagnostics.music.test" => await testMusic(caller, body.Read<ZbaDiagnosticsMusicTestRequest>(), ct).ConfigureAwait(false),
            _ => throw new PluginHttpException(404, "not_found")
        });

    private static JsonObject Schemas() => new()
    {
        ["ZbaDiagnosticsJsonPayload"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
        ["ZbaDiagnosticsVoiceTestRequest"] = RequiredObject(
            new[] { "text" },
            ("text", String()), ("voice", NullableString()), ("speed", NullableInteger())),
        ["ZbaDiagnosticsMusicQrCheckRequest"] = RequiredObject(new[] { "key" }, ("key", String())),
        ["ZbaDiagnosticsMusicTestRequest"] = RequiredObject(new[] { "song" }, ("song", String()))
    };

    private static JsonObject Object(params (string Name, JsonObject Schema)[] properties) => new() { ["type"] = "object", ["properties"] = Properties(properties) };
    private static JsonObject RequiredObject(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var schema = Object(properties);
        schema["required"] = new JsonArray(required.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        return schema;
    }
    private static JsonObject Properties(params (string Name, JsonObject Schema)[] properties)
    {
        var obj = new JsonObject();
        foreach (var (name, schema) in properties) obj[name] = schema;
        return obj;
    }
    private static JsonObject String() => new() { ["type"] = "string" };
    private static JsonObject NullableString() => new() { ["type"] = new JsonArray("string", "null") };
    private static JsonObject NullableInteger() => new() { ["type"] = new JsonArray("integer", "null") };
}
