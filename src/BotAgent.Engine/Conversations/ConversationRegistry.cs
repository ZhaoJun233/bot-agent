using BotAgent.Engine.Runtime;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Messaging;
using BotAgent.Domain.Platforms;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Services.OneBot;
using BotAgent.Services.Qq;
using System.Globalization;

namespace BotAgent.Services.Conversations;

/// <summary>
/// 会话注册表（用例层）：内存里的会话列表 + 排列顺序 + 落库 / 恢复。
///
/// 三条不变量（重构时别弄丢，任何一条破了都会在线上看得见）：
///   ① 列表的读写一律在 <c>_gate</c> 里；删会话时先把名字取出来，再离开锁做收尾；
///   ② 写盘是后台合并循环（<c>_saveVersion</c> + <c>_savePending</c>）：**不在接收线程上做深拷贝** ——
///      以前这里在 WS 接收线程上同步 <c>ToRecord()</c>，消息一多就直接卡住收消息；
///   ③ 白名单只管“要不要回”，**不管“存不存”**（2026-09-21 的语义修正）：
///      恢复时按名单过滤，运行期绝不因为“不在白名单”就把会话从内存或库里删掉 —— 那会让面板里的会话凭空消失。
/// </summary>
public sealed class ConversationRegistry
{
    private readonly IConversationRepository _store;
    private readonly ISettingsBox _box;
    private readonly IChatChannelSource _source;
    private readonly Func<string, bool> _isWhitelistedKey;
    private readonly Action<string> _log;

    private readonly object _gate = new();
    private readonly List<BotConversation> _conversations = new();
    private readonly Dictionary<string, long> _clearedKeyVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _deletedKeyVersions = new(StringComparer.Ordinal);
    private long _keyMutationVersion;
    private int _savePending;
    private long _saveVersion;
    private readonly SemaphoreSlim _saveIoLock = new(1, 1);

    public ConversationRegistry(
        IConversationRepository store,
        ISettingsBox box,
        IChatChannelSource source,
        Func<string, bool> isWhitelistedKey,
        Action<string> log)
    {
        _store = store;
        _box = box;
        _source = source;
        _isWhitelistedKey = isWhitelistedKey;
        _log = log;
    }

    private AppSettings _settings => _box.Current;

    /// <summary>会话发生变更（新建/删除/未读/顺序）—— 面板据此刷新会话列表。</summary>
    public event Action? Changed;

    /// <summary>
    /// 会话**刚被删掉**（已摘出内存、库里那两行也删了）：宿主在这里清它在各台账里的痕迹
    /// （回复冷却 / 待回复队列 / 参与台账 / 审批台账）。
    /// 为什么挂在注册表上、而不是让每个调用方自己补一遍：删会话是"注册表 + 那几个台账"一起的事，
    /// 散到调用方就会漏 —— 面板删了会话、台账还留着，面板「参与状态」里就能看见幽灵会话。
    /// </summary>
    public event Action<BotConversation>? Deleted;

    /// <summary>已跟踪的会话快照（按最后活跃时间倒序）。</summary>
    public IReadOnlyList<BotConversation> Snapshot()
    {
        lock (_gate)
        {
            return _conversations.ToArray();
        }
    }

    /// <summary>按 sourceKey 查找会话。</summary>
    public BotConversation? Find(string sourceKey)
    {
        lock (_gate)
        {
            return _conversations.FirstOrDefault(c => c.SourceKey == sourceKey);
        }
    }

