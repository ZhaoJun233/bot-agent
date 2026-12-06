import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import AgentWorkspaceView from '../../src/features/agent-chat/AgentWorkspaceView.vue'
import {
  ZbaRequestError,
  type ZbaAgentRolloutEntryView,
  type ZbaAgentSessionSummary,
  type ZbaClient,
  type ZbaSubagentSummary,
} from '../../src/api/zba'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
})

function makeConsoleClient(overrides: Partial<Record<string, unknown>> = {}): ZbaClient {
  const sessions: ZbaAgentSessionSummary[] = [
    {
      sessionId: 'ws-main',
      scopeKind: 'workspace_owner',
      scopeKey: 'workspace:owner',
      title: '主工作台会话',
      status: 'active',
      isCurrent: true,
      activeRunId: null,
      headSeq: 6,
      compactionEpoch: 0,
      rolloutBytes: 269000000,
      softLimitWarning: true,
      targetId: 'local.container',
      updatedAt: '2026-12-05T00:00:00Z',
    },
    {
      sessionId: 'ws-second',
      scopeKind: 'workspace_owner',
      scopeKey: 'workspace:owner',
      title: '调研会话',
      status: 'active',
      isCurrent: false,
      activeRunId: null,
      headSeq: 2,
      compactionEpoch: 0,
      rolloutBytes: 512,
      softLimitWarning: true,
      targetId: 'local.container',
      updatedAt: '2026-12-05T00:00:00Z',
    },
  ]

  let inputs = [
    {
      inputId: 'in-a',
      sessionId: 'ws-main',
      kind: 'followup',
      state: 'pending',
      sortOrder: 0,
      text: '第一条待办队列',
      sourceKind: 'web',
      createdAt: '2026-12-05T00:00:00Z',
      updatedAt: '2026-12-05T00:00:00Z',
    },
    {
      inputId: 'in-b',
      sessionId: 'ws-main',
      kind: 'steer',
      state: 'pending',
      sortOrder: 1,
      text: '第二条引导队列',
      sourceKind: 'web',
      createdAt: '2026-12-05T00:00:00Z',
      updatedAt: '2026-12-05T00:00:00Z',
    },
  ]

  const rolloutBySession: Record<string, ZbaAgentRolloutEntryView[]> = {
    'ws-main': [
      { entryId: 'e-3', seq: 3, kind: 'user_input', role: 'user', runId: 'r-1', contentText: '请检查环境', payloadJson: '{}', contentBytes: 12, truncated: false, compactionEpoch: 0, sourceSessionId: 'ws-main', createdAt: '2026-12-05T00:00:00Z' },
      { entryId: 'e-4', seq: 4, kind: 'tool_call', role: 'assistant', runId: 'r-1', toolCallId: 'tc-1', toolName: 'read', contentText: 'read AGENTS.md', payloadJson: '{}', contentBytes: 14, truncated: false, compactionEpoch: 0, sourceSessionId: 'ws-main', createdAt: '2026-12-05T00:00:00Z' },
      { entryId: 'e-5', seq: 5, kind: 'tool_result', role: 'tool', runId: 'r-1', toolCallId: 'tc-1', toolName: 'read', contentText: 'ok', payloadJson: '{}', contentBytes: 2, truncated: false, compactionEpoch: 0, sourceSessionId: 'ws-main', createdAt: '2026-12-05T00:00:00Z' },
      { entryId: 'e-6', seq: 6, kind: 'assistant_message', role: 'assistant', runId: 'r-1', contentText: '环境检查完成', payloadJson: '{}', contentBytes: 18, truncated: false, compactionEpoch: 0, sourceSessionId: 'ws-main', createdAt: '2026-12-05T00:00:00Z' },
    ],
    'ws-second': [
      { entryId: 'e-s1', seq: 1, kind: 'compaction_summary', role: 'system', runId: '', contentText: '已压缩摘要内容', payloadJson: '{}', contentBytes: 18, truncated: false, compactionEpoch: 1, sourceSessionId: 'ws-second', createdAt: '2026-12-05T00:00:00Z' },
    ],
  }

  let subagents: ZbaSubagentSummary[] = [
    {
      childSessionId: 'sub-1',
      parentSessionId: 'ws-main',
      title: '源码只读巡检',
      state: 'idle',
      delegatedTools: ['read', 'search_sessions'],
      modelProfileId: 'primary',
      inheritContext: false,
      lastReportSeq: 2,
      createdAt: '2026-12-05T00:00:00Z',
      updatedAt: '2026-12-05T00:00:00Z',
    },
  ]

  return {
    baseUrl: '',
    token: 'synthetic-token',
    listEvents: vi.fn(async () => ({ items: [], nextSequence: 0, resyncRequired: false, generatedAt: '2026-12-05T00:00:00Z' })),
    listScheduledJobs: vi.fn(async () => ({ revision: 1, jobs: [] })),
    readWorkspaceIdentity: vi.fn(async () => ({ enabled: false, shareTodos: false, shareKnowledge: false, sharePreferences: false, links: [] })),
    listPersonalTodos: vi.fn(async () => ({ revision: 1, items: [] })),
    readWorkspaceMessages: vi.fn(async () => ({ scopeKey: 'workspace:owner', lastSequence: 0, messages: [] })),
    listTasks: vi.fn(async () => ({ items: [], nextCursor: null })),
    listApprovals: vi.fn(async () => []),

    listAgentSessions: vi.fn(async () => ({ items: sessions, workspaceTotalBytes: 269000512, softLimitWarning: true })),
    createAgentSession: vi.fn(async (req: { title?: string }) => {
      const created: ZbaAgentSessionSummary = { ...sessions[1]!, sessionId: 'ws-new', title: req.title ?? '工作台会话', isCurrent: false, headSeq: 0 }
      sessions.push(created)
      rolloutBySession['ws-new'] = []
      return created
    }),
    readAgentRollout: vi.fn(async (sessionId: string, opts: { beforeSeq?: number } = {}) => {
      if (opts.beforeSeq === 3) {
        return {
          sessionId,
          headSeq: 6,
          compactionEpoch: 0,
          nextBeforeSeq: null,
          items: [
            { entryId: 'e-1', seq: 1, kind: 'user_input', role: 'user', runId: 'r-0', contentText: '更早的历史记录', payloadJson: '{}', contentBytes: 18, truncated: false, compactionEpoch: 0, sourceSessionId: sessionId, createdAt: '2026-12-05T00:00:00Z' },
          ],
        }
      }
      const items = [...(rolloutBySession[sessionId] ?? [])]
      return {
        sessionId,
        headSeq: items.length,
        compactionEpoch: 0,
        nextBeforeSeq: sessionId === 'ws-main' ? 3 : null,
        items,
      }
    }),
    listAgentInputs: vi.fn(async (sessionId: string) => ({ sessionId, items: [...inputs] })),
    promptAgentSession: vi.fn(async () => ({ accepted: true, replayed: false, reasonCode: 'started', sessionId: 'ws-main', inputId: 'in-p', runId: 'run-p' })),
    enqueueAgentInput: vi.fn(async (sessionId: string, req: { kind: string; text: string }) => {
      inputs.push({ inputId: 'in-c', sessionId, kind: req.kind, state: 'pending', sortOrder: 2, text: req.text, sourceKind: 'web', createdAt: '2026-12-05T00:00:00Z', updatedAt: '2026-12-05T00:00:00Z' })
      return { accepted: true, replayed: false, reasonCode: 'queued', sessionId, inputId: 'in-c', runId: null }
    }),
    updateAgentInput: vi.fn(async (sessionId: string, inputId: string, req: { text?: string; promoteToSteer?: boolean }) => {
      inputs = inputs.map((item) =>
        item.inputId === inputId
          ? { ...item, text: req.text ?? item.text, kind: req.promoteToSteer ? 'steer' : item.kind }
          : item
      )
      return { sessionId, items: [...inputs] }
    }),
    reorderAgentInputs: vi.fn(async (sessionId: string, ordered: string[]) => {
      inputs = ordered.map((id, idx) => ({ ...inputs.find((x) => x.inputId === id)!, sortOrder: idx }))
      return { sessionId, items: [...inputs] }
    }),
    deleteAgentInput: vi.fn(async (sessionId: string, inputId: string) => {
      inputs = inputs.filter((item) => item.inputId !== inputId)
      return { sessionId, items: [...inputs] }
    }),
    continueAgentSession: vi.fn(async () => ({ accepted: true, replayed: false, reasonCode: 'continued', sessionId: 'ws-main', inputId: 'in-a', runId: 'run-c' })),
    stopAgentSession: vi.fn(async () => ({ accepted: true, replayed: false, reasonCode: 'stopped', sessionId: 'ws-main', inputId: null, runId: null })),
    compactAgentSession: vi.fn(async () => {
      const compactEntry: ZbaAgentRolloutEntryView = {
        entryId: 'e-compact', seq: 7, kind: 'compaction_summary', role: 'system', runId: '',
        contentText: '新压缩摘要', payloadJson: '{}', contentBytes: 12, truncated: false,
        compactionEpoch: 1, sourceSessionId: 'ws-main', createdAt: '2026-12-05T00:00:00Z',
      }
      rolloutBySession['ws-main']!.push(compactEntry)
      return compactEntry
    }),
    forkAgentSession: vi.fn(async () => {
      const forked: ZbaAgentSessionSummary = { ...sessions[0]!, sessionId: 'ws-fork', title: '主工作台会话 (分叉)', isCurrent: false }
      sessions.push(forked)
      rolloutBySession['ws-fork'] = []
      return forked
    }),
    archiveAgentSession: vi.fn(async (sessionId: string) => {
      const target = sessions.find((s) => s.sessionId === sessionId)!
      target.status = 'archived'
      return { ...target }
    }),
    restoreAgentSession: vi.fn(async (sessionId: string) => {
      const target = sessions.find((s) => s.sessionId === sessionId)!
      target.status = 'active'
      return { ...target }
    }),
    searchAgentSessions: vi.fn(async () => ({
      query: '压缩摘要',
      hits: [{ sessionId: 'ws-second', sourceSessionId: 'ws-second', entryId: 'e-s1', seq: 1, kind: 'compaction_summary', snippet: '已压缩摘要内容', startOffset: 0, totalChars: 7, createdAt: '2026-12-05T00:00:00Z' }],
    })),
    listAgentSubagents: vi.fn(async (sessionId: string) => ({ parentSessionId: sessionId, items: [...subagents] })),
    listAgentAttempts: vi.fn(async () => ({ items: [] })),
    listExecutionNodes: vi.fn(async () => ({ enabled: false, serverPinSha256: '', items: [] })),
    controlAgentSubagent: vi.fn(async (_sessionId: string, childId: string, req: { action: string }) => {
      subagents = subagents.map((s) => (s.childSessionId === childId ? { ...s, state: req.action === 'archive' ? 'archived' : 'running' } : s))
      return { ok: true, childSessionId: childId, action: req.action, state: req.action === 'archive' ? 'archived' : 'running', reasonCode: 'ok' }
    }),
    ...overrides,
  } as unknown as ZbaClient
}

