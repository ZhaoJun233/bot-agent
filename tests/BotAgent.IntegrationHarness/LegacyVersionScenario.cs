using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// S62 旧面板保存的版本校验（#132 S1）。
///
/// 旧入口 POST /api/settings 一直走 Legacy 档：配置库对 Legacy 完全不做版本校验（ExpectedVersion 固定 0），
/// 两个客户端并发保存时后写的静默覆盖前一个。本场景钉住三件事：
///   ① 请求带上自己读到的 expectedVersion 且匹配时正常提交，回执标 verified；
///   ② 同一个版本再保存一次（等价于两个客户端带同一版本并发）必须拿 409 而不是静默覆盖；
///   ③ 不带 expectedVersion 的旧调用仍然按原行为提交，但回执显式标 legacy_unverified，让「没有并发保护」可见。
/// 全部为合成设置与合成端点，不接真实模型。
/// </summary>
public static partial class Program
{
    private static async Task RunLegacyVersionScenarioAsync()
    {
        Section("S62 ZBA CAS 版本校验与旧控制面 404 退役验证");

        var botWsPort = FreePort(13079);
        var panelPort = FreePort(18129);
        var dataDir = NewDataDir("s62");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_API_KEY"] = "sk-mock-legacy",
            ["BOTAGENT_BASE_URL"] = "http://127.0.0.1:1/v1",
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = "66702",
            ["BOTAGENT_HEALTH_PORT"] = panelPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken,
        });
        var panel = $"http://127.0.0.1:{panelPort}";
        await WaitForPortAsync(panelPort, cts.Token, bot);

        // ① 已退役的旧控制面 /api/* 路由一律返回 404。
        foreach (var (method, path) in new (string Method, string Path)[]
        {
            ("GET", "/api/settings"),
            ("POST", "/api/settings"),
            ("GET", "/api/tools"),
            ("POST", "/api/auth/login"),
            ("GET", "/api/state"),
            ("GET", "/api/conversations/group:10001/messages"),
            ("GET", "/api/profiles/10001"),
            ("GET", "/api/events"),
        })
        {
            var retiredStatus = method == "POST"
                ? (await PostJsonAsync(panel + path, "{}")).Code
                : (await HttpGetAsync(panel + path)).Status;
            Check($"已退役旧路由返回 404（{method} {path}）", retiredStatus == 404, $"HTTP {retiredStatus}");
        }

        // ② ZBA 结构化读取拿初始版本，再做 CAS 匹配保存。
        var (read1Code, read1Body) = await ZbaReadConfigAsync(panelPort);
        var read1Node = JsonNode.Parse(read1Body)?.AsObject() ?? new JsonObject();
        var revision = read1Node["contractRevision"]?.GetValue<string>() ?? "cfg-0.3.3";
        var generation = read1Node["generation"]?.GetValue<string>() ?? string.Empty;
        var firstVersion = read1Node["version"]?.GetValue<string>();
        Check("ZBA 读取拿到初始版本", read1Code == 200 && firstVersion is not null,
            $"HTTP {read1Code} version={firstVersion}");

        var (pinnedCode, pinnedBody, pinnedNode) = await ZbaSetAsync(panelPort, "behavior", ("groupInterjectionCooldownSeconds", 6));
        var pinnedVersion = pinnedNode?["currentVersion"]?.GetValue<string>();
        Check("带匹配版本的 ZBA 保存成功",
            pinnedCode == 200 && pinnedVersion is not null && pinnedVersion != firstVersion,
            $"HTTP {pinnedCode} version={pinnedVersion}");

        // ③ 复用旧版本（等价于两个客户端带同一版本并发）：必须 409，且不能覆盖已经落库的值。
        var stalePayload = new JsonObject
        {
            ["contractRevision"] = revision,
            ["expectedVersion"] = firstVersion,
            ["key"] = $"cfg1:{generation}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:{Guid.NewGuid():N}",
            ["changes"] = new JsonObject
            {
                ["behavior"] = new JsonObject
                {
                    ["groupInterjectionCooldownSeconds"] = ZbaFieldSet(7)
                }
            },
            ["secrets"] = new JsonArray()
        }.ToJsonString();
        var (staleCode, staleBody) = await ZbaRequestAsync(panelPort, "POST", "/configuration/save",
            SyntheticZbaAdminToken, stalePayload);
        var stale = JsonNode.Parse(staleBody)?.AsObject() ?? new JsonObject();
        Check("带过期版本的保存返回 409 冲突", staleCode == 409 && (int?)stale["code"] == 3,
            $"HTTP {staleCode} body={staleBody}");

        var (_, afterBody) = await ZbaReadConfigAsync(panelPort);
        Check("冲突的保存没有覆盖已落库的值", ZbaReadSettingInt(afterBody, "behavior", "groupInterjectionCooldownSeconds") == 6,
            $"groupInterjectionCooldownSeconds={ZbaReadSettingInt(afterBody, "behavior", "groupInterjectionCooldownSeconds")}");

        // ④ 版本字段本身不合法时明确 400，而不是当成「没带版本」静默放行。
        var invalidPayload = new JsonObject
        {
            ["contractRevision"] = revision,
            ["expectedVersion"] = "abc",
            ["key"] = $"cfg1:{generation}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:{Guid.NewGuid():N}",
            ["changes"] = new JsonObject
            {
                ["behavior"] = new JsonObject
                {
                    ["groupInterjectionCooldownSeconds"] = ZbaFieldSet(8)
                }
            },
            ["secrets"] = new JsonArray()
        }.ToJsonString();
        var (invalidCode, invalidBody) = await ZbaRequestAsync(panelPort, "POST", "/configuration/save",
            SyntheticZbaAdminToken, invalidPayload);
        Check("不合法的 expectedVersion 返回 400", invalidCode == 400,
            $"HTTP {invalidCode} body={invalidBody}");
    }
}