    /// <summary>
    /// 按入站消息取会话（没有就新建）。通道未注册或未知时返回 null 并记录告警。
    /// 通道前缀在 <see cref="Channels.Key" /> 里加（官方 = <c>official:group:123</c>；私域保持老格式
    /// <c>group:123</c>）—— 前缀就是隔离：官方那边的 openid 与私域的真实 QQ 号哪怕数字碰上，也是两个会话。
    /// </summary>
    public BotConversation? GetOrCreate(InboundChatMessage msg)
    {
        var channel = Channels.Declared(msg.Channel);
        if (string.IsNullOrEmpty(channel))
        {
            _log($"入站通道未知或未声明，拒绝创建会话（channel={msg.Channel ?? "<null>"}）");
            return null;
        }
        string? key;
        lock (_gate)
            key = _source is IPlatformSourceRouter router
                ? router.ConversationKey(msg, candidate => _conversations.Any(value => value.SourceKey == candidate))
                : Channels.Key(channel, msg.IsGroup, msg.IsGroup ? msg.GroupId : msg.UserId);
        if (key is null) { _log("conversation_origin_rejected"); return null; }
        _source.RegisterTarget(channel, msg.IsGroup, msg.IsGroup ? msg.GroupId : msg.UserId);

        BotConversation conversation;
        string createdName;
        lock (_gate)
        {
            var existing = _conversations.FirstOrDefault(c => c.SourceKey == key);
            if (existing is not null)
            {
                return existing;
            }

            createdName = msg.IsGroup
                ? $"{Channels.Tag(channel)}群聊 {msg.GroupId}"
                : (msg.SenderName ?? msg.UserId.ToString());
            conversation = new BotConversation
            {
                SourceKey = key,
                TargetResolver = _source is IPlatformSourceRouter targetRouter ? () => targetRouter.CompatibilityTarget(key) : null,
                Kind = msg.IsGroup ? ConversationKind.GroupChat : ConversationKind.PrivateChat,
                Name = createdName,
                MaxMessages = _settings.MaxMessagesPerConversation
            };
            conversation.OnEvicted = ArchiveEvicted;
            conversation.MarkMetadataDirty();
            _deletedKeyVersions.Remove(key);
            _conversations.Add(conversation);
        }

        _log($"新建会话 {createdName} ({key})");
        Changed?.Invoke();
        return conversation;
    }

    /// <summary>按平台中立 <see cref="ConversationId"/> 取会话（没有就新建），供通知/撤回事件使用而无需构造假消息。</summary>
    public BotConversation? GetOrCreateByConversation(ConversationId conversation, string? fallbackDisplayName = null)
    {
        if (conversation is null || string.IsNullOrWhiteSpace(conversation.PlatformId)
            || string.IsNullOrWhiteSpace(conversation.AccountScope) || string.IsNullOrWhiteSpace(conversation.NativeTargetId))
            return null;

        var key = ConversationIdCodec.Encode(conversation);
        if (!ConversationIdCodec.TryParse(key, out _)) return null;

        var isGroup = conversation.Kind == ConversationKind.GroupChat;
        var channel = Channels.ChannelOf(key);
        if (long.TryParse(conversation.NativeTargetId, CultureInfo.InvariantCulture, out var numericTarget) && numericTarget > 0)
            _source.RegisterTarget(string.IsNullOrEmpty(channel) ? Channels.Private : channel, isGroup, numericTarget);

        BotConversation? created;
        lock (_gate)
        {
            var existing = _conversations.FirstOrDefault(c => c.SourceKey == key);
            if (existing is not null)
                return existing;

            if (!string.IsNullOrEmpty(channel) && _source is IPlatformSourceRouter router)
            {
                foreach (var candidate in _conversations)
                {
                    if (Channels.ChannelOf(candidate.SourceKey) == channel && candidate.Kind == conversation.Kind)
                    {
                        var compat = router.CompatibilityTarget(candidate.SourceKey);
                        if (compat.IsGroup == isGroup && compat.Id.ToString(CultureInfo.InvariantCulture) == conversation.NativeTargetId)
                            return candidate;
                    }
                }
            }

            var tag = string.IsNullOrEmpty(channel) ? string.Empty : Channels.Tag(channel);
            var createdName = isGroup
                ? $"{tag}群聊 {conversation.NativeTargetId}"
                : (string.IsNullOrWhiteSpace(fallbackDisplayName) ? conversation.NativeTargetId : fallbackDisplayName.Trim());
            created = new BotConversation
            {
                SourceKey = key,
                TargetResolver = _source is IPlatformSourceRouter targetRouter ? () => targetRouter.CompatibilityTarget(key) : null,
                Kind = conversation.Kind,
                Name = createdName,
                MaxMessages = _settings.MaxMessagesPerConversation
            };
            created.OnEvicted = ArchiveEvicted;
            created.MarkMetadataDirty();
            _deletedKeyVersions.Remove(key);
            _conversations.Add(created);
        }

        _log($"新建会话 {created.Name} ({key})");
        Changed?.Invoke();
        return created;
    }

