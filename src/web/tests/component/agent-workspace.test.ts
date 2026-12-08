import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import AgentWorkspaceView from '../../src/features/agent-chat/AgentWorkspaceView.vue'
import {
  ZbaRequestError,
  type ZbaAgentAttemptPage,
  type ZbaAgentRolloutEntryView,
  type ZbaAgentSessionSummary,
  type ZbaApprovalSummary,
  type ZbaClient,
  type ZbaExecutionNodeListResponse,
  type ZbaStatus,
  type ZbaSubagentSummary,
} from '../../src/api/zba'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
})

function makeStatus(overrides: Partial<ZbaStatus> = {}): ZbaStatus {
  return {
    state: 'healthy',
    ready: true,
    version: '2.0.0',
    startedAt: '2026-12-05T00:00:00Z',
    updatedAt: '2026-12-05T08:00:00Z',
    configurationApplyState: 'applied',
    components: [
      {
        id: 'driver:feishu/default',
        kind: 'driver',
        displayName: '飞书通道',
        state: 'disconnected',
        available: false,
      },
      {
        id: 'driver:qq.private/default',
        kind: 'driver',
        displayName: 'QQ 私域',
        state: 'running',
        available: true,
      },
    ],
    recentErrors: [
      { at: '2026-12-05T07:55:00Z', scope: 'platform.feishu', code: 'model_timeout' },
    ],
    ...overrides,
  }
}