describe('AgentWorkspaceView Phase C integration', () => {
  it('renders soft limit banner, collapsible Activity Line, older rollout pagination, queue ops, compact/fork & subagent drawer', async () => {
    const client = makeConsoleClient()
    const wrapper = mount(AgentWorkspaceView, {
      attachTo: document.body,
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Soft limit warning & main transcript entries
    expect(wrapper.get('[data-testid="wc-soft-limit-banner"]').text()).toContain('256 MiB')
    expect(wrapper.get('[data-testid="wc-transcript"]').text()).toContain('请检查环境')
    expect(wrapper.get('[data-testid="wc-transcript"]').text()).toContain('环境检查完成')

    // Activity Line collapsed by default, expands on toggle
    expect(wrapper.find('[data-testid="wc-activity-details-act-4-5"]').exists()).toBe(false)
    await wrapper.get('[data-testid="wc-activity-toggle-act-4-5"]').trigger('click')
    expect(wrapper.get('[data-testid="wc-activity-details-act-4-5"]').text()).toContain('read AGENTS.md')

    // Pagination loads older seq entries
    await wrapper.get('[data-testid="wc-load-older"]').trigger('click')
    await flushPromises()
    expect(client.readAgentRollout).toHaveBeenCalledWith('ws-main', { beforeSeq: 3, limit: 50 })
    expect(wrapper.get('[data-testid="wc-transcript"]').text()).toContain('更早的历史记录')

    // Queue ops: edit, promote, reorder, delete
    await wrapper.get('[data-testid="wc-queue-edit-in-a"]').trigger('click')
    await wrapper.get('[data-testid="wc-queue-edit-input-in-a"]').setValue('已编辑队列文案')
    await wrapper.get('[data-testid="wc-queue-edit-save-in-a"]').trigger('click')
    await flushPromises()
    expect(client.updateAgentInput).toHaveBeenCalledWith('ws-main', 'in-a', { text: '已编辑队列文案' })

    await wrapper.get('[data-testid="wc-queue-promote-in-a"]').trigger('click')
    await flushPromises()
    expect(client.updateAgentInput).toHaveBeenCalledWith('ws-main', 'in-a', { promoteToSteer: true })

    await wrapper.get('[data-testid="wc-queue-down-in-a"]').trigger('click')
    await flushPromises()
    expect(client.reorderAgentInputs).toHaveBeenCalledWith('ws-main', ['in-b', 'in-a'])

    await wrapper.get('[data-testid="wc-queue-delete-in-b"]').trigger('click')
    await flushPromises()
    expect(client.deleteAgentInput).toHaveBeenCalledWith('ws-main', 'in-b')

    // Authorized search scoped to workspace_owner & jump to hit session via search modal
    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('压缩摘要')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    expect(client.searchAgentSessions).toHaveBeenCalledWith({ query: '压缩摘要', scopeKind: 'workspace_owner', limit: 50 })
    await wrapper.get('[data-testid="wc-search-hit-e-s1"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-compaction-card"]').text()).toContain('已压缩摘要内容')

    // Compact back on ws-main via session more menu
    await wrapper.get('[data-testid="agent-thread-item-ws-main"] .agw-thread-main').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="agent-session-more"]').trigger('click')
    await wrapper.get('[data-testid="wc-compact"]').trigger('click')
    await flushPromises()
    expect(client.compactAgentSession).toHaveBeenCalledWith('ws-main')
    expect(wrapper.get('[data-testid="wc-compaction-card"]').text()).toContain('新压缩摘要')

    // Subagent drawer send + archive
    await wrapper.get('[data-testid="wc-subagents-toggle"]').trigger('click')
    expect(wrapper.get('[data-testid="wc-sub-card-sub-1"]').text()).toContain('search_sessions')
    await wrapper.get('[data-testid="wc-sub-input-sub-1"]').setValue('补充检查单测')
    await wrapper.get('[data-testid="wc-sub-send-sub-1"]').trigger('click')
    await flushPromises()
    expect(client.controlAgentSubagent).toHaveBeenCalledWith('ws-main', 'sub-1', { action: 'send', text: '补充检查单测' })
    await wrapper.get('[data-testid="wc-sub-archive-sub-1"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-sub-state-sub-1"]').text()).toBe('已归档')
    expect((wrapper.get('[data-testid="wc-sub-stop-sub-1"]').element as HTMLButtonElement).disabled).toBe(true)
  })

  it('surfaces scope_not_allowed error and enforces read-mode gating + immediate wipe on lock in AgentWorkspaceView', async () => {
    const client = makeConsoleClient({
      searchAgentSessions: vi.fn(async () => {
        throw new ZbaRequestError(403, 'scope_not_allowed', '禁止跨权访问')
      }),
    })
    const wrapper = mount(AgentWorkspaceView, {
      attachTo: document.body,
      props: { client, mode: 'read', writesEnabled: false, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Read-only mode blocks private rollout console and shows unlock gate
    expect(wrapper.find('[data-testid="agent-readonly-gate"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="wc-console"]').exists()).toBe(false)

    // Switch to admin mode
    await wrapper.setProps({ mode: 'admin', writesEnabled: true })
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-console"]').exists()).toBe(true)

    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('forbidden')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="error-notice"]').text()).toContain('workspace:owner')
    // P2-3: business 403 scope_not_allowed must NOT demote admin or emit auth-expired
    expect(wrapper.emitted('auth-expired')).toBeUndefined()

    // P2-3: 403 forbidden DOES emit auth-expired
    const forbiddenClient = makeConsoleClient({
      searchAgentSessions: vi.fn(async () => {
        throw new ZbaRequestError(403, 'forbidden', '需要管理员凭据')
      }),
    })
    await wrapper.setProps({ client: forbiddenClient })
    await flushPromises()
    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('denied')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.emitted('auth-expired')).toHaveLength(1)

    // Downgrade to read mode clears console immediately
    await wrapper.setProps({ mode: 'read', writesEnabled: false })
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-console"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="agent-readonly-gate"]').exists()).toBe(true)
  })

  it('P1-5 guards refreshSubagents, selectSession failure, runSearch, and queue mutations against stale out-of-order responses', async () => {
    let resolveSubA!: (v: { parentSessionId: string; items: ZbaSubagentSummary[] }) => void
    const subAPromise = new Promise<{ parentSessionId: string; items: ZbaSubagentSummary[] }>((r) => {
      resolveSubA = r
    })
    let subCall = 0
    let failSecondDetail = false
    let resolveSearch!: (v: { query: string; hits: Array<Record<string, unknown>> }) => void
    const searchPromise = new Promise<{ query: string; hits: Array<Record<string, unknown>> }>((r) => {
      resolveSearch = r
    })
    let resolveDelete!: (v: { sessionId: string; items: unknown[] }) => void
    const deletePromise = new Promise<{ sessionId: string; items: unknown[] }>((r) => {
      resolveDelete = r
    })

    const subB: ZbaSubagentSummary = {
      childSessionId: 'sub-b-only',
      parentSessionId: 'ws-second',
      title: 'B专属子代理',
      state: 'running',
      delegatedTools: ['read'],
      modelProfileId: 'primary',
      inheritContext: false,
      lastReportSeq: 0,
      createdAt: '2026-12-05T00:00:00Z',
      updatedAt: '2026-12-05T00:00:00Z',
    }

    const baseClient = makeConsoleClient()
    const origReadRollout = baseClient.readAgentRollout
    const client = makeConsoleClient({
      listAgentSubagents: vi.fn((sessionId: string) => {
        subCall++
        if (sessionId === 'ws-main' && subCall === 2) return subAPromise
        if (sessionId === 'ws-second') return Promise.resolve({ parentSessionId: 'ws-second', items: [subB] })
        return Promise.resolve({ parentSessionId: sessionId, items: [] })
      }),
      readAgentRollout: vi.fn((sessionId: string, opts?: { beforeSeq?: number; limit?: number }) => {
        if (failSecondDetail && sessionId === 'ws-second') {
          return Promise.reject(new ZbaRequestError(500, 'read_failed', 'boom'))
        }
        return origReadRollout(sessionId, opts)
      }),
      searchAgentSessions: vi.fn(() => searchPromise),
      deleteAgentInput: vi.fn(() => deletePromise),
    })

    const wrapper = mount(AgentWorkspaceView, {
      attachTo: document.body,
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    // 1. Subagent refresh in flight on ws-main while switching to ws-second
    await wrapper.get('[data-testid="wc-subagents-toggle"]').trigger('click')
    await wrapper.get('[data-testid="wc-sub-refresh"]').trigger('click')
    await wrapper.get('[data-testid="agent-thread-item-ws-second"] .agw-thread-main').trigger('click')
    await flushPromises()
    resolveSubA({
      parentSessionId: 'ws-main',
      items: [{ ...subB, childSessionId: 'stale-sub-from-A', parentSessionId: 'ws-main', title: '旧会话串台子代理' }],
    })
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-sub-card-stale-sub-from-A"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wc-sub-card-sub-b-only"]').exists()).toBe(true)

    // 2. Switching to ws-second when detail load fails clears ws-main stale data immediately
    await wrapper.get('[data-testid="agent-thread-item-ws-main"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-transcript"]').text()).toContain('请检查环境')

    failSecondDetail = true
    await wrapper.get('[data-testid="agent-thread-item-ws-second"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-transcript"]').text()).not.toContain('请检查环境')
    expect(wrapper.find('[data-testid="error-notice"]').exists()).toBe(true)
    failSecondDetail = false

    // 3. runSearch in flight when clearSensitiveState() (or read downgrade) runs does not backfill
    await wrapper.get('[data-testid="agent-thread-item-ws-main"] .agw-thread-main').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('race-query')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await wrapper.setProps({ mode: 'read', writesEnabled: false })
    await flushPromises()
    resolveSearch({
      query: 'race-query',
      hits: [{ sessionId: 'ws-main', sourceSessionId: 'ws-main', entryId: 'e-stale', seq: 1, kind: 'user_input', snippet: 'stale', startOffset: 0, totalChars: 5, createdAt: '2026-12-05T00:00:00Z' }],
    })
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-search-results"]').exists()).toBe(false)

    // 4. Pending input mutation in flight when switching / downgrading does not overwrite pendingInputs
    await wrapper.setProps({ mode: 'admin', writesEnabled: true })
    await flushPromises()
    await wrapper.get('[data-testid="wc-queue-delete-in-a"]').trigger('click')
    await wrapper.setProps({ mode: 'read', writesEnabled: false })
    await flushPromises()
    resolveDelete({
      sessionId: 'ws-main',
      items: [{ inputId: 'in-zombie', sessionId: 'ws-main', kind: 'followup', state: 'pending', sortOrder: 0, text: '僵尸队列项', sourceKind: 'web', createdAt: '2026-12-05T00:00:00Z', updatedAt: '2026-12-05T00:00:00Z' }],
    })
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-queue-item-in-zombie"]').exists()).toBe(false)
  })
})
