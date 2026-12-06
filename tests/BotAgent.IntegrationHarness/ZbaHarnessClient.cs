using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

public static partial class Program
{
    private const string SyntheticZbaAdminToken = "synthetic-integration-zba-admin-token";
    private const string SyntheticZbaReadToken = "synthetic-integration-zba-read-token";

    private static JsonObject ZbaFieldSet(JsonNode? value) => new()
    {
        ["kind"] = 1,
        ["value"] = value?.DeepClone()
    };

    private static JsonObject ZbaFieldClear() => new() { ["kind"] = 2 };

    private static JsonObject ZbaSecretReplace(int slot, string value) => new()
    {
        ["slot"] = slot,
        ["kind"] = 1,
        ["value"] = value
    };

    private static JsonObject ZbaSecretDelete(int slot) => new()
    {
        ["slot"] = slot,
        ["kind"] = 2
    };

    private static async Task<(int Status, string Body)> ZbaRequestAsync(
        int panelPort,
        string method,
        string relativePath,
        string? token = SyntheticZbaAdminToken,
        string? jsonBody = null,
        string? origin = null,
        int timeoutSeconds = 20)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        using var request = new HttpRequestMessage(new HttpMethod(method),
            $"http://127.0.0.1:{panelPort}/zba/v1{relativePath}");
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrEmpty(origin))
            request.Headers.Add("Origin", origin);
        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static Task<(int Status, string Body)> ZbaReadConfigAsync(
        int panelPort,
        string token = SyntheticZbaAdminToken,
        int kind = 1)
        => ZbaRequestAsync(panelPort, "POST", "/configuration/read", token, $"{{\"kind\":{kind}}}");

    private static async Task<(int Status, string Body, JsonObject? Node)> ZbaSaveConfigAsync(
        int panelPort,
        JsonObject changes,
        JsonArray? secrets = null,
        string token = SyntheticZbaAdminToken)
    {
        var (readStatus, readBody) = await ZbaReadConfigAsync(panelPort, token, kind: 1).ConfigureAwait(false);
        if (readStatus != 200)
            return (readStatus, readBody, JsonNode.Parse(readBody) as JsonObject);

        var current = JsonNode.Parse(readBody) as JsonObject
            ?? throw new InvalidOperationException("configuration read returned non-object");
        var revision = current["contractRevision"]?.GetValue<string>() ?? "cfg-0.3.3";
        var version = current["version"]?.GetValue<string>()
            ?? throw new InvalidOperationException("configuration version missing");
        var generation = current["generation"]?.GetValue<string>()
            ?? throw new InvalidOperationException("configuration generation missing");
        var key = $"cfg1:{generation}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:{Guid.NewGuid():N}";

        var payload = new JsonObject
        {
            ["contractRevision"] = revision,
            ["expectedVersion"] = version,
            ["key"] = key,
            ["changes"] = changes.DeepClone(),
            ["secrets"] = (secrets?.DeepClone() as JsonArray) ?? new JsonArray()
        };
        var (status, body) = await ZbaRequestAsync(panelPort, "POST", "/configuration/save", token, payload.ToJsonString())
            .ConfigureAwait(false);
        JsonObject? node = null;
        try { node = string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body) as JsonObject; }
        catch { /* leave null for negative tests */ }
        return (status, body, node);
    }

    private static Task<(int Status, string Body, JsonObject? Node)> ZbaSaveSectionAsync(
        int panelPort,
        string section,
        JsonObject fieldEdits,
        JsonArray? secrets = null,
        string token = SyntheticZbaAdminToken)
        => ZbaSaveConfigAsync(panelPort, new JsonObject { [section] = fieldEdits.DeepClone() }, secrets, token);

    private static Task<(int Status, string Body, JsonObject? Node)> ZbaSetAsync(
        int panelPort,
        string section,
        params (string Field, JsonNode? Value)[] entries)
    {
        var sectionObj = new JsonObject();
        foreach (var (field, value) in entries)
            sectionObj[field] = ZbaFieldSet(value);
        return ZbaSaveSectionAsync(panelPort, section, sectionObj);
    }

    private static JsonObject? ZbaReadField(string configReadBody, string section, string field)
        => (JsonNode.Parse(configReadBody) as JsonObject)?["view"]?[section]?[field] as JsonObject;

    private static string? ZbaReadSettingString(string configReadBody, string section, string field)
    {
        var node = ZbaReadField(configReadBody, section, field)?["value"];
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToString();
    }

    private static bool? ZbaReadSettingBool(string configReadBody, string section, string field)
        => ZbaReadField(configReadBody, section, field)?["value"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static int? ZbaReadSettingInt(string configReadBody, string section, string field)
        => ZbaReadField(configReadBody, section, field)?["value"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static int? ZbaReadSettingSource(string configReadBody, string section, string field)
        => ZbaReadField(configReadBody, section, field)?["effectiveSource"] is JsonValue v && v.TryGetValue<int>(out var s) ? s : null;

    private static JsonObject? ZbaReadSecretMetadata(string configReadBody, int slot)
        => ((JsonNode.Parse(configReadBody) as JsonObject)?["secrets"] as JsonArray)?
            .OfType<JsonObject>()
            .FirstOrDefault(s => s["slot"]?.GetValue<int>() == slot);

    private static bool? ZbaReadSecretConfigured(string configReadBody, int slot)
        => ZbaReadSecretMetadata(configReadBody, slot)?["configured"]?.GetValue<bool>();

    private static int? ZbaReadSecretSource(string configReadBody, int slot)
        => ZbaReadSecretMetadata(configReadBody, slot)?["source"]?.GetValue<int>();

    private static Task<(int Status, string Body)> ZbaListTracesAsync(
        int panelPort, int limit = 20, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", $"/traces?limit={limit}", token);

    private static Task<(int Status, string Body)> ZbaListApprovalsAsync(
        int panelPort, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", "/approvals", token);

    private static Task<(int Status, string Body)> ZbaDecideApprovalAsync(
        int panelPort, string requestId, bool approve, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "POST", $"/approvals/{Uri.EscapeDataString(requestId)}/decide",
            token, new JsonObject { ["approve"] = approve }.ToJsonString());

    private static Task<(int Status, string Body)> ZbaListSessionsAsync(
        int panelPort, string sourceKey, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", $"/sessions?sourceKey={Uri.EscapeDataString(sourceKey)}", token);

    private static Task<(int Status, string Body)> ZbaEnsureSessionAsync(
        int panelPort, string sourceKey, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "POST", "/sessions/ensure", token,
            new JsonObject { ["sourceKey"] = sourceKey }.ToJsonString());

    private static Task<(int Status, string Body)> ZbaListLogsAsync(
        int panelPort, int limit = 200, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", $"/logs?limit={limit}", token);

    private static Task<(int Status, string Body)> ZbaListCapabilitiesAsync(
        int panelPort, int? kind = null, string token = SyntheticZbaAdminToken)
    {
        var query = kind is int value ? $"?kind={value}&limit=100" : "?limit=100";
        return ZbaRequestAsync(panelPort, "GET", $"/capabilities{query}", token);
    }

    private static Task<(int Status, string Body)> ZbaGetStatusAsync(
        int panelPort, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", "/status", token);

    private static Task<(int Status, string Body)> ZbaOpsGetAsync(
        int panelPort, string opsSubPath, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", "/ops" + opsSubPath, token);

    private static Task<(int Status, string Body)> ZbaOpsPostAsync(
        int panelPort, string opsSubPath, string? jsonBody = null, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "POST", "/ops" + opsSubPath, token, jsonBody);

    private static Task<(int Status, string Body)> ZbaDiagGetAsync(
        int panelPort, string diagSubPath, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "GET", "/diagnostics" + diagSubPath, token);

    private static Task<(int Status, string Body)> ZbaDiagPostAsync(
        int panelPort, string diagSubPath, string? jsonBody = null, string token = SyntheticZbaAdminToken)
        => ZbaRequestAsync(panelPort, "POST", "/diagnostics" + diagSubPath, token, jsonBody);

    private static JsonArray ReadSyntheticAgentSessions(string dataDir, string sourceKey)
    {
        var dbPath = Path.Combine(dataDir, "data", "botagent.db");
        if (!File.Exists(dbPath))
        {
            var legacyDb = Path.Combine(dataDir, "data", "qqchat.db");
            if (File.Exists(legacyDb)) dbPath = legacyDb;
        }
        if (!File.Exists(dbPath)) return new JsonArray();
        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT session_id, title, auto_named
                  FROM agent_sessions
                 WHERE scope_kind = 'chat_agent' AND scope_key = $key AND status = 'active'
                 ORDER BY last_activity_unix DESC;
                """;
            cmd.Parameters.AddWithValue("$key", sourceKey);
            var arr = new JsonArray();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                arr.Add(new JsonObject
                {
                    ["id"] = reader.GetString(0),
                    ["name"] = reader.GetString(1),
                    ["autoNamed"] = reader.GetInt32(2) != 0,
                    ["backend"] = "server",
                });
            }
            return arr;
        }
        catch
        {
            return new JsonArray();
        }
    }
}