    /// <summary>更新活跃时间并重排（最近活跃在前）。</summary>
    public void Touch(BotConversation conversation)
    {
        lock (_gate)
        {
            _conversations.Remove(conversation);
            _conversations.Insert(0, conversation);
        }

        Changed?.Invoke();
    }

    /// <summary>删会话：从内存摘掉 + 显式删库（平时的保存只 upsert，不删任何东西）。返回被删的那个（没有则 null）。</summary>
    public BotConversation? Delete(string sourceKey)
    {
        BotConversation? conversation;
        _saveIoLock.Wait();
        try
        {
            lock (_gate)
            {
                conversation = _conversations.FirstOrDefault(c => c.SourceKey == sourceKey);
                if (conversation is null)
                {
                    return null;
                }

                _conversations.Remove(conversation);
                _clearedKeyVersions.Remove(sourceKey);
                _deletedKeyVersions[sourceKey] = ++_keyMutationVersion;
            }

            Interlocked.Increment(ref _saveVersion);
            FlushDirtyLockedSync();
        }
        finally
        {
            _saveIoLock.Release();
        }

        Changed?.Invoke();
        Deleted?.Invoke(conversation);
        return conversation;
    }
    /// <summary>面板发送前的通道闸门查询；恢复历史不等于放宽发送权限。</summary>
    public bool AllowsKey(string sourceKey) => _isWhitelistedKey(sourceKey);

    /// <summary>给面板会话改名并持久化。</summary>
    public bool Rename(string sourceKey, string name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length == 0 || value.Length > 80)
        {
            return false;
        }

        _saveIoLock.Wait();
        try
        {
            lock (_gate)
            {
                var conversation = _conversations.FirstOrDefault(c => c.SourceKey == sourceKey);
                if (conversation is null)
                {
                    return false;
                }

                conversation.Name = value;
            }

            Interlocked.Increment(ref _saveVersion);
            FlushDirtyLockedSync();
        }
        finally
        {
            _saveIoLock.Release();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>清空面板会话的活动消息与归档消息，但保留会话入口。</summary>
    public bool ClearMessages(string sourceKey)
    {
        _saveIoLock.Wait();
        try
        {
            lock (_gate)
            {
                var conversation = _conversations.FirstOrDefault(c => c.SourceKey == sourceKey);
                if (conversation is null)
                {
                    return false;
                }

                conversation.ClearMessages();
                _clearedKeyVersions[sourceKey] = ++_keyMutationVersion;
            }

            Interlocked.Increment(ref _saveVersion);
            FlushDirtyLockedSync();
        }
        finally
        {
            _saveIoLock.Release();
        }

        Changed?.Invoke();
        return true;
    }
    /// <summary>标记会话已读（真的从“未读”变成“已读”时才通知）。</summary>
    public void MarkRead(string sourceKey)
    {
        var conversation = Find(sourceKey);
        if (conversation?.MarkRead() == true)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// 启动时把库里的会话读回内存。
    /// 只恢复白名单里的：不在名单的会话即使库里有也不进上下文（入站那一道已经拦了，恢复再放进内存只会白占）。
    /// </summary>
    public void Restore()
    {
        try
        {
            var records = _store.LoadAsync();
            if (records.Count == 0)
            {
                return;
            }

            var restored = 0;
            foreach (var record in records)
            {
                if (string.IsNullOrWhiteSpace(record.SourceKey))
                {
                    continue;
                }

                lock (_gate)
                {
                    if (_conversations.Any(c => c.SourceKey == record.SourceKey))
                    {
                        continue;
                    }

                    var restoredConv = BotConversation.FromRecord(record, _settings.MaxMessagesPerConversation, ArchiveEvicted);
                    if (_source is IPlatformSourceRouter router)
                        restoredConv.TargetResolver = () => router.CompatibilityTarget(restoredConv.SourceKey);
                    _conversations.Add(restoredConv);

                    // 历史会话即使当前不在白名单也要恢复，供面板查询与审计回看；
                    // 只有仍在白名单的会话才登记为可发送目标。
                    var (restoredIsGroup, restoredId) = restoredConv.Target;
                    if (restoredId > 0 && _isWhitelistedKey(record.SourceKey))
                    {
                        _source.RegisterTarget(restoredConv.Channel, restoredIsGroup, restoredId);
                    }
                }

                restored++;
            }

            lock (_gate)
            {
                _conversations.Sort((a, b) => b.LastTime.CompareTo(a.LastTime));
            }

            _log($"[Store] 已恢复 {restored} 个会话");
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _log("[Store] 恢复会话失败: " + ex.Message);
        }
    }

    /// <summary>请求保存（合并窗口 + 版本号重检，见 <see cref="SaveLoopAsync" />）。</summary>
    public void Save()
    {
        Interlocked.Increment(ref _saveVersion);

        if (Interlocked.Exchange(ref _savePending, 1) == 1)
        {
            return; // 已有保存任务在跑，它会带上本次变更
        }

        _ = SaveLoopAsync();
    }

    /// <summary>停机或显式落盘入口：等待在途写完成并立即异步刷出全部剩余脏会话与脏消息。</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _saveIoLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FlushDirtyLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _saveIoLock.Release();
        }
    }

