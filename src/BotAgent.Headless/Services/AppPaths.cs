using System.IO;

namespace BotAgent.Services;

/// <summary>
/// 应用路径中心（headless / 跨平台）。
/// 优先级：BOTAGENT_DATA_DIR 环境变量 → 工作区 ./runtime → /data（容器默认挂载点）→ 用户数据目录。
/// </summary>
public static class AppPaths
{
    /// <summary>运行时根：数据/日志统一放这里（容器内建议挂载为卷）。</summary>
    public static string RuntimeRoot => Initialized.Root;

    /// <summary>日志目录：{RuntimeRoot}/logs</summary>
    public static string LogsDir => Path.Combine(RuntimeRoot, "logs");

    /// <summary>数据目录（设置/会话/人物档案）：{RuntimeRoot}/data</summary>
    public static string DataDir => Path.Combine(RuntimeRoot, "data");

    /// <summary>设置文件：{DataDir}/settings.json</summary>
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    private static class Initialized
    {
        internal static readonly string Root = PeekRuntimeRoot();

        static Initialized()
        {
            Directory.CreateDirectory(Path.Combine(Root, "logs"));
            Directory.CreateDirectory(Path.Combine(Root, "data"));
        }
    }

    internal static string PeekRuntimeRoot()
    {
        var configured = Environment.GetEnvironmentVariable("BOTAGENT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured.Trim());
        }

        var workspace = FindWorkspaceRoot();
        if (workspace is not null)
        {
            return Path.Combine(workspace, "runtime");
        }

        if (Directory.Exists("/data"))
        {
            return "/data";
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "runtime");
    }

    /// <summary>从程序所在目录向上查找工作区根（含 .git）。</summary>
    private static string? FindWorkspaceRoot()
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
            // 忽略
        }

        return null;
    }
}
