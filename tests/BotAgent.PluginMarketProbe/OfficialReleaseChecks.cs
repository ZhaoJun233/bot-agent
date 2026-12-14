using BotAgent.Adapters.Plugins;

internal static class OfficialReleaseChecks
{
    internal static async Task RunAsync(string root, string directory)
    {
        const string version = "0.1.0";
        var ids = OfficialMarketplaceTestHelper.FeatureFolders.Keys.ToHashSet(StringComparer.Ordinal);
        if (ids.Count != 13 || !ids.SetEquals(new DirectoryInfo(directory).EnumerateFileSystemInfos().Select(entry => entry.Name)))
            throw new InvalidDataException("Incomplete official fixture set.");
        var archives = ids.Select(id =>
        {
            var folder = Path.Combine(directory, id);
            var manifest = PluginPackageValidation.ParseManifest(File.ReadAllText(Path.Combine(folder, "manifest.json")));
            if (manifest.Id != id || manifest.Version != version || manifest.MinimumHostVersion != version ||
                manifest.DownloadUrl != OfficialMarketplaceTestHelper.ExpectedDownloadUrl(id, version))
                throw new InvalidDataException("Unexpected official release identity.");
            return (Manifest: manifest, Bytes: File.ReadAllBytes(Path.Combine(folder, $"{id}-{version}.zip")));
        }).ToArray();
        var http = OfficialMarketplaceTestHelper.CreateStubHttp(archives);
        var service = new PluginPackageService(Path.Combine(root, "official"), http);
        foreach (var (manifest, _) in archives)
        {
            var result = await service.StageInstallAsync(manifest);
            if (result.Pending?.Sha256 != manifest.Sha256 || result.Active is not null)
                throw new InvalidDataException("Official archive was not staged.");
        }
        if (http.Calls != ids.Count || (await service.GetInstalledAsync()).Count != ids.Count)
            throw new InvalidDataException("Incomplete archive validation.");
        Console.WriteLine($"Verified and staged {ids.Count} official {version} archives.");
    }
}
