using System.Runtime.CompilerServices;
using BotAgent.Domain.Plugins;
using BotAgent.Services.Reply;

[assembly: TypeForwardedTo(typeof(TurnContextFragment))]
[assembly: TypeForwardedTo(typeof(ITurnContextContributor))]
[assembly: TypeForwardedTo(typeof(ITurnDeliveryContributor))]

namespace BotAgent.Services.Reply;

/// <summary>
/// Generation-bound conversation turn budgeting, generic contributor aggregation, and session-deletion fan-out
/// owned by <c>system.conversation</c>. Zero references to concrete preset plugin types.
/// </summary>
public interface IConversationContribution : IPluginContribution
{
    int ComputeContextWindow(int configuredMaxMessages, bool energySaving);

    TurnContextFragment[] CollectContextFragments(
        string sourceKey,
        IEnumerable<ITurnContextContributor> contributors,
        DateTimeOffset now);

    void NotifySessionDeleted(string sourceKey, IEnumerable<Action<string>> cleanupCallbacks);
}
