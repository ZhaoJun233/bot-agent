import { describe, expect, it, vi } from 'vitest'
import {
  deriveSessionTitleFromText,
  useAgentSessionStore,
} from '../../src/features/agent-chat/use-agent-session-store'
import type {
  ZbaAgentActionResult,
  ZbaAgentAttemptPage,
  ZbaAgentInputListResponse,
  ZbaAgentRolloutPage,
  ZbaAgentSearchResponse,
  ZbaAgentSessionPage,
  ZbaAgentSessionSummary,
  ZbaApprovalDecisionResult,
  ZbaApprovalSummary,
  ZbaClient,
  ZbaExecutionNodeListResponse,
  ZbaSubagentListResponse,
} from '../../src/api/zba'
import { EventScheduler } from '../../src/shared/sync/event-scheduler'

function makeSession(overrides: Partial<ZbaAgentSessionSummary> = {}): ZbaAgentSessionSummary {
  return {
    sessionId: 'ws-001',
    scopeKind: 'workspace_owner',
    scopeKey: 'workspace:owner',
    title: '排查构建状态',
    status: 'active',
    isCurrent: true,
    activeRunId: null,
    headSeq: 2,
    compactionEpoch: 0,
    rolloutBytes: 256,
    softLimitWarning: false,
    targetId: 'local.container',
    updatedAt: '2026-12-05T10:00:00Z',
    ...overrides,
  }
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (err: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

function makeMockClient() {
  const listAgentSessions = vi.fn(async (): Promise<ZbaAgentSessionPage> => ({
    items: [makeSession()],
    workspaceTotalBytes: 256,
    softLimitWarning: false,
  }))
  const createAgentSession = vi.fn(async (req: { title?: string | null; targetId?: string | null; cwd?: string | null }) =>
    makeSession({
      sessionId: 'ws-new',
      title: req.title ?? '新会话',
      targetId: req.targetId ?? 'local.container',
    })
  )
  const promptAgentSession = vi.fn(async (): Promise<ZbaAgentActionResult> => ({
    accepted: true,
    replayed: false,
    reasonCode: 'ok',
    sessionId: 'ws-new',
    runId: 'run-new',
  }))
  const enqueueAgentInput = vi.fn(async (): Promise<ZbaAgentActionResult> => ({
    accepted: true,
    replayed: false,
    reasonCode: 'ok',
    sessionId: 'ws-001',
    inputId: 'in-2',
  }))
  const readAgentRollout = vi.fn(async (sessionId: string): Promise<ZbaAgentRolloutPage> => ({
    sessionId,
    headSeq: 1,
    compactionEpoch: 0,
    items: [
      {
        entryId: `e-${sessionId}`,
        seq: 1,
        kind: 'user_input',
        role: 'user',
        runId: 'r-1',
        contentText: `content-${sessionId}`,
        payloadJson: '{}',
        contentBytes: 12,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: sessionId,
        createdAt: '2026-12-05T10:00:00Z',
      },
    ],
  }))
  const listAgentInputs = vi.fn(async (sessionId: string): Promise<ZbaAgentInputListResponse> => ({
    sessionId,
    items: [
      {
        inputId: 'in-1',
        sessionId,
        kind: 'followup',
        state: 'pending',
        sortOrder: 0,
        text: '后续核对',
        sourceKind: 'web',
        createdAt: '2026-12-05T10:00:00Z',
        updatedAt: '2026-12-05T10:00:00Z',
      },
    ],
  }))
  const updateAgentInput = vi.fn(async (sessionId: string): Promise<ZbaAgentInputListResponse> => ({
    sessionId,
    items: [
      {
        inputId: 'in-1',
        sessionId,
        kind: 'steer',
        state: 'pending',
        sortOrder: 0,
        text: '已升级为 Steer',
        sourceKind: 'web',
        createdAt: '2026-12-05T10:00:00Z',
        updatedAt: '2026-12-05T10:00:01Z',
      },
    ],
  }))
  const reorderAgentInputs = vi.fn(async (sessionId: string): Promise<ZbaAgentInputListResponse> => ({
    sessionId,
    items: [],
  }))
  const deleteAgentInput = vi.fn(async (sessionId: string): Promise<ZbaAgentInputListResponse> => ({
    sessionId,
    items: [],
  }))
  const listAgentSubagents = vi.fn(async (sessionId: string): Promise<ZbaSubagentListResponse> => ({
    parentSessionId: sessionId,
    items: [],
  }))
  const listAgentAttempts = vi.fn(async (sessionId: string): Promise<ZbaAgentAttemptPage> => ({
    sessionId,
    items: [
      {
        attemptId: 'att-1',
        runId: 'r-1',
        stepIndex: 1,
        attemptIndex: 1,
        protocolMode: 'native_tools',
        fallbackReason: '',
        providerId: 'primary',
        modelId: 'synthetic-model',
        status: 'succeeded',
        promptTokens: 120,
        completionTokens: 45,
        durationMs: 310,
        errorCode: '',
        safeErrorSummary: '',
        createdAt: '2026-12-05T10:00:00Z',
      },
    ],
  }))
  const searchAgentSessions = vi.fn(async (req: { query: string }): Promise<ZbaAgentSearchResponse> => ({
    query: req.query,
    hits: [
      {
        sessionId: 'ws-001',
        sourceSessionId: 'ws-001',
        entryId: 'e-ws-001',
        seq: 1,
        kind: 'user_input',
        snippet: '排查构建',
        startOffset: 0,
        totalChars: 12,
        createdAt: '2026-12-05T10:00:00Z',
      },
    ],
  }))
  const listExecutionNodes = vi.fn(async (): Promise<ZbaExecutionNodeListResponse> => ({
    enabled: true,
    serverPinSha256: 'pin-sha256',
    items: [
      {
        nodeId: 'node-1',
        targetId: 'node:node-1',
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
  }))
  const listApprovals = vi.fn(async (): Promise<ZbaApprovalSummary[]> => ([
    {
      id: 'apr-1',
      toolId: 'shell',
      summary: '运行类型检查',
      session: 'ws-001',
      sessionId: 'ws-001',
      expiresAt: '2026-12-05T10:05:00Z',
      policyVersion: 1,
    },
  ]))
  const decideApproval = vi.fn(async (): Promise<ZbaApprovalDecisionResult> => ({
    ok: true,
    decision: 'approved',
    reasonCode: 'ok',
  }))

  const client = {
    listAgentSessions,
    createAgentSession,
    promptAgentSession,
    enqueueAgentInput,
    readAgentRollout,
    listAgentInputs,
    updateAgentInput,
    reorderAgentInputs,
    deleteAgentInput,
    listAgentSubagents,
    listAgentAttempts,
    searchAgentSessions,
    listExecutionNodes,
    listApprovals,
    decideApproval,
    listEvents: vi.fn(),
  } as unknown as ZbaClient

  return {
    client,
    listAgentSessions,
    createAgentSession,
    promptAgentSession,
    readAgentRollout,
    listAgentInputs,
    updateAgentInput,
    reorderAgentInputs,
    deleteAgentInput,
    listAgentSubagents,
    listAgentAttempts,
    searchAgentSessions,
    listExecutionNodes,
    listApprovals,
    decideApproval,
  }
}

describe('useAgentSessionStore deep module', () => {
  it('never fetches workspace:owner private sessions in read-only mode, while allowing read-scope execution targets', async () => {
    const mock = makeMockClient()
    let writable = false
    const store = useAgentSessionStore({
      getClient: () => mock.client,
      canWrite: () => writable,
    })

    await store.refresh()
    await store.selectSession('ws-001')
    await store.searchRollout('secret')
    await store.loadAttempts()
    await store.loadApprovals()
    await store.submitInput('should not send')

    expect(mock.listAgentSessions).not.toHaveBeenCalled()
    expect(mock.readAgentRollout).not.toHaveBeenCalled()
    expect(mock.searchAgentSessions).not.toHaveBeenCalled()
    expect(mock.listAgentAttempts).not.toHaveBeenCalled()
    expect(mock.listApprovals).not.toHaveBeenCalled()
    expect(mock.promptAgentSession).not.toHaveBeenCalled()

    await store.loadExecutionTargets()
    expect(mock.listExecutionNodes).toHaveBeenCalledTimes(1)
    expect(store.executionTargets.value.map((t) => t.targetId)).toEqual([
      'local.container',
      'node:node-1',
    ])

    writable = true
    await store.refresh()
    expect(mock.listAgentSessions).toHaveBeenCalledTimes(1)
    expect(store.selectedSessionId.value).toBe('ws-001')
  })

  it('supports G2 draft new session mode (auto-create + prompt) and keeps draft mode on background refresh', async () => {
    const mock = makeMockClient()
    const store = useAgentSessionStore({
      getClient: () => mock.client,
      canWrite: () => true,
    })

    expect(deriveSessionTitleFromText('第一行总结目标\n第二行补充细节')).toBe('第一行总结目标')

    store.enterDraftSession()
    expect(store.isDraftMode.value).toBe(true)
    expect(store.selectedSession.value).toBeNull()

    store.draftConfig.targetId = 'node:node-1'
    store.draftConfig.cwd = '/srv/project'
    await store.refresh()
    expect(store.isDraftMode.value).toBe(true)
    expect(store.selectedSessionId.value).toBeNull()

    mock.listAgentSessions.mockResolvedValue({
      items: [makeSession({ sessionId: 'ws-new', title: '检查构建状态与类型校验', targetId: 'node:node-1' })],
      workspaceTotalBytes: 512,
      softLimitWarning: false,
    })

    await expect(store.submitInput('检查构建状态与类型校验')).resolves.toBe(true)
    expect(mock.createAgentSession).toHaveBeenCalledWith({
      title: '检查构建状态与类型校验',
      targetId: 'node:node-1',
      cwd: '/srv/project',
    })
    expect(mock.promptAgentSession).toHaveBeenCalledWith('ws-new', '检查构建状态与类型校验')
    expect(store.isDraftMode.value).toBe(false)
    expect(store.selectedSessionId.value).toBe('ws-new')
  })

  it('prevents cross-talk across rapid session switches and wipes in-flight loads on clearSensitiveState()', async () => {
    const mock = makeMockClient()
    const slowA = deferred<ZbaAgentRolloutPage>()
    const slowB = deferred<ZbaAgentRolloutPage>()
    mock.readAgentRollout.mockImplementation((sessionId: string) => {
      if (sessionId === 'ws-A') return slowA.promise
      return slowB.promise
    })

    const store = useAgentSessionStore({
      getClient: () => mock.client,
      canWrite: () => true,
    })

    const selectA = store.selectSession('ws-A')
    const selectB = store.selectSession('ws-B')

    slowB.resolve({
      sessionId: 'ws-B',
      headSeq: 2,
      compactionEpoch: 0,
      items: [
        {
          entryId: 'e-B',
          seq: 2,
          kind: 'user_input',
          role: 'user',
          runId: 'r-B',
          contentText: 'from-B',
          payloadJson: '{}',
          contentBytes: 6,
          truncated: false,
          compactionEpoch: 0,
          sourceSessionId: 'ws-B',
          createdAt: '2026-12-05T10:00:00Z',
        },
      ],
    })
    await selectB

    // Late response for session A must be ignored
    slowA.resolve({
      sessionId: 'ws-A',
      headSeq: 1,
      compactionEpoch: 0,
      items: [
        {
          entryId: 'e-A',
          seq: 1,
          kind: 'user_input',
          role: 'user',
          runId: 'r-A',
          contentText: 'from-A-stale',
          payloadJson: '{}',
          contentBytes: 12,
          truncated: false,
          compactionEpoch: 0,
          sourceSessionId: 'ws-A',
          createdAt: '2026-12-05T10:00:00Z',
        },
      ],
    })
    await selectA

    expect(store.selectedSessionId.value).toBe('ws-B')
    expect(store.rolloutEntries.value.map((e) => e.contentText)).toEqual(['from-B'])

    // In-flight load cancelled by clearSensitiveState (lock / downgrade)
    const slowAfterLock = deferred<ZbaAgentRolloutPage>()
    mock.readAgentRollout.mockReturnValueOnce(slowAfterLock.promise)
    const selectLocked = store.selectSession('ws-C')
    store.clearSensitiveState()
    slowAfterLock.resolve({
      sessionId: 'ws-C',
      headSeq: 1,
      compactionEpoch: 0,
      items: [
        {
          entryId: 'e-C',
          seq: 1,
          kind: 'user_input',
          role: 'user',
          runId: 'r-C',
          contentText: 'secret-after-lock',
          payloadJson: '{}',
          contentBytes: 17,
          truncated: false,
          compactionEpoch: 0,
          sourceSessionId: 'ws-C',
          createdAt: '2026-12-05T10:00:00Z',
        },
      ],
    })
    await selectLocked

    expect(store.selectedSessionId.value).toBeNull()
    expect(store.sessions.value).toEqual([])
    expect(store.rolloutEntries.value).toEqual([])
    expect(store.pendingInputs.value).toEqual([])
    expect(store.attempts.value).toEqual([])
    expect(store.pendingApprovals.value).toEqual([])
  })

  it('handles queue mutations, scoped search, attempts, approvals, and scheduler events', async () => {
    const mock = makeMockClient()
    let writable = true
    const scheduler = new EventScheduler(mock.client, { intervalMs: 60_000 })
    const store = useAgentSessionStore({
      getClient: () => mock.client,
      canWrite: () => writable,
      acquireEvents: () => ({ scheduler, release: () => scheduler.stop() }),
    })

    await store.refresh()
    expect(store.pendingInputs.value).toHaveLength(1)

    await store.promoteQueueItem('in-1')
    expect(mock.updateAgentInput).toHaveBeenCalledWith('ws-001', 'in-1', { promoteToSteer: true })
    expect(store.pendingInputs.value[0]?.kind).toBe('steer')

    await store.reorderQueue(['in-1'])
    expect(mock.reorderAgentInputs).toHaveBeenCalledWith('ws-001', ['in-1'])

    await store.deleteQueueItem('in-1')
    expect(mock.deleteAgentInput).toHaveBeenCalledWith('ws-001', 'in-1')

    await store.searchRollout('排查')
    expect(mock.searchAgentSessions).toHaveBeenCalledWith({
      query: '排查',
      scopeKind: 'workspace_owner',
      limit: 50,
    })
    expect(store.searchState.hits).toHaveLength(1)

    await store.loadAttempts(20)
    expect(mock.listAgentAttempts).toHaveBeenCalledWith('ws-001', 20)
    expect(store.attempts.value).toHaveLength(1)

    await store.loadApprovals()
    expect(store.sessionApprovals.value).toHaveLength(1)
    await expect(store.decideApproval('apr-1', true)).resolves.toBe(true)
    expect(mock.decideApproval).toHaveBeenCalledWith('apr-1', true)

    // Scheduler integration: readonly must ignore agent.* events while fetching execution.node.*
    ;(mock.client.listEvents as ReturnType<typeof vi.fn>)
      .mockResolvedValueOnce({
        items: [{ sequence: 1, type: 'agent.run.finished', at: '2026-12-05T10:01:00Z' }],
        nextSequence: 1,
        resyncRequired: false,
        generatedAt: '2026-12-05T10:01:00Z',
      })
      .mockResolvedValueOnce({
        items: [
          { sequence: 2, type: 'agent.run.started', at: '2026-12-05T10:02:00Z' },
          { sequence: 3, type: 'execution.node.updated', at: '2026-12-05T10:02:01Z' },
        ],
        nextSequence: 3,
        resyncRequired: false,
        generatedAt: '2026-12-05T10:02:01Z',
      })

    const disconnect = store.connectEvents()
    await scheduler.pollOnce()
    const sessionsCallsWhenWritable = mock.listAgentSessions.mock.calls.length

    writable = false
    store.clearSensitiveState()
    await scheduler.pollOnce()
    expect(mock.listAgentSessions.mock.calls.length).toBe(sessionsCallsWhenWritable)
    expect(mock.listExecutionNodes).toHaveBeenCalled()

    disconnect()
  })
})
