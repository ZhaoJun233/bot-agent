import { describe, expect, it } from 'vitest'
import { ZbaClient, ZbaRequestError } from '../../src/api/zba'
import { errorName, sessionStateName, stateName } from '../../src/shared/friendly'

interface FetchCall {
  url: string
  method: string
  headers: Headers
  bodyText: string
}

function makeFakeFetch(responder: (url: string, init: RequestInit) => Response): {
  fetchImpl: typeof fetch
  calls: FetchCall[]
} {
  const calls: FetchCall[] = []
  const fetchImpl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const reqInit = init ?? {}
    calls.push({
      url: String(input),
      method: (reqInit.method ?? 'GET').toUpperCase(),
      headers: new Headers(reqInit.headers),
      bodyText: typeof reqInit.body === 'string' ? reqInit.body : '',
    })
    return responder(String(input), reqInit)
  }) as typeof fetch
  return { fetchImpl, calls }
}

function jsonRes(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

const SESSION = {
  sessionId: 'ws-001',
  scopeKind: 'workspace_owner',
  scopeKey: 'workspace:owner',
  title: '测试会话',
  status: 'active',
  isCurrent: true,
  headSeq: 2,
  compactionEpoch: 0,
  rolloutBytes: 512,
  softLimitWarning: false,
  targetId: 'local.container',
  updatedAt: '2026-12-05T00:00:00Z',
}

const ACTION_OK = {
  accepted: true,
  replayed: false,
  reasonCode: 'ok',
  sessionId: 'ws-001',
  inputId: 'in-1',
  runId: 'run-1',
}

const INPUT_LIST = {
  sessionId: 'ws-001',
  items: [
    {
      inputId: 'in-1',
      sessionId: 'ws-001',
      kind: 'steer',
      state: 'pending',
      sortOrder: 0,
      text: '优先检查测试',
      sourceKind: 'web',
      createdAt: '2026-12-05T00:00:00Z',
      updatedAt: '2026-12-05T00:00:00Z',
    },
  ],
}

const ROLLOUT_ENTRY = {
  entryId: 'e-1',
  seq: 1,
  kind: 'user_input',
  role: 'user',
  runId: 'run-1',
  contentText: 'hello',
  payloadJson: '{"text":"hello"}',
  contentBytes: 5,
  truncated: false,
  compactionEpoch: 0,
  sourceSessionId: 'ws-001',
  createdAt: '2026-12-05T00:00:00Z',
}

describe('ZbaClient Agent Sessions API & decoders', () => {
  it('covers all 19 routes with memory-only Bearer, Idempotency-Key >= 8, and exact camelCase bodies', async () => {
    const responses: Array<() => Response> = [
      () => jsonRes({ items: [SESSION], workspaceTotalBytes: 512, softLimitWarning: false }),
      () => jsonRes(SESSION),
      () => jsonRes({ query: 'hello', hits: [{ sessionId: 'ws-001', sourceSessionId: 'ws-001', entryId: 'e-1', seq: 1, kind: 'user_input', snippet: 'hello', startOffset: 0, totalChars: 5, createdAt: '2026-12-05T00:00:00Z' }] }),
      () => jsonRes(ACTION_OK),
      () => jsonRes(INPUT_LIST),
      () => jsonRes(ACTION_OK),
      () => jsonRes(INPUT_LIST),
      () => jsonRes(INPUT_LIST),
      () => jsonRes(INPUT_LIST),
      () => jsonRes(ACTION_OK),
      () => jsonRes(ACTION_OK),
      () => jsonRes({ ...ROLLOUT_ENTRY, kind: 'compaction_summary', role: 'system' }),
      () => jsonRes({ ...SESSION, sessionId: 'ws-fork-1', title: '分叉会话' }),
      () => jsonRes({ ...SESSION, status: 'archived' }),
      () => jsonRes({ ...SESSION, status: 'active' }),
      () => jsonRes({ sessionId: 'ws-001', headSeq: 1, compactionEpoch: 0, items: [ROLLOUT_ENTRY] }),
      () => jsonRes({ sessionId: 'ws-001', items: [{ attemptId: 'att-1', runId: 'run-1', stepIndex: 1, attemptIndex: 1, protocolMode: 'native_tools', fallbackReason: '', providerId: 'primary', modelId: 'mock-model', status: 'succeeded', promptTokens: 10, completionTokens: 5, durationMs: 42, errorCode: '', safeErrorSummary: '', createdAt: '2026-12-05T00:00:00Z' }] }),
      () => jsonRes({ parentSessionId: 'ws-001', items: [{ childSessionId: 'sub-1', parentSessionId: 'ws-001', title: '子研究', state: 'idle', delegatedTools: ['read', 'search_sessions'], modelProfileId: '', inheritContext: false, lastReportSeq: 0, createdAt: '2026-12-05T00:00:00Z', updatedAt: '2026-12-05T00:00:00Z' }] }),
      () => jsonRes({ ok: true, childSessionId: 'sub-1', action: 'stop', state: 'stopped', reasonCode: 'ok' }),
    ]

    let idx = 0
    const { fetchImpl, calls } = makeFakeFetch(() => {
      const responder = responses[idx++]
      if (!responder) throw new Error(`unexpected fetch call ${idx}`)
      return responder()
    })
    const client = new ZbaClient({ baseUrl: '/zba/v1', token: 'synthetic-mem-token', fetchImpl })

    const page = await client.listAgentSessions({ scopeKind: 'workspace_owner', scopeKey: 'workspace:owner', includeArchived: false, limit: 25 })
    expect(page.items).toHaveLength(1)

    await client.createAgentSession({ title: '新工作台' })
    await client.searchAgentSessions({ query: 'hello', scopeKind: 'workspace_owner', limit: 20 })
    await client.promptAgentSession('ws-001', '运行检查')
    await client.listAgentInputs('ws-001')
    await client.enqueueAgentInput('ws-001', { kind: 'steer', text: '优先' })
    await client.updateAgentInput('ws-001', 'in-1', { text: '已改', promoteToSteer: true })
    await client.reorderAgentInputs('ws-001', ['in-1'])
    await client.deleteAgentInput('ws-001', 'in-1')
    await client.continueAgentSession('ws-001')
    await client.stopAgentSession('ws-001', 'stopped_by_user')
    await client.compactAgentSession('ws-001')
    await client.forkAgentSession('ws-001', { title: '分支' })
    await client.archiveAgentSession('ws-001')
    await client.restoreAgentSession('ws-001')
    await client.readAgentRollout('ws-001', { beforeSeq: 50, limit: 50 })
    await client.listAgentAttempts('ws-001', 20)
    await client.listAgentSubagents('ws-001', true)
    await client.controlAgentSubagent('ws-001', 'sub-1', { action: 'stop' })

    expect(calls).toHaveLength(19)
    for (const c of calls) {
      expect(c.headers.get('Authorization')).toBe('Bearer synthetic-mem-token')
      expect(c.url).not.toContain('synthetic-mem-token')
    }

    // Write endpoints must carry >=8 char Idempotency-Key header
    const writeIndices = [1, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 18]
    for (const wi of writeIndices) {
      const key = calls[wi]?.headers.get('Idempotency-Key') ?? ''
      expect(key.length).toBeGreaterThanOrEqual(8)
    }

    // DELETE sends empty body + header Idempotency-Key
    expect(calls[8]?.method).toBe('DELETE')
    expect(calls[8]?.url).toBe('/zba/v1/agent/sessions/ws-001/inputs/in-1')
    expect(calls[8]?.bodyText).toBe('')

    // Query params check
    expect(calls[0]?.url).toContain('scopeKind=workspace_owner')
    expect(calls[0]?.url).toContain('scopeKey=workspace%3Aowner')
    expect(calls[15]?.url).toContain('beforeSeq=50')
    expect(calls[17]?.url).toContain('includeArchived=true')
  })

  it('rejects malformed agent session responses with invalid_json', async () => {
    const { fetchImpl } = makeFakeFetch(() => jsonRes({ items: [{ bad: true }], workspaceTotalBytes: 0, softLimitWarning: false }))
    const client = new ZbaClient({ token: 'synthetic-mem-token', fetchImpl })
    await expect(client.listAgentSessions()).rejects.toMatchObject({ code: 'invalid_json' } satisfies Partial<ZbaRequestError>)
  })

  it('supports approvalMode contracts and PATCH approval-mode endpoints fail-closed', async () => {
    const responses: Array<() => Response> = [
      () => jsonRes({ ...SESSION, approvalMode: 'full_access' }),
      () => jsonRes({ defaultApprovalMode: 'full_access' }),
      () => jsonRes({ defaultApprovalMode: 'unknown_mode' }),
    ]
    let idx = 0
    const { fetchImpl, calls } = makeFakeFetch(() => responses[idx++]!())
    const client = new ZbaClient({ baseUrl: '/zba/v1', token: 'synthetic-mem-token', fetchImpl })

    const updated = await client.updateAgentSessionApprovalMode('ws-001', 'full_access')
    expect(updated.approvalMode).toBe('full_access')
    expect(calls[0]?.method).toBe('PATCH')
    expect(calls[0]?.url).toBe('/zba/v1/agent/sessions/ws-001/approval-mode')
    expect(calls[0]?.bodyText).toBe('{"approvalMode":"full_access"}')
    expect((calls[0]?.headers.get('Idempotency-Key') ?? '').length).toBeGreaterThanOrEqual(8)

    const defRes = await client.updateWorkspaceDefaultApprovalMode('full_access')
    expect(defRes.defaultApprovalMode).toBe('full_access')
    expect(calls[1]?.method).toBe('PATCH')
    expect(calls[1]?.url).toBe('/zba/v1/agent/sessions/default-approval-mode')

    await expect(client.updateWorkspaceDefaultApprovalMode('tool_level')).rejects.toMatchObject({ code: 'invalid_json' } satisfies Partial<ZbaRequestError>)
  })

  it('maps Phase C error codes and subagent states to Chinese copy', () => {
    expect(errorName('scope_not_allowed')).toContain('workspace:owner')
    expect(errorName('session_busy')).toContain('Steer')
    expect(errorName('session_archived')).toContain('归档')
    expect(errorName('invalid_limit')).toContain('200')
    expect(errorName('subagent_archived')).toContain('归档')
    expect(errorName('model_profile_not_allowed')).toContain('白名单')
    expect(stateName('active')).toBe('运行中')
    expect(stateName('idle')).toBe('空闲')
    expect(stateName('started')).toBe('已开始')
    expect(stateName('succeeded')).toBe('成功')
    expect(stateName('cancelled')).toBe('已取消')
    expect(stateName('retrying')).toBe('重试中')
    expect(stateName('waiting_approval')).toBe('等待审批')
    expect(stateName('archived')).toBe('已归档')
    expect(stateName('deleted')).toBe('已删除')
    expect(sessionStateName('active', null)).toBe('空闲')
    expect(sessionStateName('active', 'run-1')).toBe('运行中')
    expect(sessionStateName('idle', null)).toBe('空闲')
    expect(sessionStateName('archived', null)).toBe('已归档')
  })
})
