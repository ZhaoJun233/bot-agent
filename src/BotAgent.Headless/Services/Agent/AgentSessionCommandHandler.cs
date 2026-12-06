using BotAgent.Domain.Agent;
using BotAgent.Domain.Conversation;
using BotAgent.Domain.Ports;
using BotAgent.Domain.Qq;
using BotAgent.Domain.Scheduler;
using BotAgent.Services.Conversations;
using BotAgent.Services.OneBot;

namespace BotAgent.Services.Agent;

/// <summary>
/// <c>//</c> 命令中的会话台账查询与变更处理（help/sessions/runs/rename/new/use/del/reset）。
/// </summary>
internal sealed class AgentSessionCommandHandler
{
    private readonly SettingsBox _box;
    private readonly IAgentSessionStore _agentSessions;
    private readonly ConversationRegistry _registry;
    private readonly IModelClient _brain;
    private readonly AgentHooks _hooks;
    private readonly AgentCommandAccessPolicy _policy;

    public AgentSessionCommandHandler(
        SettingsBox box,
        IAgentSessionStore agentSessions,
        ConversationRegistry registry,
        IModelClient brain,
        AgentHooks hooks,
        AgentCommandAccessPolicy policy)
    {
        _box = box;
        _agentSessions = agentSessions;
        _registry = registry;
        _brain = brain;
        _hooks = hooks;
        _policy = policy;
    }

    private AppSettings Settings => _box.Current;

    public string MaybeMask(string text, string? sourceKey = null)
        => MaskingRules.Text(Settings.AgentMaskSensitive, text, sourceKey is null ? null : _registry.KnownNames(sourceKey));

    public string ChatLabel(BotConversation conversation)
        => MaskingRules.ChatLabel(Settings.AgentMaskSensitive, conversation);

    public string HelpText(string sourceKey)
    {
        var list = _agentSessions.List(sourceKey);
        var current = list.FirstOrDefault(s => _agentSessions.IsCurrent(sourceKey, s));
        return
            "服务器 Agent 命令：\n" +
            "//<要做的事>         把这句话交给服务器内置 agent 去干（例：//看下 E:/bot 里最新的报错）\n" +
            "//@server <事>       这一条强制走服务器内置 agent\n" +
            "//sessions         列出这个聊天的会话（几个、叫什么、多少轮、哪个是当前）\n" +
            "//sessions all     列出**所有聊天**的会话总数与标题\n" +
            "//new [名字]       开一个新会话并切过去（不带名字就用第一句话自动起标题）\n" +
            "//use 序号|名字     切到某个会话\n" +
            "//rename 名字      给当前会话改名字\n" +
            "//reset            清空当前服务器会话\n" +
            "//del 序号|名字     删掉某个服务器会话\n" +
            "//stop             停掉正在跑的服务器任务\n" +
            "//status           看服务器 agent 的开关/当前会走哪边\n" +
            "//help             看这份说明\n" +
            "（//@host、//@设备名、//import、//pi 已随本机桥退役，会被明确拒绝）\n" +
            $"（当前会话：{(current is null ? "还没有，发一句 //指令 会自动建" : $"「{MaybeMask(current.Name, sourceKey)}」 {current.Turns} 轮")}）";
    }

    public async Task<bool> TryHandleSessionSubCommandAsync(
        BotConversation conversation,
        string payload,
        string head,
        string want,
        string? named,
        bool isOpsAuthorized)
    {
        if (await TryHandleSessionQueryAsync(conversation, payload, head, isOpsAuthorized))
        {
            return true;
        }

        if (await TryHandleRenameAsync(conversation, payload, head))
        {
            return true;
        }

        return await TryHandleSessionMutationAsync(conversation, payload, head, want, named);
    }

    public async Task ReplyNoRouteAsync(BotConversation conversation, bool serverSwitch)
    {
        await _hooks.SendPlainAsync(conversation, serverSwitch
            ? "这条没法跑：服务器 agent 现在不可用。"
            : "这条没法跑：服务器 agent 开关是关的，请在面板里打上。");
    }

    public async Task ReplyRemovedTargetAsync(BotConversation conversation, string target)
    {
        await _hooks.SendPlainAsync(conversation,
            $"「{MaybeMask(target, conversation.SourceKey)}」是已退役的外部设备目标；本机 pi 桥已移除，// 命令现在只走服务器内置 agent。" +
            "请把 AgentTarget 改成 server/auto，并使用 //@server。");
    }

