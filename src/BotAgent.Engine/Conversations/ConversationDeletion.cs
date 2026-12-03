using BotAgent.Domain.Plugins;
using BotAgent.Services.Digest;
using BotAgent.Services.Knowledge;
using BotAgent.Services.Music;
using BotAgent.Services.Plugins;
using BotAgent.Services.Poke;
using BotAgent.Services.Profiles;
using BotAgent.Services.Reply;
using BotAgent.Services.Stickers;
using BotAgent.Services.Voice;

namespace BotAgent.Services.Conversations;

/// <summary>会话删除时的清理监听器；单监听器失败必须被隔离，不得阻断其余清理。</summary>
public interface IConversationDeletionListener
{
    void OnConversationDeleted(string sourceKey);
}

/// <summary>委托式会话删除清理监听器（用于需绑定外部协调逻辑的场景，如定时任务停用+唤醒）。</summary>
public sealed class DelegateConversationDeletionListener(Action<string> onDeleted) : IConversationDeletionListener
{
    private readonly Action<string> _onDeleted = onDeleted ?? throw new ArgumentNullException(nameof(onDeleted));

    public void OnConversationDeleted(string sourceKey) => _onDeleted(sourceKey);
}

/// <summary>按实时插件注册表自动发现并清理支持会话回收的插件贡献（不缓存过期插件代际）。</summary>
public sealed class PluginConversationDeletionListener(PluginManager plugins) : IConversationDeletionListener
{
    private readonly PluginManager _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));

    public void OnConversationDeleted(string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return;
        var handledIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (pluginId, lifecycle) in _plugins.GetNamedContributions<IConversationLifecycleContribution>())
        {
            handledIds.Add(pluginId);
            try { lifecycle.OnConversationDeleted(sourceKey); }
            catch { /* Single plugin cleanup failure must not block remaining plugins. */ }
        }

        foreach (var info in _plugins.GetAll().OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            if (handledIds.Contains(info.Id)) continue;
            try
            {
                InvokePluginCleanup(info.Id, sourceKey);
            }
            catch
            {
                // Single plugin cleanup failure or concurrent unload must not block other plugins.
            }
        }
    }

    private void InvokePluginCleanup(string pluginId, string sourceKey)
    {
        switch (pluginId)
        {
            case "preset.feature.knowledge":
                if (_plugins.TryGetContribution<IKnowledgeContribution>(pluginId, out var kb)) kb?.ClearConversation(sourceKey);
                break;
            case "preset.feature.digest":
                if (_plugins.TryGetContribution<IDigestContribution>(pluginId, out var dg)) dg?.ClearConversation(sourceKey);
                break;
            case "preset.feature.profiles":
                if (_plugins.TryGetContribution<IProfilesPolicyContribution>(pluginId, out var pf)) pf?.NotifyConversationDeleted(sourceKey);
                break;
            case "preset.feature.stickers":
                if (_plugins.TryGetContribution<IStickerPolicyContribution>(pluginId, out var st)) st?.ClearConversation(sourceKey);
                break;
            case "preset.feature.music":
                if (_plugins.TryGetContribution<IMusicPolicyContribution>(pluginId, out var mu)) mu?.ClearConversation(sourceKey);
                break;
            case "preset.feature.voice":
                if (_plugins.TryGetContribution<IVoicePolicyContribution>(pluginId, out var vo)) vo?.ClearConversation(sourceKey);
                break;
            case "preset.feature.vibes":
                if (_plugins.TryGetContribution<IVibesContribution>(pluginId, out var vb)) vb?.ClearConversation(sourceKey);
                break;
            case "preset.feature.poke":
                if (_plugins.TryGetContribution<IPokePolicy>(pluginId, out var pk)) pk?.ClearConversation(sourceKey);
                break;
        }
    }
}

/// <summary>会话删除监听器统一派发器：保留 <c>system.conversation</c> 协作并隔离单监听器异常。</summary>
public sealed class ConversationDeletionDispatcher(
    IEnumerable<IConversationDeletionListener> listeners,
    PluginManager? plugins = null)
{
    private readonly IReadOnlyList<IConversationDeletionListener> _listeners =
        (listeners ?? throw new ArgumentNullException(nameof(listeners))).ToArray();

    public void Dispatch(string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return;
        var callbacks = _listeners.Select(listener => (Action<string>)(key =>
        {
            try { listener.OnConversationDeleted(key); }
            catch { /* Individual cleanup listener failure must not block remaining cleanup. */ }
        })).ToArray();

        if (plugins is not null
            && plugins.TryGetContribution<IConversationContribution>("system.conversation", out var convPlugin)
            && convPlugin is not null)
        {
            try
            {
                convPlugin.NotifySessionDeleted(sourceKey, callbacks);
                return;
            }
            catch
            {
                // Fall back to direct isolated dispatch if system.conversation unloads mid-delete.
            }
        }

        foreach (var callback in callbacks)
        {
            callback(sourceKey);
        }
    }
}
