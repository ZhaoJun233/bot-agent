using System.Text;
using System.Text.Json.Nodes;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// S41 面板**一键部署**的 API 面（管理员 2026-09-18：“面板有没有提供一键部署”）。
///
/// 这套东西真跑起来会替换容器（测试环境跑不了、也不该跑），所以这里只钉**门槛与校验**——
/// 恰恰是出错会伤到生产的那几处：
///   • 开关默认关：关着时上传/地址/回滚全都要 403（不会因为一个接口没加鉴权就能重装机器人）；
///   • 产物必须是 gzip（不是 gzip 就拒，别拿去 build）；
///   • 地址只收 http(s)（别让面板变成任意协议客户端）；
///   • 没有回滚点时明确拒绝，而不是默默做一件别的事；
///   • GET /api/deploy 能读出开关/当前产物/镜像信息（面板卡片靠它）。
/// </summary>
public static partial class Program
{
    private static async Task RunPanelDeployScenarioAsync()
    {
        Section("S41 面板一键部署（门槛 / 产物校验 / 地址校验 / 回滚点）");

        var openAiPort = FreePort(17881);
        var botWsPort = FreePort(13101);
        var healthPort = FreePort(18151);
        const long groupId = 66810;

        var dataDir = NewDataDir("s41");

        using var openAi = new MockOpenAi(openAiPort);
        openAi.Start();

        using var bot = StartBot(new Dictionary<string, string>
        {
            ["BOTAGENT_DATA_DIR"] = dataDir,
            ["BOTAGENT_DEPLOY_APP_CONTAINER"] = "fixture-panel-app",
            ["BOTAGENT_DEPLOY_NAPCAT_CONTAINER"] = "fixture-panel-protocol",
            ["BOTAGENT_DEPLOY_IMAGE_REPOSITORY"] = "fixture-panel-image",
            ["BOTAGENT_API_KEY"] = "sk-mock",
            ["BOTAGENT_BASE_URL"] = openAi.BaseUrl,
            ["BOTAGENT_MODEL"] = "mock-model",
            ["BOTAGENT_QQ_ONEBOT_PROTOCOL"] = "ReverseWebSocket",
            ["BOTAGENT_QQ_ONEBOT_URL"] = $"http://0.0.0.0:{botWsPort}",
            ["BOTAGENT_QQ_UIN"] = "10001",
            ["BOTAGENT_WHITELIST"] = groupId.ToString(),
            ["BOTAGENT_HEALTH_PORT"] = healthPort.ToString(),
            ["BOTAGENT_ZBA_TOKEN"] = SyntheticZbaAdminToken
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WaitForPortAsync(botWsPort, cts.Token, bot);
        await WaitForPortAsync(healthPort, cts.Token, bot);

        var panel = $"http://127.0.0.1:{healthPort}";

        Task<(int Code, string Body)> UploadArchiveAsync(byte[] bytes)
            => ZbaOpsPostAsync(healthPort, "/deploy/upload",
                new JsonObject { ["archiveBase64"] = Convert.ToBase64String(bytes) }.ToJsonString());

        // ── ① 默认关：三个动作全拒 ──
        var (getCode, getBody) = await ZbaOpsGetAsync(healthPort, "/deploy");
        Check("GET /zba/v1/ops/deploy 能读（面板卡片靠它；开关默认关）",
            getCode == 200 && getBody.Contains("\"enabled\":false"),
            $"HTTP {getCode} {getBody[..Math.Min(120, getBody.Length)]}");

        var (upCode, upBody) = await UploadArchiveAsync(Encoding.UTF8.GetBytes("not-a-tarball"));
        Check("★★ 关着时上传被拒（403，不落盘、不 build）",
            upCode == 403, $"HTTP {upCode} {upBody[..Math.Min(120, upBody.Length)]}");

        var (urlOffCode, urlOffBody) = await ZbaOpsPostAsync(healthPort, "/deploy/url", """{"url":"https://example.com/app.tar.gz"}""");
        Check("★★ 关着时“从地址部署”也被拒（403）",
            urlOffCode == 403, $"HTTP {urlOffCode} {urlOffBody[..Math.Min(120, urlOffBody.Length)]}");

        var (rbOffCode, rbOffBody) = await ZbaOpsPostAsync(healthPort, "/deploy/rollback");
        Check("★★ 关着时回滚也被拒（403）",
            rbOffCode == 403, $"HTTP {rbOffCode} {rbOffBody[..Math.Min(120, rbOffBody.Length)]}");

        // ── ② 打开开关 ──
        var (setCode, _, _) = await ZbaSetAsync(healthPort, "agent", ("panelDeployEnabled", true));
        Check("面板能打开「面板一键部署」开关", setCode == 200, $"HTTP {setCode}");
        var (_, afterBody) = await ZbaReadConfigAsync(healthPort);
        var deployEnabled = ZbaReadSettingBool(afterBody, "agent", "panelDeployEnabled");
        Check("★ 开关回读是开的（保存真生效）",
            deployEnabled == true,
            deployEnabled?.ToString() ?? "(没有这个字段)");

        // ── ③ 产物校验：不是 gzip 就拒（这条能救命：拿错文件去 build 会造出一个起不来的镜像）──
        var (badCode, badBody) = await UploadArchiveAsync(Encoding.UTF8.GetBytes("this is not a gzip file, just text"));
        Check("★★ 非 gzip 的产物被拒（不会拿去 build）",
            badCode == 400 && badBody.Contains("gzip"),
            $"HTTP {badCode} {badBody[..Math.Min(160, badBody.Length)]}");

        // ── ④ 地址校验：只收 http(s) ──
        var (ftpCode, ftpBody) = await ZbaOpsPostAsync(healthPort, "/deploy/url", """{"url":"ftp://example.com/app.tar.gz"}""");
        Check("★★ 非 http(s) 地址被拒（别让面板变成任意协议客户端）",
            ftpCode == 400 && ftpBody.Contains("http"),
            $"HTTP {ftpCode} {ftpBody[..Math.Min(160, ftpBody.Length)]}");

        // ── ⑤ 回滚点：测试环境没有 docker/prev，必须明确拒绝而不是瞎做 ──
        var (rbCode, rbBody) = await ZbaOpsPostAsync(healthPort, "/deploy/rollback");
        var rbNode = JsonNode.Parse(rbBody) as JsonObject;
        var rbMessage = rbNode?["error"]?["message"]?.GetValue<string>() ?? string.Empty;
        Check("★★ 没有回滚点（botagent-agent:prev）时明确拒绝",
            rbCode == 400
            && rbNode?["error"]?["code"]?.GetValue<string>() == "deploy_no_rollback"
            && rbMessage.Contains("回滚"),
            $"HTTP {rbCode} {rbBody[..Math.Min(200, rbBody.Length)]}");

        var (healthCode, _) = await HttpGetAsync($"{panel}/healthz");
        Check("★ 全程没有因为部署接口把机器人搞崩（还能正常应答）",
            healthCode == 200, $"healthz HTTP {healthCode}");
    }
}