function makeWorkspaceClient(overrides: Partial<Record<string, unknown>> = {}): ZbaClient {
  const sessions: ZbaAgentSessionSummary[] = [
    {
      sessionId: 'ws-main',
      scopeKind: 'workspace_owner',
      scopeKey: 'workspace:owner',
      title: '主工作台会话',
      status: 'active',
      isCurrent: true,
      activeRunId: null,
      headSeq: 7,
      compactionEpoch: 0,
      rolloutBytes: 269000000,
      softLimitWarning: true,
      targetId: 'local.container',
      updatedAt: '2026-12-05T08:00:00Z',
    },
    {
      sessionId: 'ws-second',
      scopeKind: 'workspace_owner',
      scopeKey: 'workspace:owner',
      title: '诊断排查会话',
      status: 'active',
      isCurrent: false,
      activeRunId: 'run-active',
      headSeq: 3,
      compactionEpoch: 1,
      rolloutBytes: 1024,
      softLimitWarning: false,
      targetId: 'node:node-alpha',
      updatedAt: '2026-12-05T07:00:00Z',
    },
  ]

  let inputs = [
    {
      inputId: 'in-a',
      sessionId: 'ws-main',
      kind: 'followup',
      state: 'pending',
      sortOrder: 0,
      text: '第一条后续输入',
      sourceKind: 'web',
      createdAt: '2026-12-05T08:00:00Z',
      updatedAt: '2026-12-05T08:00:00Z',
    },
    {
      inputId: 'in-b',
      sessionId: 'ws-main',
      kind: 'steer',
      state: 'pending',
      sortOrder: 1,
      text: '第二条插队输入',
      sourceKind: 'web',
      createdAt: '2026-12-05T08:00:00Z',
      updatedAt: '2026-12-05T08:00:00Z',
    },
  ]

  const rolloutBySession: Record<string, ZbaAgentRolloutEntryView[]> = {
    'ws-main': [
      {
        entryId: 'e-3',
        seq: 3,
        kind: 'user_input',
        role: 'user',
        runId: 'run-ok',
        contentText: '检查构建并验证 Markdown 链接 [bad](javascript:alert(1))',
        payloadJson: '{}',
        contentBytes: 40,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-main',
        createdAt: '2026-12-05T08:00:00Z',
      },
      {
        entryId: 'e-4',
        seq: 4,
        kind: 'tool_call',
        role: 'assistant',
        runId: 'run-ok',
        toolCallId: 'tc-1',
        toolName: 'read_file',
        contentText: 'read package.json',
        payloadJson: '{}',
        contentBytes: 17,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-main',
        createdAt: '2026-12-05T08:00:01Z',
      },
      {
        entryId: 'e-5',
        seq: 5,
        kind: 'tool_result',
        role: 'tool',
        runId: 'run-ok',
        toolCallId: 'tc-1',
        toolName: 'read_file',
        contentText: 'ok',
        payloadJson: '{}',
        contentBytes: 2,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-main',
        createdAt: '2026-12-05T08:00:02Z',
      },
      {
        entryId: 'e-6',
        seq: 6,
        kind: 'assistant_message',
        role: 'assistant',
        runId: 'run-ok',
        contentText: '健康轮次回复：点击 [恶意链接](javascript:alert(1)) 与 [安全链接](https://example.com)',
        payloadJson: '{}',
        contentBytes: 48,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-main',
        createdAt: '2026-12-05T08:00:03Z',
      },
      {
        entryId: 'e-7',
        seq: 7,
        kind: 'assistant_message',
        role: 'assistant',
        runId: 'run-fallback',
        contentText: '已完成重试回退回答。',
        payloadJson: '{}',
        contentBytes: 24,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-main',
        createdAt: '2026-12-05T08:01:00Z',
      },
    ],
    'ws-second': [
      {
        entryId: 'e-s1',
        seq: 1,
        kind: 'compaction_summary',
        role: 'system',
        runId: '',
        contentText: '已压缩摘要内容',
        payloadJson: '{}',
        contentBytes: 18,
        truncated: false,
        compactionEpoch: 1,
        sourceSessionId: 'ws-second',
        createdAt: '2026-12-05T07:00:00Z',
      },
      {
        entryId: 'e-s2',
        seq: 2,
        kind: 'subagent_report',
        role: 'assistant',
        runId: 'run-active',
        contentText: '子代理阶段回报完成',
        payloadJson: '{}',
        contentBytes: 24,
        truncated: false,
        compactionEpoch: 1,
        sourceSessionId: 'ws-second',
        createdAt: '2026-12-05T07:01:00Z',
      },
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
      createdAt: '2026-12-05T08:00:00Z',
      updatedAt: '2026-12-05T08:00:00Z',
    },
  ]

  const attemptsPage: ZbaAgentAttemptPage = {
    sessionId: 'ws-main',
    items: [
      {
        attemptId: 'att-ok',
        runId: 'run-ok',
        stepIndex: 1,
        attemptIndex: 1,
        protocolMode: 'native_tools',
        fallbackReason: '',
        providerId: 'primary',
        modelId: 'synthetic-main',
        status: 'succeeded',
        promptTokens: 120,
        completionTokens: 40,
        durationMs: 280,
        errorCode: '',
        safeErrorSummary: '',
        createdAt: '2026-12-05T08:00:03Z',
      },
      {
        attemptId: 'att-fb',
        runId: 'run-fallback',
        stepIndex: 1,
        attemptIndex: 1,
        protocolMode: 'prompt_tools',
        fallbackReason: 'tool_schema_unsupported',
        providerId: 'primary',
        modelId: 'synthetic-fallback',
        status: 'succeeded',
        promptTokens: 200,
        cachedPromptTokens: 80,
        completionTokens: 55,
        durationMs: 640,
        errorCode: '',
        safeErrorSummary: '',
        createdAt: '2026-12-05T08:01:00Z',
      },
    ],
  }

  let approvals: ZbaApprovalSummary[] = [
    {
      id: 'apr-1',
      toolId: 'shell',
      summary: '运行只读测试命令',
      session: 'ws-main',
      sessionId: 'ws-main',
      expiresAt: '2026-12-06T00:00:00Z',
      policyVersion: 1,
    },
  ]

  const executionNodesResp: ZbaExecutionNodeListResponse = {
    enabled: true,
    serverPinSha256: 'pin-sha256',
    items: [
      {
        nodeId: 'node-alpha',
        targetId: 'node:node-alpha',
        connected: true,
        targetEpoch: 2,
        apiEnabled: true,
        os: 'linux',
        arch: 'x64',
        shell: '/bin/sh',
        agentHome: '/srv/node',
        activeGrants: 0,
      },
    ],
  }

  return {
    baseUrl: '',
    token: 'synthetic-token',
    listEvents: vi.fn(async () => ({ items: [], nextSequence: 0, resyncRequired: false, generatedAt: '2026-12-05T08:00:00Z' })),
    listExecutionNodes: vi.fn(async () => executionNodesResp),
    listApprovals: vi.fn(async () => [...approvals]),
    decideApproval: vi.fn(async (id: string, approve: boolean) => {
      approvals = approvals.filter((a) => a.id !== id)
      return { ok: true, decision: approve ? 'approved' : 'rejected', reasonCode: 'ok' }
    }),
    updateAgentSessionApprovalMode: vi.fn(async (sessionId: string, approvalMode: string) => {
      const target = sessions.find((s) => s.sessionId === sessionId)!
      target.approvalMode = approvalMode
      return { ...target }
    }),
    listAgentSessions: vi.fn(async (opts?: { includeArchived?: boolean }) => ({
      items: sessions.filter((s) => opts?.includeArchived || s.status !== 'archived'),
      workspaceTotalBytes: 269001536,
      softLimitWarning: true,
    })),
    createAgentSession: vi.fn(async (req: { title?: string | null; targetId?: string | null; cwd?: string | null; modelProfileId?: string | null }) => {
      const created: ZbaAgentSessionSummary = {
        ...sessions[1]!,
        sessionId: 'ws-created',
        title: req.title ?? '新建会话',
        targetId: req.targetId ?? 'local.container',
        activeRunId: null,
        isCurrent: false,
        headSeq: 0,
      }
      sessions.unshift(created)
      rolloutBySession['ws-created'] = []
      return created
    }),
    readAgentRollout: vi.fn(async (sessionId: string) => ({
      sessionId,
      headSeq: (rolloutBySession[sessionId] ?? []).length,
      compactionEpoch: 0,
      nextBeforeSeq: null,
      items: [...(rolloutBySession[sessionId] ?? [])],
    })),
    listAgentInputs: vi.fn(async (sessionId: string) => ({
      sessionId,
      items: sessionId === 'ws-main' ? [...inputs] : [],
    })),
    promptAgentSession: vi.fn(async () => ({
      accepted: true,
      replayed: false,
      reasonCode: 'ok',
      sessionId: 'ws-created',
      runId: 'run-created',
    })),
    enqueueAgentInput: vi.fn(async (sessionId: string, req: { kind: string; text: string }) => {
      inputs.push({
        inputId: 'in-new',
        sessionId,
        kind: req.kind,
        state: 'pending',
        sortOrder: inputs.length,
        text: req.text,
        sourceKind: 'web',
        createdAt: '2026-12-05T08:05:00Z',
        updatedAt: '2026-12-05T08:05:00Z',
      })
      return { accepted: true, replayed: false, reasonCode: 'queued', sessionId, inputId: 'in-new', runId: null }
    }),
    updateAgentInput: vi.fn(async (sessionId: string, inputId: string, req: { text?: string; promoteToSteer?: boolean }) => {
      inputs = inputs.map((item) =>
        item.inputId === inputId
          ? { ...item, text: req.text ?? item.text, kind: req.promoteToSteer ? 'steer' : item.kind }
          : item
      )
      return { sessionId, items: [...inputs] }
    }),
    reorderAgentInputs: vi.fn(async (sessionId: string, orderedIds: string[]) => {
      inputs = orderedIds.map((id, idx) => ({ ...inputs.find((x) => x.inputId === id)!, sortOrder: idx }))
      return { sessionId, items: [...inputs] }
    }),
    deleteAgentInput: vi.fn(async (sessionId: string, inputId: string) => {
      inputs = inputs.filter((item) => item.inputId !== inputId)
      return { sessionId, items: [...inputs] }
    }),
    continueAgentSession: vi.fn(async () => ({ accepted: true, replayed: false, reasonCode: 'continued', sessionId: 'ws-main', runId: 'run-c' })),
    stopAgentSession: vi.fn(async () => ({ accepted: true, replayed: false, reasonCode: 'stopped', sessionId: 'ws-main', runId: null })),
    compactAgentSession: vi.fn(async () => ({
      entryId: 'e-compact',
      seq: 8,
      kind: 'compaction_summary',
      role: 'system',
      runId: '',
      contentText: '新增压缩摘要',
      payloadJson: '{}',
      contentBytes: 12,
      truncated: false,
      compactionEpoch: 1,
      sourceSessionId: 'ws-main',
      createdAt: '2026-12-05T08:06:00Z',
    })),
    forkAgentSession: vi.fn(async (sessionId: string) => {
      const forked: ZbaAgentSessionSummary = {
        ...sessions.find((s) => s.sessionId === sessionId)!,
        sessionId: 'ws-fork',
        title: '分叉会话',
        activeRunId: null,
      }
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
      hits: [
        {
          sessionId: 'ws-second',
          sourceSessionId: 'ws-second',
          entryId: 'e-s1',
          seq: 1,
          kind: 'compaction_summary',
          snippet: '已压缩摘要内容',
          startOffset: 0,
          totalChars: 7,
          createdAt: '2026-12-05T07:00:00Z',
        },
      ],
    })),
    listAgentSubagents: vi.fn(async (sessionId: string) => ({ parentSessionId: sessionId, items: [...subagents] })),
    controlAgentSubagent: vi.fn(async (_sessionId: string, childId: string, req: { action: string }) => {
      subagents = subagents.map((s) =>
        s.childSessionId === childId
          ? { ...s, state: req.action === 'archive' ? 'archived' : 'running' }
          : s
      )
      return { ok: true, childSessionId: childId, action: req.action, state: req.action === 'archive' ? 'archived' : 'running', reasonCode: 'ok' }
    }),
    listAgentAttempts: vi.fn(async () => attemptsPage),
    ...overrides,
  } as unknown as ZbaClient
}

