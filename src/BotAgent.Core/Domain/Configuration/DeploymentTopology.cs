using System.Text.RegularExpressions;

namespace BotAgent.Domain.Configuration;

public sealed record DeploymentTopology(string HostDir, string MountDir, string AppContainer,
    string NapcatContainer, string Project, string Service, string ImageRepository)
{
    public static DeploymentTopology Read(Func<string, string?> read)
    {
        string Get(string key, string fallback) => read("BOTAGENT_DEPLOY_" + key) ?? fallback;
        string Name(string key, string fallback, string pattern)
        {
            var value = Get(key, fallback);
            return Regex.IsMatch(value, "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant)
                ? value : throw new ArgumentException("invalid_deployment_" + key);
        }
        const string container = "[a-zA-Z0-9][a-zA-Z0-9_.-]*";
        var topology = new DeploymentTopology(Directory(Get("APP_DIR", "/opt/botagent")), MountedDirectory(read),
            Name("APP_CONTAINER", "botagent-bot", container), Name("NAPCAT_CONTAINER", "botagent-napcat", container),
            Name("COMPOSE_PROJECT", "botagent", "[a-z0-9][a-z0-9_-]*"), Name("COMPOSE_SERVICE", "botagent", container),
            Name("IMAGE_REPOSITORY", "botagent-agent", "(?:[a-z0-9][a-z0-9.-]*:[0-9]+/)?[a-z0-9]+(?:[._/-][a-z0-9]+)*"));
        if (topology.AppContainer == topology.NapcatContainer || topology.Service.Equals("napcat", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("protected_deployment_target");
        return topology;
    }

    public static string MountedDirectory(Func<string, string?> read) =>
        Directory(read("BOTAGENT_DEPLOY_MOUNT_DIR") ?? "/host/botagent");

    private static string Directory(string path) => path.StartsWith('/') && !path.Any(char.IsControl)
        && path.IndexOfAny([',', ':']) < 0 && path[1..].Split('/').All(p => p is not ("" or "." or ".."))
        ? path : throw new ArgumentException("invalid_deployment_directory");
}