    private sealed record CapturedBatch(
        List<(BotConversation Conversation, BotConversation.DirtySnapshot Snapshot)> DirtyConversations,
        List<string> ClearedKeys,
        List<string> DeletedKeys,
        long CapturedKeyVersion)
    {
        public bool IsEmpty => DirtyConversations.Count == 0 && ClearedKeys.Count == 0 && DeletedKeys.Count == 0;

        public ConversationDirtyBatch ToDirtyBatch() => new(
            DirtyConversations.Select(x => x.Snapshot.Record).ToList(),
            ClearedKeys,
            DeletedKeys);
    }

    private CapturedBatch CaptureDirtyBatch()
    {
        lock (_gate)
        {
            var dirty = new List<(BotConversation, BotConversation.DirtySnapshot)>();
            for (var i = 0; i < _conversations.Count; i++)
            {
                var conversation = _conversations[i];
                var snapshot = conversation.CaptureDirtySnapshot();
                if (snapshot is not null)
                {
                    dirty.Add((conversation, snapshot));
                }
            }

            var cleared = _clearedKeyVersions.Count > 0 ? _clearedKeyVersions.Keys.ToList() : new List<string>();
            var deleted = _deletedKeyVersions.Count > 0 ? _deletedKeyVersions.Keys.ToList() : new List<string>();
            return new CapturedBatch(dirty, cleared, deleted, _keyMutationVersion);
        }
    }

    private void CommitCapturedBatch(CapturedBatch captured)
    {
        for (var i = 0; i < captured.DirtyConversations.Count; i++)
        {
            var (conversation, snapshot) = captured.DirtyConversations[i];
            conversation.CommitDirtySnapshot(snapshot.Version);
        }

        if (captured.ClearedKeys.Count == 0 && captured.DeletedKeys.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            for (var i = 0; i < captured.ClearedKeys.Count; i++)
            {
                var key = captured.ClearedKeys[i];
                if (_clearedKeyVersions.TryGetValue(key, out var version) && version <= captured.CapturedKeyVersion)
                {
                    _clearedKeyVersions.Remove(key);
                }
            }

            for (var i = 0; i < captured.DeletedKeys.Count; i++)
            {
                var key = captured.DeletedKeys[i];
                if (_deletedKeyVersions.TryGetValue(key, out var version) && version <= captured.CapturedKeyVersion)
                {
                    _deletedKeyVersions.Remove(key);
                }
            }
        }
    }

