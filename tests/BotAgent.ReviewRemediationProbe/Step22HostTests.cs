extern alias StorageModule;

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Ops;
using BotAgent.Services;
using BotAgent.Services.Agent;
using BotAgent.Services.Plugins;
using BotAgent.Services.Todo;
using StoragePackageStore = StorageModule::BotAgent.Adapters.Persistence.PackageDataStore;
using StorageTodoStore = StorageModule::BotAgent.Storage.PersonalTodoStore;

namespace BotAgent.ReviewRemediationProbe;

internal static class Step22HostTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        ServerAgentParseAndMcpArgsTests(check);
        PersonalTodoMaxPerOwnerTests(check);
        PluginLoaderPathContainmentTests(check);
        PackageDataReadUsageTests(check);
        await Task.CompletedTask;
    }

    private static void ServerAgentParseAndMcpArgsTests(Action<bool, string> check)
    {
        var parseStep = typeof(ServerAgentRunner).GetMethod("ParseStep", BindingFlags.Static | BindingFlags.NonPublic)!;

        var thinkFirst = """<think>let me inspect {"tool":"wrong"}</think>Here is my step: {"tool":"shell","command":"echo ok","reply":[1,2,3]} trailing {bad}""";
        var parsed = parseStep.Invoke(null, [thinkFirst]);
        check(parsed is not null, "ServerAgentRunner.ParseStep skips think blocks and extracts first balanced JSON");
        var toolProp = parsed!.GetType().GetProperty("Tool")!.GetValue(parsed) as string;
        var cmdProp = parsed.GetType().GetProperty("Command")!.GetValue(parsed) as string;
        check(toolProp == "shell" && cmdProp == "echo ok", "ServerAgentRunner.ParseStep preserves shell tool/command and ignores non-string reply");

        var unclosed = parseStep.Invoke(null, ["<think>unclosed {"]);
        check(unclosed is null, "ServerAgentRunner.ParseStep rejects unclosed think tags Fail-Closed");

        var buildMcp = typeof(ServerAgentRunner).GetMethod("BuildMcpArguments", BindingFlags.Static | BindingFlags.NonPublic)!;
        var raw = JsonNode.Parse("""{"tool":"mcp.demo.echo","thought":"hmm","name":"real-user","args":{"query":"bot","nested":true}}""")!.AsObject();
        var declared = new HashSet<string>(StringComparer.Ordinal) { "name", "query", "nested" };
        var args = (JsonObject)buildMcp.Invoke(null, [raw, declared])!;
        check(args["name"]?.GetValue<string>() == "real-user"
            && args["query"]?.GetValue<string>() == "bot"
            && args["thought"] is null
            && args["args"] is null,
            "ServerAgentRunner.BuildMcpArguments unwraps nested args, strips undeclared envelope keys, and keeps schema-declared 'name'");
    }

    private static void PersonalTodoMaxPerOwnerTests(Action<bool, string> check)
    {
        var store = new StorageTodoStore();
        var rootValues = new Dictionary<string, JsonElement>
        {
            ["maxTodosPerOwner"] = JsonDocument.Parse("5").RootElement.Clone(),
        };
        var ports = new PersonalTodoHostPortsAdapter(
            store,
            utcNow: () => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            readSettings: () => rootValues,
            saveItemWithLimit: (scope, item, max) => store.SaveItem(scope, item, max));

        var msg = new BotAgent.Services.OneBot.InboundChatMessage(1, false, 20001, 0, "群友A", "todo", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), true)
        {
            Envelope = new PlatformInboundEnvelope(
                new PlatformMessageOrigin(
                    new BotAgent.Domain.Configuration.DriverKey(BotAgent.Domain.Platforms.PlatformId.QqPrivate, BotAgent.Domain.Platforms.AccountScope.Legacy, string.Empty),
                    new MessageRef(new ConversationId(BotAgent.Domain.Platforms.PlatformId.QqPrivate, BotAgent.Domain.Platforms.AccountScope.Legacy, BotAgent.Domain.Conversation.ConversationKind.PrivateChat, "20001"), "m1")),
                new InboundMessage(
                    new MessageRef(new ConversationId(BotAgent.Domain.Platforms.PlatformId.QqPrivate, BotAgent.Domain.Platforms.AccountScope.Legacy, BotAgent.Domain.Conversation.ConversationKind.PrivateChat, "20001"), "m1"),
                    new ParticipantId(BotAgent.Domain.Platforms.PlatformId.QqPrivate, BotAgent.Domain.Platforms.AccountScope.Legacy, "20001"),
                    "群友A", "todo", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)),
                isReliableIdentity: true)
        };
        ports.ObserveSourceContext(msg, "private:20001");
        for (var i = 0; i < 16; i++)
        {
            var r = ports.Add("private:20001", "task-" + i, null, 2, null, null, null);
            if (!r.Ok) throw new InvalidOperationException($"Expected clamp min 16 to allow item {i}, got {r.ReasonCode}");
        }
        var over = ports.Add("private:20001", "task-over", null, 2, null, null, null);
        check(!over.Ok && over.ReasonCode == "todo_quota_exceeded",
            "PersonalTodo maxTodosPerOwner clamps below 16 to 16 and blocks 17th item");
    }

    private static void PluginLoaderPathContainmentTests(Action<bool, string> check)
    {
        var headlessAsm = typeof(ServerAgentRunner).Assembly;
        var loaderType = headlessAsm.GetType("BotAgent.Adapters.Plugins.PluginPackageLoader", throwOnError: true)!;
        var tempRoot = Path.Combine(Path.GetTempPath(), "loader-contain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var loader = Activator.CreateInstance(loaderType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: [tempRoot, new Dictionary<string, Assembly>(), true, Path.Combine(tempRoot, "..", "outside.dll")],
                culture: null)!;
            var containMethod = loaderType.GetMethod("ContainedExistingPath", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var escaped = containMethod.Invoke(loader, [Path.Combine(tempRoot, "..", "escape.dll")]);
            check(escaped is null, "PluginPackageLoader ContainedExistingPath rejects path traversal escaping plugin root");
            if (loader is System.Runtime.Loader.AssemblyLoadContext alc) alc.Unload();
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void PackageDataReadUsageTests(Action<bool, string> check)
    {
        var granted = new StoragePackageStore([], [], allowUsage: true, allowAudit: false);
        var tenant = "synthetic-step22-read";
        var snapMissing = granted.Read(session => session.ReadUsage(tenant));
        check(snapMissing.UsedTotalTokens == 0 && snapMissing.TenantId == tenant,
            "PackageDataStore.Read allows granted ReadUsage without opening a write transaction");

        var denied = new StoragePackageStore([], [], allowUsage: false, allowAudit: false);
        var threwDenied = false;
        try { _ = denied.Read(session => session.ReadUsage(tenant)); }
        catch (InvalidOperationException ex) when (ex.Message == "package_data_denied") { threwDenied = true; }
        check(threwDenied, "PackageDataStore.Read keeps ungranted ReadUsage Fail-Closed with package_data_denied");
    }
}