describe('AgentWorkspaceView Phase 2 UI', () => {
  it('enforces read-only gate with zero private fetches and emits unlock / settings events', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'read',
        writesEnabled: false,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(wrapper.get('[data-testid="agent-readonly-gate"]').text()).toContain('只读')
    expect(wrapper.find('[data-testid="wc-console"]').exists()).toBe(false)
    expect(client.listAgentSessions).not.toHaveBeenCalled()
    expect(client.readAgentRollout).not.toHaveBeenCalled()
    expect(client.listAgentAttempts).not.toHaveBeenCalled()
    expect(client.listApprovals).not.toHaveBeenCalled()
    expect(client.searchAgentSessions).not.toHaveBeenCalled()

    await wrapper.get('[data-testid="agent-unlock-admin"]').trigger('click')
    expect(wrapper.emitted('toggle-admin')).toHaveLength(1)

    await wrapper.get('[data-testid="agent-readonly-settings-link"]').trigger('click')
    expect(wrapper.emitted('open-settings')).toEqual([['overview']])
  })

  it('supports G2 draft new session mode, starter prompt prefill without auto-send, first-message create+prompt, and empty session creation', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="agent-new-session"]').trigger('click')
    expect(wrapper.find('[data-testid="agent-draft-bar"]').exists()).toBe(true)

    // Starter prompt only prefills without triggering promptAgentSession
    await wrapper.get('[data-testid="agent-starter-0"]').trigger('click')
    expect((wrapper.get('[data-testid="wc-input-text"]').element as HTMLTextAreaElement).value).toContain('定时任务')
    expect(client.promptAgentSession).not.toHaveBeenCalled()

    // Bind draft target, cwd, modelProfileId, title and submit first message
    await wrapper.get('[data-testid="agent-draft-target"]').setValue('node:node-alpha')
    await wrapper.get('[data-testid="agent-draft-cwd"]').setValue('/srv/bot')
    await wrapper.get('[data-testid="agent-draft-model"]').setValue('primary')
    await wrapper.get('[data-testid="wc-new-title"]').setValue('草稿首句会话')
    await wrapper.get('[data-testid="wc-input-text"]').setValue('第一条检查消息')
    await wrapper.get('[data-testid="wc-composer"]').trigger('submit')
    await flushPromises()

    expect(client.createAgentSession).toHaveBeenCalledWith({
      title: '草稿首句会话',
      targetId: 'node:node-alpha',
      cwd: '/srv/bot',
      modelProfileId: 'primary',
    })
    expect(client.promptAgentSession).toHaveBeenCalledWith('ws-created', '第一条检查消息')

    // Explicit empty session creation remains available
    await wrapper.get('[data-testid="agent-new-session"]').trigger('click')
    await wrapper.get('[data-testid="wc-new-title"]').setValue('预留空会话')
    await wrapper.get('[data-testid="wc-create-session"]').trigger('click')
    await flushPromises()
    expect(client.createAgentSession).toHaveBeenCalledWith({
      title: '预留空会话',
      targetId: 'local.container',
    })
  })

  it('renders SafeMarkdown without v-html, collapsible Activity timeline, and G3 1-line attempt hint only on fallback/error runs', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // SafeMarkdown sanitizes javascript: links inside assistant entries
    const assistantHtml = wrapper.get('[data-testid="wc-entry-6"]').html()
    expect(assistantHtml).not.toContain('javascript:')
    expect(wrapper.find('a[href^="javascript:"]').exists()).toBe(false)
    expect(wrapper.find('a[href="https://example.com"]').exists()).toBe(true)

    // Activity collapsed by default -> expands on click
    expect(wrapper.find('[data-testid="wc-activity-details-act-4-5"]').exists()).toBe(false)
    await wrapper.get('[data-testid="wc-activity-toggle-act-4-5"]').trigger('click')
    expect(wrapper.get('[data-testid="wc-activity-details-act-4-5"]').text()).toContain('read package.json')

    // G3: healthy turn (seq 6, run-ok) has NO attempt hint; fallback turn (seq 7, run-fallback) shows 1-line hint opening Attempts drawer
    expect(wrapper.find('[data-testid="agent-attempt-hint-6"]').exists()).toBe(false)
    await wrapper.get('[data-testid="agent-attempt-hint-7"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="inspector-attempts-panel"]').text()).toContain('tool_schema_unsupported')
  })

  it('handles G4 approval strip, queue strip edit/promote/reorder/delete & empty hide, plus Composer IME guard and running steer auto-switch', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // G4 Approval strip visible above composer
    expect(wrapper.get('[data-testid="agent-approval-strip"]').text()).toContain('shell')
    await wrapper.get('[data-testid="agent-approval-approve-apr-1"]').trigger('click')
    await flushPromises()
    expect(client.decideApproval).toHaveBeenCalledWith('apr-1', true)
    expect(wrapper.find('[data-testid="agent-approval-strip"]').exists()).toBe(false)

    // Queue CRUD and zero-footprint when empty
    await wrapper.get('[data-testid="wc-queue-edit-in-a"]').trigger('click')
    await wrapper.get('[data-testid="wc-queue-edit-input-in-a"]').setValue('修改后的队列文本')
    await wrapper.get('[data-testid="wc-queue-edit-save-in-a"]').trigger('click')
    await flushPromises()
    expect(client.updateAgentInput).toHaveBeenCalledWith('ws-main', 'in-a', { text: '修改后的队列文本' })

    await wrapper.get('[data-testid="wc-queue-promote-in-a"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="wc-queue-down-in-a"]').trigger('click')
    await flushPromises()
    expect(client.reorderAgentInputs).toHaveBeenCalledWith('ws-main', ['in-b', 'in-a'])

    await wrapper.get('[data-testid="wc-queue-delete-in-a"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="wc-queue-delete-in-b"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-queue-panel"]').exists()).toBe(false)

    // Composer IME guard: isComposing & Shift+Enter must NOT submit; plain Enter DOES submit
    const textarea = wrapper.get('[data-testid="wc-input-text"]')
    await textarea.setValue('IME 测试消息')
    await textarea.trigger('keydown', { key: 'Enter', isComposing: true })
    await textarea.trigger('keydown', { key: 'Enter', shiftKey: true })
    expect(client.promptAgentSession).not.toHaveBeenCalled()

    await textarea.trigger('keydown', { key: 'Enter', isComposing: false, shiftKey: false })
    await flushPromises()
    expect(client.promptAgentSession).toHaveBeenCalledWith('ws-main', 'IME 测试消息')

    // Selecting a running session auto-switches mode to steer
    await wrapper.get('[data-testid="agent-thread-item-ws-second"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-compaction-card"]').text()).toContain('已压缩摘要内容')
    expect(wrapper.get('[data-testid="agent-mode-steer"]').attributes('aria-pressed')).toBe('true')
  })

  it('operates 4-tab Inspector Drawer (Subagents, Approvals, Attempts, Hub Status) and Esc close', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="wc-subagents-toggle"]').trigger('click')
    expect(wrapper.get('[data-testid="wc-sub-card-sub-1"]').text()).toContain('search_sessions')
    await wrapper.get('[data-testid="wc-sub-input-sub-1"]').setValue('复核结果')
    await wrapper.get('[data-testid="wc-sub-send-sub-1"]').trigger('click')
    await flushPromises()
    expect(client.controlAgentSubagent).toHaveBeenCalledWith('ws-main', 'sub-1', { action: 'send', text: '复核结果' })
    await wrapper.get('[data-testid="wc-sub-archive-sub-1"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-sub-state-sub-1"]').text()).toBe('已归档')

    await wrapper.get('[data-testid="inspector-tab-approvals"]').trigger('click')
    expect(wrapper.get('[data-testid="inspector-approvals-panel"]').text()).toContain('shell')

    await wrapper.get('[data-testid="inspector-tab-hub"]').trigger('click')
    expect(wrapper.get('[data-testid="inspector-hub-panel"]').text()).toContain('1/2 在线')
    await wrapper.get('[data-testid="inspector-goto-platforms"]').trigger('click')
    expect(wrapper.emitted('open-settings')).toEqual([['platforms']])

    await wrapper.get('[data-testid="agent-open-attempts"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="inspector-attempts-panel"]').text()).toContain('synthetic-fallback')

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await flushPromises()
    expect(wrapper.find('[data-testid="agent-inspector-drawer"]').exists()).toBe(false)
  })

  it('opens Search Modal via Ctrl+K, enforces P2-3 error handling (403 scope_not_allowed vs forbidden), and clears state on lock/downgrade', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
        totalSettingsDraftCount: 2,
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Sidebar displays settings draft & alert aggregation without decorative pills
    expect(wrapper.get('[data-testid="open-settings-hub"]').text()).toContain('2 项未保存')
    expect(wrapper.get('[data-testid="open-settings-hub"]').text()).toContain('1 项通道异常')

    // Ctrl+K opens search modal and jumps to compaction summary session
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true }))
    await flushPromises()
    expect(wrapper.find('[data-testid="agent-search-modal"]').exists()).toBe(true)
    await wrapper.get('[data-testid="wc-search-input"]').setValue('压缩摘要')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    expect(client.searchAgentSessions).toHaveBeenCalledWith({
      query: '压缩摘要',
      scopeKind: 'workspace_owner',
      limit: 50,
    })
    await wrapper.get('[data-testid="wc-search-hit-e-s1"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="agent-search-modal"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="wc-compaction-card"]').text()).toContain('已压缩摘要内容')

    // G8 sidebar hover/focus fork/archive/restore + wc-soft-limit-banner on ws-main
    await wrapper.get('[data-testid="agent-thread-item-ws-main"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-soft-limit-banner"]').text()).toContain('256 MiB')

    await wrapper.get('[data-testid="agent-thread-archive-ws-second"]').trigger('click')
    await flushPromises()
    expect(client.archiveAgentSession).toHaveBeenCalledWith('ws-second')
    await wrapper.get('[data-testid="wc-include-archived"]').setValue(true)
    await flushPromises()
    await wrapper.get('[data-testid="agent-thread-restore-ws-second"]').trigger('click')
    await flushPromises()
    expect(client.restoreAgentSession).toHaveBeenCalledWith('ws-second')

    // P2-3: 403 scope_not_allowed must NOT emit auth-expired; 403 forbidden MUST emit auth-expired
    const scopeDeniedClient = makeWorkspaceClient({
      searchAgentSessions: vi.fn(async () => {
        throw new ZbaRequestError(403, 'scope_not_allowed', '禁止跨权访问')
      }),
    })
    await wrapper.setProps({ client: scopeDeniedClient })
    await flushPromises()
    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('chat')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="error-notice"]').text()).toContain('workspace:owner')
    expect(wrapper.emitted('auth-expired')).toBeUndefined()

    const forbiddenClient = makeWorkspaceClient({
      searchAgentSessions: vi.fn(async () => {
        throw new ZbaRequestError(403, 'forbidden', '需要管理员凭据')
      }),
    })
    await wrapper.setProps({ client: forbiddenClient })
    await flushPromises()
    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('admin-required')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    expect(wrapper.emitted('auth-expired')).toHaveLength(1)

    // Downgrade to readonly immediately clears sensitive state
    await wrapper.setProps({ mode: 'read', writesEnabled: false })
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-console"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="agent-readonly-gate"]').exists()).toBe(true)
  })

  it('keeps newly created draft session visible if initial prompt fails and blocks IME Enter submit in queue inline editor', async () => {
    const promptError = vi.fn(async () => {
      throw new Error('upstream_timeout')
    })
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // P2-3: Queue inline edit <input> ignores IME composition Enter (isComposing / keyCode 229)
    await wrapper.get('[data-testid="wc-queue-edit-in-a"]').trigger('click')
    const editInput = wrapper.get('[data-testid="wc-queue-edit-input-in-a"]')
    await editInput.setValue('IME 组词未上屏')
    await editInput.trigger('keydown', { key: 'Enter', isComposing: true })
    await editInput.trigger('keydown', { key: 'Enter', keyCode: 229 })
    expect(client.updateAgentInput).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="wc-queue-edit-input-in-a"]').exists()).toBe(true)

    await editInput.trigger('keydown', { key: 'Enter', isComposing: false })
    await flushPromises()
    expect(client.updateAgentInput).toHaveBeenCalledWith('ws-main', 'in-a', { text: 'IME 组词未上屏' })

    // P1-3 UI integration: create succeeds + prompt throws -> draft bar disappears, sidebar shows new thread, composer retains text
    ;(client.promptAgentSession as unknown as ReturnType<typeof vi.fn>).mockImplementationOnce(promptError)
    await wrapper.get('[data-testid="agent-new-session"]').trigger('click')
    await wrapper.get('[data-testid="wc-new-title"]').setValue('首句失败可见会话')
    await wrapper.get('[data-testid="wc-input-text"]').setValue('重试发出的第一句')
    await wrapper.get('[data-testid="wc-composer"]').trigger('submit')
    await flushPromises()

    expect(client.createAgentSession).toHaveBeenCalledTimes(1)
    expect(wrapper.find('[data-testid="error-notice"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="agent-draft-bar"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="agent-thread-item-ws-created"]').exists()).toBe(true)
    expect((wrapper.get('[data-testid="wc-input-text"]').element as HTMLTextAreaElement).value).toBe('重试发出的第一句')

    // Retry sends directly without calling createAgentSession again
    await wrapper.get('[data-testid="wc-composer"]').trigger('submit')
    await flushPromises()
    expect(client.createAgentSession).toHaveBeenCalledTimes(1)
    expect(client.promptAgentSession).toHaveBeenLastCalledWith('ws-created', '重试发出的第一句')
  })

  it('defaults compaction_summary body collapsed while keeping text testable, starts composer at rows=1, tracks scroll topbar hairline, and toggles draft extra options', async () => {
    const client = makeWorkspaceClient()
    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // 1. Composer textarea starts at rows="1"
    expect(wrapper.get('[data-testid="wc-input-text"]').attributes('rows')).toBe('1')

    // 2. Topbar toggles .is-scrolled only when transcript scrollTop > 8 and resets on session switch
    const header = wrapper.get('[data-testid="agent-session-header"]')
    const transcript = wrapper.get('[data-testid="wc-transcript"]')
    expect(header.classes()).not.toContain('is-scrolled')
    Object.defineProperty(transcript.element, 'scrollTop', { value: 24, writable: true, configurable: true })
    await transcript.trigger('scroll')
    expect(header.classes()).toContain('is-scrolled')

    // Switch to ws-second (which contains compaction_summary): header hairline resets & compaction is default-collapsed
    await wrapper.get('[data-testid="agent-thread-item-ws-second"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(header.classes()).not.toContain('is-scrolled')

    const compactionToggle = wrapper.get('[data-testid="wc-compaction-card"] .agw-compaction-toggle')
    const compactionBody = wrapper.get('[data-testid="wc-compaction-card"] .agw-compaction-body')
    expect(compactionToggle.attributes('aria-expanded')).toBe('false')
    expect((compactionBody.element as HTMLElement).style.display).toBe('none')
    await compactionToggle.trigger('click')
    expect(compactionToggle.attributes('aria-expanded')).toBe('true')
    expect((compactionBody.element as HTMLElement).style.display).toBe('')

    // 3. DraftBar mobile extra toggle updates aria-expanded while keeping cwd/model mounted
    await wrapper.get('[data-testid="agent-new-session"]').trigger('click')
    const moreBtn = wrapper.get('[data-testid="agent-draft-more-toggle"]')
    expect(moreBtn.attributes('aria-expanded')).toBe('false')
    await moreBtn.trigger('click')
    expect(moreBtn.attributes('aria-expanded')).toBe('true')
    expect(wrapper.find('[data-testid="agent-draft-cwd"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="agent-draft-model"]').exists()).toBe(true)
  })

  it('supports inline full-access approval switch with Q2 in-flight approval preservation, draft approval override, and >=1440px companion dock resize/collapse without banners or chat SignalLineTrack', async () => {
    const origWidth = window.innerWidth
    Object.defineProperty(window, 'innerWidth', { value: 1520, writable: true, configurable: true })
    try {
      const client = makeWorkspaceClient()
      const wrapper = mount(AgentWorkspaceView, {
        props: {
          client,
          mode: 'admin',
          writesEnabled: true,
          active: true,
          status: makeStatus(),
        },
      })
      mounted.push(wrapper)
      await flushPromises()

      // >=1440px auto-docks companion panel with left/right resizers, and never mounts #/chat SignalLineTrack
      expect(wrapper.find('[data-testid="agent-companion-dock"]').exists()).toBe(true)
      expect(wrapper.find('[data-testid="agent-inspector-drawer"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="agent-left-resizer"]').exists()).toBe(true)
      expect(wrapper.find('[data-testid="agent-right-resizer"]').exists()).toBe(true)
      expect(wrapper.find('[data-testid="agent-signal-line"]').exists()).toBe(false)

      // Collapsing companion dock hides right resizer and widens reading column & dock stack
      await wrapper.get('[data-testid="agent-companion-collapse"]').trigger('click')
      expect(wrapper.find('[data-testid="agent-companion-dock"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="agent-right-resizer"]').exists()).toBe(false)
      expect(wrapper.get('.agw-reading-col').classes()).toContain('is-expanded-reading')
      expect(wrapper.get('.agw-dock-stack').classes()).toContain('is-expanded-reading')

      // Re-open via companion toggle button
      await wrapper.get('[data-testid="agent-companion-toggle"]').trigger('click')
      expect(wrapper.find('[data-testid="agent-companion-dock"]').exists()).toBe(true)

      // Clicking composer approval switch opens confirmation modal; confirming keeps Q2 in-flight approval strip visible
      await wrapper.get('[data-testid="agent-approval-mode-switch"]').trigger('click')
      expect(wrapper.find('[data-testid="agent-full-access-confirm"]').exists()).toBe(true)
      await wrapper.get('[data-testid="agent-full-access-submit"]').trigger('click')
      await flushPromises()

      expect(client.updateAgentSessionApprovalMode).toHaveBeenCalledWith('ws-main', 'full_access')
      expect(wrapper.find('[data-testid="agent-approval-strip"]').exists()).toBe(true)
      expect(wrapper.find('[data-testid="agent-approval-full-access-note"]').exists()).toBe(true)
      expect(wrapper.find('[data-testid="agent-signal-line"]').exists()).toBe(false)

      // Approving in-flight approval removes strip completely with NO full-access banner; state converges on mode switch & sidebar badge
      await wrapper.get('[data-testid="agent-approval-approve-apr-1"]').trigger('click')
      await flushPromises()
      expect(wrapper.find('[data-testid="agent-approval-strip"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="agent-full-access-banner"]').exists()).toBe(false)
      expect(wrapper.get('[data-testid="agent-approval-mode-switch"]').attributes('data-approval-mode')).toBe('full_access')

      // One-click revert back to controlled without confirmation modal
      await wrapper.get('[data-testid="agent-approval-mode-switch"]').trigger('click')
      await flushPromises()
      expect(wrapper.find('[data-testid="agent-full-access-confirm"]').exists()).toBe(false)
      expect(client.updateAgentSessionApprovalMode).toHaveBeenLastCalledWith('ws-main', 'tool_level')
      expect(wrapper.get('[data-testid="agent-approval-mode-switch"]').attributes('data-approval-mode')).toBe('tool_level')

      // Draft approvalMode selection passes explicit approvalMode in createAgentSession
      await wrapper.get('[data-testid="agent-new-session"]').trigger('click')
      await wrapper.get('[data-testid="agent-draft-approval-mode"]').setValue('full_access')
      await wrapper.get('[data-testid="wc-new-title"]').setValue('免审批草稿会话')
      await wrapper.get('[data-testid="wc-create-session"]').trigger('click')
      await flushPromises()
      expect(client.createAgentSession).toHaveBeenCalledWith({
        title: '免审批草稿会话',
        targetId: 'local.container',
        approvalMode: 'full_access',
      })
    } finally {
      Object.defineProperty(window, 'innerWidth', { value: origWidth, writable: true, configurable: true })
    }
  })

  it('isolates foreign approvals, attributes subagent approvals, shows 空闲 vs 运行中, localizes attempt 成功, and displays real sub.approvalMode', async () => {
    const client = makeWorkspaceClient({
      listAgentSessions: vi.fn(async () => ({
        items: [
          {
            sessionId: 'ws-main',
            scopeKind: 'workspace_owner',
            scopeKey: 'workspace:owner',
            title: '主工作台会话',
            status: 'active',
            isCurrent: true,
            activeRunId: null,
            headSeq: 7,
            compactionEpoch: 0,
            rolloutBytes: 512,
            softLimitWarning: false,
            targetId: 'local.container',
            updatedAt: '2026-12-05T08:00:00Z',
            approvalMode: 'full_access',
          },
          {
            sessionId: 'ws-second',
            scopeKind: 'workspace_owner',
            scopeKey: 'workspace:owner',
            title: '诊断排查会话',
            status: 'active',
            isCurrent: false,
            activeRunId: 'run-active',
            headSeq: 3,
            compactionEpoch: 1,
            rolloutBytes: 1024,
            softLimitWarning: false,
            targetId: 'node:node-alpha',
            updatedAt: '2026-12-05T07:00:00Z',
            approvalMode: 'tool_level',
          },
        ],
        workspaceTotalBytes: 1536,
        softLimitWarning: false,
        defaultApprovalMode: 'tool_level',
      })),
      listApprovals: vi.fn(async (): Promise<ZbaApprovalSummary[]> => [
        {
          id: 'apr-foreign-group',
          toolId: 'shell',
          summary: '外来群聊审批，不能串台到 ws-main',
          session: 'group:10001',
          expiresAt: '2030-01-01T00:00:00Z',
          policyVersion: 1,
        },
        {
          id: 'apr-other-session',
          toolId: 'write',
          summary: '另一工作台会话的审批',
          session: 'session:ws-second',
          sessionId: 'ws-second',
          expiresAt: '2030-01-01T00:00:00Z',
          policyVersion: 1,
        },
      ]),
      listAgentSubagents: vi.fn(async (): Promise<{ parentSessionId: string; items: ZbaSubagentSummary[] }> => ({
        parentSessionId: 'ws-main',
        items: [
          {
            childSessionId: 'sub-real-1',
            parentSessionId: 'ws-main',
            title: '实态权限子代理',
            state: 'completed',
            delegatedTools: ['read'],
            modelProfileId: 'fast',
            inheritContext: true,
            lastReportSeq: 2,
            createdAt: '2026-12-05T08:00:00Z',
            updatedAt: '2026-12-05T08:01:00Z',
            approvalMode: 'tool_level',
          },
        ],
      })),
    })

    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        status: makeStatus(),
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Idle active session renders 空闲 (never 运行中) while ws-second with activeRunId renders 运行中
    expect(wrapper.get('[data-testid="agent-session-header"]').text()).toContain('空闲')
    expect(wrapper.get('[data-testid="agent-thread-item-ws-main"]').text()).toContain('空闲')
    expect(wrapper.get('[data-testid="agent-thread-item-ws-second"]').text()).toContain('运行中')

    // Foreign approvals (group:10001 & ws-second) do NOT populate ws-main approval strip or render full-access banner
    expect(wrapper.find('[data-testid="agent-approval-strip"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="agent-full-access-banner"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="agent-approval-mode-switch"]').attributes('data-approval-mode')).toBe('full_access')

    // Real sub.approvalMode overrides parent sessionApprovalMode inside drawer
    await wrapper.get('[data-testid="wc-subagents-toggle"]').trigger('click')
    expect(wrapper.get('[data-testid="wc-sub-approval-sub-real-1"]').text()).toContain('审批受控')

    // Attempts status 'succeeded' is localized cleanly to '成功'
    await wrapper.get('[data-testid="agent-open-attempts"]').trigger('click')
    expect(wrapper.get('[data-testid="inspector-attempt-att-fb"]').text()).toContain('成功')
    expect(wrapper.get('[data-testid="inspector-attempt-att-fb"]').text()).not.toContain('succeeded')

    // Draft mode does NOT treat foreign approvals as in-flight approvals on modal
    await wrapper.get('[data-testid="agent-new-session"]').trigger('click')
    await wrapper.get('[data-testid="agent-approval-mode-switch"]').trigger('click')
    expect(wrapper.get('[data-testid="agent-full-access-confirm"]').text()).not.toContain('当前已经在途挂起的审批仍保留')
    await wrapper.get('[data-testid="agent-full-access-cancel"]').trigger('click')

    // Subagent approval (parentSessionId = 'ws-main') DOES attribute cleanly to ws-main strip & sidebar
    await wrapper.setProps({
      approvals: [
        {
          id: 'apr-sub-1',
          toolId: 'bash',
          summary: '子代理待审批调用',
          session: 'session:sub-real-1',
          sessionId: 'sub-real-1',
          parentSessionId: 'ws-main',
          expiresAt: '2030-01-01T00:00:00Z',
          policyVersion: 1,
        },
      ],
    })
    await wrapper.get('[data-testid="agent-thread-item-ws-main"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="agent-approval-strip"]').text()).toContain('子代理待审批调用')
    expect(wrapper.get('[data-testid="agent-thread-item-ws-main"]').text()).toContain('待确认 · 免审批')
  })
})
