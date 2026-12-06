using System.Diagnostics;
using System.Text.Json;
using BotAgent.Domain.Agent;
using BotAgent.ExecutionNode.Protocol;

namespace BotAgent.ExecutionNode;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var asm = typeof(Program).Assembly.GetName();
        var version = asm.Version?.ToString(3) ?? "0.0.0";

        if (args.Contains("--version", StringComparer.Ordinal))
        {
            Console.WriteLine($"{asm.Name} {version}");
            return 0;
        }

        if (args.Contains("--self-check", StringComparer.Ordinal))
        {
            return RunSelfCheck(asm.Name ?? "BotAgent.ExecutionNode", version);
        }

        var url = GetArg(args, "--url") ?? Environment.GetEnvironmentVariable("BOTAGENT_NODE_HUB_URL");
        var nodeId = GetArg(args, "--node-id") ?? Environment.GetEnvironmentVariable("BOTAGENT_NODE_ID");
        var pairingToken = GetArg(args, "--pairing-token") ?? Environment.GetEnvironmentVariable("BOTAGENT_NODE_PAIRING_TOKEN");
        var serverPin = GetArg(args, "--server-pin") ?? Environment.GetEnvironmentVariable("BOTAGENT_NODE_SERVER_PIN");
        var workRoot = GetArg(args, "--work-root") ?? Environment.GetEnvironmentVariable("BOTAGENT_NODE_WORK_ROOT") ?? Directory.GetCurrentDirectory();

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(nodeId)
            || string.IsNullOrWhiteSpace(pairingToken) || string.IsNullOrWhiteSpace(serverPin))
        {
            Console.Error.WriteLine("Usage: BotAgent.ExecutionNode --url <ws-url> --node-id <id> --pairing-token <token> --server-pin <sha256> [--work-root <dir>]");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await using var worker = new ExecutionNodeWorker(nodeId.Trim(), workRoot.Trim(), serverPin.Trim(), version);
        await worker.ConnectAndRunAsync(new Uri(url.Trim()), pairingToken.Trim(), cts.Token).ConfigureAwait(false);
        return 0;
    }

    private static int RunSelfCheck(string name, string version)
    {
        var sample = new NodeAuthAck(true, null, "node:self", 1, new string('0', 64), true);
        var json = JsonSerializer.Serialize(sample, NodeJsonContext.Default.NodeAuthAck);
        var roundtrip = JsonSerializer.Deserialize(json, NodeJsonContext.Default.NodeAuthAck);
        var binding = new ExecutionBinding("node:self", "/tmp", "sh", 1, "/tmp");
        var bJson = JsonSerializer.Serialize(binding, NodeJsonContext.Default.ExecutionBinding);
        var bRoundtrip = JsonSerializer.Deserialize(bJson, NodeJsonContext.Default.ExecutionBinding);

        var ok = roundtrip is not null && roundtrip.TargetEpoch == 1 && bRoundtrip is not null;
        var rssBytes = Process.GetCurrentProcess().WorkingSet64;
        var rssMib = rssBytes / (1024.0 * 1024.0);
        Console.WriteLine($"self_check ok={ok} name={name} version={version} rss_mib={rssMib:F2}");
        return ok ? 0 : 1;
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
                return args[i + 1];
        }
        return null;
    }
}