    public async Task SummarizeSessionTitleAsync(AgentTask task)
    {
        try
        {
            if (task.SessionRef is not { } session || _brain is null)
            {
                return;
            }

            // 手动改过名的会话不动（//rename 的意图优先）
            if (_agentSessions.Find(task.SourceKey, session.Id) is not { AutoNamed: true } current)
            {
                return;
            }

            var digest = _agentSessions.SessionDigest(task.SourceKey, session.Id);
            if (string.IsNullOrWhiteSpace(digest))
            {
                return;
            }

            var title = await _brain.SummarizeSessionTitleAsync(digest, current.Name, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            if (_agentSessions.SetAutoTitle(task.SourceKey, session.Id, title))
            {
                _hooks.Log($"[会话] 按上下文综结标题：「{current.Name}」→「{title}」");
            }
        }
        catch (Exception ex)
        {
            _hooks.Log("[会话] 综结标题失败（不影响任务）: " + ex.Message);
        }
    }

    private async Task<bool> TryHandleSessionQueryAsync(
        BotConversation conversation, string payload, string head, bool isOpsAuthorized)
    {
        var rest = payload.Length > head.Length ? payload[head.Length..].Trim() : string.Empty;
        if (head is "sessions" or "会话" or "session")
        {
            if (rest.Equals("all", StringComparison.OrdinalIgnoreCase) || rest is "全部" or "所有")
            {
                if (!isOpsAuthorized)
                {
                    await _hooks.SendPlainAsync(conversation, "全局会话概览仅限号主（BotOwner）查询。");
                    return true;
                }

                await _hooks.SendPlainAsync(conversation, DescribeAllSessions());
                return true;
            }

            await _hooks.SendPlainAsync(conversation, DescribeSessions(conversation.SourceKey));
            return true;
        }

        if (head is "runs" or "流水" or "记录")
        {
            var cur = _agentSessions.FindCurrent(conversation.SourceKey, "server");
            if (cur is null)
            {
                await _hooks.SendPlainAsync(conversation, "这个聊天还没有 agent 会话（发一条 //指令 会自动建一个，或 //new 新建）。");
                return true;
            }

            var runs = _agentSessions.Runs(conversation.SourceKey, cur.Id);
            if (runs.Count == 0)
            {
                await _hooks.SendPlainAsync(conversation, $"会话「{MaybeMask(cur.Name, conversation.SourceKey)}」还没有执行记录。");
                return true;
            }

            var lines = new List<string> { $"会话「{MaybeMask(cur.Name, conversation.SourceKey)}」的执行记录（最近 {runs.Count} 次）：" };
            for (var i = 0; i < Math.Min(8, runs.Count); i++)
            {
                var r = runs[i];
                var when = r.At.ToString("MM-dd HH:mm");
                var state = r.Ok is null ? "⏳ 在跑" : r.Ok.Value ? "✅" : "❌";
                var extra = r.Ok is null ? string.Empty : $"{r.DurationMs / 1000.0:F0}s{(r.ToolCalls > 0 ? $"/{r.ToolCalls}工具" : string.Empty)}";
                lines.Add($"{i + 1}. {when} {state}{extra} {MaybeMask(TextRules.Shorten(r.Prompt, 24), conversation.SourceKey)}" +
                          (r.Result.Length > 0 ? $" → {MaybeMask(TextRules.Shorten(r.Result, 26), conversation.SourceKey)}" : string.Empty));
            }

            lines.Add("（//sessions 看会话）");
            await _hooks.SendPlainAsync(conversation, string.Join("\n", lines));
            return true;
        }

        if (head is "pi" or "Pi" or "PI" or "import" or "导入")
        {
            await _hooks.SendPlainAsync(conversation, "//pi / //import 已随本机桥退役；现在只有服务器内置 agent 会话。");
            return true;
        }

        return false;
    }

    private async Task<bool> TryHandleRenameAsync(BotConversation conversation, string payload, string head)
    {
        if (head is not ("rename" or "改名"))
        {
            return false;
        }

        var rest = payload.Length > head.Length ? payload[head.Length..].Trim() : string.Empty;
        if (rest.Length == 0)
        {
            await _hooks.SendPlainAsync(conversation, "用法：//rename <新名字>（给`//sessions`里标「←」那个会话改名）");
            return true;
        }

        // 不新建会话：避免无会话时 //rename 凭空造出空会话。
        var cur = _agentSessions.FindCurrent(conversation.SourceKey, "server");
        if (cur is null)
        {
            await _hooks.SendPlainAsync(conversation, "这个聊天还没有 agent 会话（发一条 //指令 会自动建一个，或 //new 新建）。");
            return true;
        }

        if (_agentSessions.Rename(conversation.SourceKey, cur.Id, rest))
        {
            await _hooks.SendPlainAsync(conversation,
                $"已把 [服务器内置] 里那个会话（{cur.Turns} 轮）改名为「{rest}」。\n" +
                "（它现在是手动命名，按上下文自动综结不会再动它；//sessions 里那行会带「←」）");
        }
        else
        {
            await _hooks.SendPlainAsync(conversation, "改名没成功（名字空？）。");
        }

        return true;
    }

    private async Task<bool> TryHandleSessionMutationAsync(
        BotConversation conversation, string payload, string head, string want, string? named)
    {
        var rest = payload.Length > head.Length ? payload[head.Length..].Trim() : string.Empty;
        if (head is "new" or "新会话")
        {
            var route = _policy.ResolveRoute(want, named);
            if (!route.UseServer)
            {
                await ReplyNoRouteAsync(conversation, route.ServerSwitch);
                return true;
            }
            var created = _agentSessions.Create(conversation.SourceKey, "server", rest.Length > 0 ? rest : null);
            await _hooks.SendPlainAsync(conversation,
                $"已开新会话「{MaybeMask(created.Name, conversation.SourceKey)}」（服务器内置）。" +
                "下一句 //指令 就从空上下文开始；想切回去用 //use 名字。");
            return true;
        }

        if (head is "use" or "switch" or "切换")
        {
            if (rest.Length == 0)
            {
                await _hooks.SendPlainAsync(conversation, "用法：//use <会话名或序号>（先 //sessions 看列表）");
                return true;
            }

            var target = ResolveSessionRef(conversation.SourceKey, rest);
            if (target is null || !_agentSessions.Use(conversation.SourceKey, target, out var used))
            {
                await _hooks.SendPlainAsync(conversation, $"没找到会话「{rest}」。先 //sessions 看看有哪些。");
                return true;
            }

            await _hooks.SendPlainAsync(conversation,
                $"好，切到会话「{MaybeMask(used!.Name, conversation.SourceKey)}」（服务器内置，已有 {used.Turns} 轮）。" +
                "下一句 //指令 就接在它后面。");
            return true;
        }

        if (head is "del" or "delete" or "rm" or "删除")
        {
            if (rest.Length == 0)
            {
                await _hooks.SendPlainAsync(conversation, "用法：//del <会话名或序号>（先 //sessions 看列表）");
                return true;
            }

            var target = ResolveSessionRef(conversation.SourceKey, rest);
            var deleted = target is null ? null : _agentSessions.Delete(conversation.SourceKey, target);
            if (deleted is null)
            {
                await _hooks.SendPlainAsync(conversation, $"没找到会话「{rest}」。先 //sessions 看看有哪些。");
                return true;
            }

            await _hooks.SendPlainAsync(conversation, $"已删除会话「{MaybeMask(deleted.Name, conversation.SourceKey)}」。当前会话已自动换成新的。");
            return true;
        }

        if (head is "reset" or "clear" or "清空")
        {
            var current = _agentSessions.FindCurrent(conversation.SourceKey, "server");
            if (current is null)
            {
                await _hooks.SendPlainAsync(conversation, "这个聊天还没有服务器 agent 会话（发一条 //指令 会自动建一个，或 //new 新建）。");
                return true;
            }

            var had = current.History.Count;
            var hadRuns = current.Runs.Count;
            var oldTitle = current.Name;
            if (_agentSessions.Reset(conversation.SourceKey, current.Id) is null)
            {
                await _hooks.SendPlainAsync(conversation, "清空没成功（会话可能已不存在）。");
                return true;
            }

            if (oldTitle.Length > 0)
            {
                RenameSessionQuietly(conversation.SourceKey, current.Id);
            }

            var parts = new List<string>();
            if (had > 0) parts.Add($"{had} 条历史");
            if (hadRuns > 0) parts.Add($"{hadRuns} 条执行记录");
            await _hooks.SendPlainAsync(conversation,
                $"已清空服务器会话「{MaybeMask(oldTitle, conversation.SourceKey)}」{(parts.Count > 0 ? "（" + string.Join("、", parts) + "）" : "（本来就空）")}—— 下一句从零开始。");
            return true;
        }

        return false;
    }

    private string DescribeAllSessions()
    {
        var chats = _agentSessions.AllChats()
            .Where(c => !string.Equals(c.SourceKey, SchedulerLimits.WorkspaceOwnerScopeKey, StringComparison.Ordinal))
            .ToList();
        var total = chats.Sum(c => c.Sessions.Count);
        if (total == 0)
        {
            return "现在一个 agent 会话都没有（发一句 //指令 就有了）。";
        }

        var lines = new List<string> { $"全部 agent 会话：{chats.Count} 个聊天 / 共 {total} 个会话" };
        var chatIndex = 0;
        foreach (var (key, sessions) in chats.Take(10))
        {
            chatIndex++;
            var conv = _registry.Snapshot().FirstOrDefault(c => c.SourceKey == key);
            var name = conv is not null ? ChatLabel(conv) : (Settings.AgentMaskSensitive ? AgentMask.ChatLabel(key) : key);
            var titles = sessions.Take(6).Select((s, i) =>
                $"{i + 1}) 服务器·{MaybeMask(s.Name, key)}({s.Turns}轮){(_agentSessions.IsCurrent(key, s) ? "←" : string.Empty)}");
            var more = sessions.Count > 6 ? $" 等 {sessions.Count} 个" : string.Empty;
            lines.Add($"{chatIndex}. {name}（{sessions.Count} 个）：{string.Join("、", titles)}{more}");
        }

        if (chats.Count > 10)
        {
            lines.Add($"（还有 {chats.Count - 10} 个聊天的没列出来）");
        }

        lines.Add("看某个聊天的完整列表：在那个聊天里发 //sessions。");
        return string.Join("\n", lines);
    }

    private string DescribeSessions(string sourceKey)
    {
        var list = _agentSessions.List(sourceKey);
        if (list.Count == 0)
        {
            return "这个会话还没有 agent 会话（发第一条 //指令 时会自动建一个）。\n" +
                   "用法：//new [名字] 新建、//use <名字|序号> 切换、//del <名字|序号> 删除、//reset 清空当前。";
        }

        var primary = _agentSessions.FindCurrent(sourceKey, "server");
        var lines = new List<string> { $"agent 会话（共 {list.Count} 个，← 是下一句指令会用的；改它们用 //use 序号）：" };
        for (var i = 0; i < list.Count; i++)
        {
            var s = list[i];
            var ago = Clock.Now - s.UpdatedAt;
            var when = ago.TotalMinutes < 1 ? "刚刚"
                : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} 分钟前"
                : ago.TotalDays < 1 ? $"{(int)ago.TotalHours} 小时前"
                : $"{(int)ago.TotalDays} 天前";
            var mark = primary is not null && s.Id == primary.Id ? " ←" : string.Empty;
            lines.Add($"{i + 1}. {MaybeMask(s.Name, sourceKey)} [服务器内置] {s.Turns} 轮 · {when}{mark}");
        }

        lines.Add("用法：//new [名字] 新建并切换、//use 序号|名字 切换、//rename 名字 改名（改标 ← 那个）、//del 序号|名字 删除、//reset 清空标 ← 那个；//help 看全部命令。");
        return string.Join("\n", lines);
    }

    private string ResolveSessionRef(string sourceKey, string reference)
    {
        var list = _agentSessions.List(sourceKey);
        if (int.TryParse(reference.Trim(), out var index) && index >= 1 && index <= list.Count)
        {
            return list[index - 1].Id;
        }

        return reference.Trim();
    }

    private void RenameSessionQuietly(string sourceKey, string sessionId)
    {
        try
        {
            var list = _agentSessions.List(sourceKey);
            var index = list.FindIndex(s => s.Id == sessionId);
            var name = index >= 0 ? $"新会话 {index + 1}" : "新会话";
            _agentSessions.SetAutoTitle(sourceKey, sessionId, name);
        }
        catch (Exception ex)
        {
            _hooks.Log($"会话改名失败（无所谓，不影响清空）: {ex.GetType().Name} {ex.Message}");
        }
    }
}
