namespace BotAgent.Domain.Plugins;

/// <summary>SPI 2.0 first-class contribution invoked when a conversation is deleted so plugins can purge scoped state.</summary>
public interface IConversationLifecycleContribution : IPluginContribution
{
    void OnConversationDeleted(string sourceKey);
}