    private async Task FlushDirtyLockedAsync(CancellationToken ct)
    {
        var captured = CaptureDirtyBatch();
        if (captured.IsEmpty)
        {
            return;
        }

        if (_store is IConversationBatchRepository batch)
        {
            await batch.SaveBatchAsync(captured.ToDirtyBatch(), ct).ConfigureAwait(false);
        }
        else
        {
            FlushLegacyStore(captured);
        }

        CommitCapturedBatch(captured);
    }

    private void FlushDirtyLockedSync()
    {
        var captured = CaptureDirtyBatch();
        if (captured.IsEmpty)
        {
            return;
        }

        if (_store is IConversationBatchRepository batch)
        {
            batch.SaveBatch(captured.ToDirtyBatch());
        }
        else
        {
            FlushLegacyStore(captured);
        }

        CommitCapturedBatch(captured);
    }

    private void FlushLegacyStore(CapturedBatch captured)
    {
        for (var i = 0; i < captured.DeletedKeys.Count; i++)
        {
            _store.DeleteConversation(captured.DeletedKeys[i]);
        }

        for (var i = 0; i < captured.ClearedKeys.Count; i++)
        {
            _store.DeleteMessages(captured.ClearedKeys[i]);
        }

        if (captured.DirtyConversations.Count > 0)
        {
            _store.RequestSave(captured.DirtyConversations.Select(x => x.Snapshot.Record).ToList());
        }
    }

    /// <summary>
    /// 持久化循环（后台线程）：150ms 合并窗口内仅增量提取脏会话与脏消息异步落盘，
    /// 不阻塞接收线程且消除同步 GetAwaiter().GetResult()。
    /// </summary>
    private async Task SaveLoopAsync()
    {
        try
        {
            while (true)
            {
                var version = Interlocked.Read(ref _saveVersion);

                await EngineClock.Delay(150); // 合并窗口：短时间内的多次变更只写一次盘

                await _saveIoLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    await FlushDirtyLockedAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _saveIoLock.Release();
                }

                // 先放行，再检查期间是否有新变更 ——
                // 顺序不能反，否则会在临界区漏掉最后一次保存。
                Interlocked.Exchange(ref _savePending, 0);

                if (Interlocked.Read(ref _saveVersion) == version)
                {
                    return;
                }

                if (Interlocked.Exchange(ref _savePending, 1) == 1)
                {
                    return; // 已被其他调用接手
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _savePending, 0);
            _log("[Store] 保存会话失败: " + ex.Message);
        }
    }

    /// <summary>把超出滚动窗口的旧消息追加进归档（同一张表 archived=1），不丢历史但也不占内存。</summary>
    private void ArchiveEvicted(string sourceKey, IReadOnlyList<ChatMessage> evicted)
    {
        // 归档进库（messages 表 archived=1），不再另开 .jsonl 文件：
        // 面板翻旧账、按时间/关键词查、以后做自动清理都是一句 SQL。
        try
        {
            _store.AppendArchive(sourceKey, evicted);
        }
        catch (Exception ex)
        {
            _log("[Archive] 归档失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 这个会话里出现过的**名字**（≥2 字，去重）—— 显示层脱敏要用它做整词替换
    /// （把"张三"这样出现过的名字也一起遮掉，不只是遮 QQ 号）。
    /// </summary>
    public List<string> KnownNames(string sourceKey)
    {
        var names = new List<string>();
        var conversation = Find(sourceKey);
        if (conversation is not null)
        {
            names.AddRange(conversation.Messages
                .Where(m => m.SenderName is { Length: >= 2 })
                .Select(m => m.SenderName!));
        }

        return names.Distinct().ToList();
    }

    /// <summary>面板用：读某会话的归档（已溢出滚动窗口的旧消息，最新在前）。</summary>
    public List<ArchivedMessage> ReadArchive(string sourceKey, int limit)
        => _store.ReadArchive(sourceKey, limit);
}
