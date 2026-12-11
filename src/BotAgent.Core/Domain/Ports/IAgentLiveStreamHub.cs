using BotAgent.Domain.Agent;

namespace BotAgent.Domain.Ports;

/// <summary>Live execution stream subscription pairing atomic ring replay with incremental frames.</summary>
public interface IAgentLiveStreamSubscription : IDisposable
{
    IReadOnlyList<AgentStreamFrame> ReplayFrames { get; }
    string StreamEpoch => string.Empty;
    long LatestSeq => 0;
    long? OldestBufferedSeq => null;
    bool ReplayGap => false;
    bool SeqReset => false;
    string? ActiveRunId => null;
    IAsyncEnumerable<AgentStreamFrame> ReadLiveAsync(CancellationToken ct = default);
}

/// <summary>Per-session live execution stream hub with bounded in-memory ring replay.</summary>
public interface IAgentLiveStreamHub
{
    AgentStreamFrame Publish(AgentStreamFrame frame);
    IAgentLiveStreamSubscription Subscribe(string sessionId, long afterSeq = 0);
    IAgentLiveStreamSubscription Subscribe(string sessionId, long afterSeq, string? expectedEpoch)
        => Subscribe(sessionId, afterSeq);
    IReadOnlyList<AgentStreamFrame> GetReplayFrames(string sessionId, long afterSeq = 0);
}
