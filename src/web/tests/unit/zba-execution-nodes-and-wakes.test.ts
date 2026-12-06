import { describe, expect, it } from 'vitest'
import {
  WAKE_AUTH_MODES,
  WAKE_HMAC_REPLAY_WINDOW_SECONDS,
  WAKE_TRIGGER_HEADERS,
  ZbaClient,
  ZbaRequestError,
  isExecutionNodeListResponse,
  isWakeAuthMode,
  isWakeListResponse,
} from '../../src/api/zba'
import { errorName } from '../../src/shared/friendly'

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

const NODE_SUMMARY = {
  nodeId: 'node-dev-1',
  targetId: 'node:node-dev-1',
  connected: true,
  targetEpoch: 3,
  apiEnabled: true,
  os: 'linux',
  arch: 'x64',
  shell: '/bin/sh',
  agentHome: '/srv/sandbox',
  activeGrants: 2,
  connectedAt: '2026-12-05T10:00:00Z',
  lastActivity: '2026-12-05T10:05:00Z',
}

const WAKE_SUMMARY = {
  endpointId: 'wake-01',
  targetSessionId: 'ws-001',
  displayName: '夜间巡检唤醒',
  authMode: 'hmac_sha256' as const,
  secretMasked: 'wk_****9a0f',
  enabled: false,
  rateLimitPerMin: 10,
  coalesceWindowMs: 3000,
  maxBufferEvents: 32,
  droppedEventsTotal: 0,
  createdAt: '2026-12-05T10:00:00Z',
  updatedAt: '2026-12-05T10:00:00Z',
}

describe('ZbaClient ExecutionNodes & Wakes API', () => {
  it('routes all 10 endpoints with memory-only Bearer, Idempotency-Key >= 8, and clean DELETE body', async () => {
    localStorage.clear()
    sessionStorage.clear()

    const responses: Array<() => Response> = [
      () => jsonRes({ enabled: true, serverPinSha256: 'pin-sha256-synthetic', items: [NODE_SUMMARY] }),
      () => jsonRes({ pairingId: 'pair-1', nodeId: 'node-dev-1', pairingToken: 'one-time-pair-secret', serverPinSha256: 'pin-sha256-synthetic', expiresAt: '2026-12-05T10:02:00Z' }),
      () => jsonRes({ ...NODE_SUMMARY, apiEnabled: false }),
      () => jsonRes({ ok: true, killedCount: 1, revokedGrants: 2, nodeId: 'node-dev-1' }),
      () => jsonRes({ ok: true, killedCount: 3, revokedGrants: 5 }),
      () => jsonRes({ items: [WAKE_SUMMARY] }),
      () => jsonRes({ endpoint: WAKE_SUMMARY, secret: 'one-time-wake-secret' }),
      () => jsonRes({ ...WAKE_SUMMARY, enabled: true, authMode: 'bearer' }),
      () => jsonRes({ deleted: true, endpointId: 'wake-01' }),
      () => jsonRes({ endpoint: WAKE_SUMMARY, secret: 'one-time-rotated-secret' }),
    ]

    let idx = 0
    const { fetchImpl, calls } = makeFakeFetch(() => {
      const responder = responses[idx++]
      if (!responder) throw new Error(`unexpected call ${idx}`)
      return responder()
    })

    const client = new ZbaClient({ baseUrl: '/zba/v1', token: 'synthetic-mem-token', fetchImpl })

    const nodes = await client.listExecutionNodes()
    expect(nodes.enabled).toBe(true)
    expect(nodes.items).toHaveLength(1)

    const pairing = await client.createExecutionNodePairing({ nodeId: 'node-dev-1', ttlSeconds: 120 })
    expect(pairing.pairingToken).toBe('one-time-pair-secret')

    const patchedNode = await client.updateExecutionNode('node-dev-1', { apiEnabled: false })
    expect(patchedNode.apiEnabled).toBe(false)

    const killedOne = await client.killExecutionNode('node-dev-1', 'manual_kill')
    expect(killedOne.killedCount).toBe(1)

    const killedAll = await client.killAllExecutionNodes('emergency_stop')
    expect(killedAll.nodeId).toBeUndefined()

    const wakes = await client.listWakes('ws-001')
    expect(wakes.items).toHaveLength(1)

    const createdWake = await client.createWake({
      targetSessionId: 'ws-001',
      displayName: '夜间巡检唤醒',
      authMode: 'hmac_sha256',
    })
    expect(createdWake.secret).toBe('one-time-wake-secret')

    const updatedWake = await client.updateWake('wake-01', { enabled: true, authMode: 'bearer' })
    expect(updatedWake.enabled).toBe(true)

    const deletedWake = await client.deleteWake('wake-01')
    expect(deletedWake.deleted).toBe(true)

    const rotatedWake = await client.rotateWakeSecret('wake-01')
    expect(rotatedWake.secret).toBe('one-time-rotated-secret')

    expect(calls).toHaveLength(10)
    for (const c of calls) {
      expect(c.headers.get('Authorization')).toBe('Bearer synthetic-mem-token')
      expect(c.url).not.toContain('synthetic-mem-token')
      expect(c.url).not.toContain('one-time-')
    }

    // Write endpoints (indices 1, 2, 3, 4, 6, 7, 8, 9) must carry >=8 char Idempotency-Key
    for (const wi of [1, 2, 3, 4, 6, 7, 8, 9]) {
      const key = calls[wi]?.headers.get('Idempotency-Key') ?? ''
      expect(key.length).toBeGreaterThanOrEqual(8)
    }

    expect(calls[5]?.url).toBe('/zba/v1/wakes?targetSessionId=ws-001')
    expect(calls[8]?.method).toBe('DELETE')
    expect(calls[8]?.url).toBe('/zba/v1/wakes/wake-01')
    expect(calls[8]?.bodyText).toBe('')

    // One-time secrets & tokens must never touch persistent storage
    expect(localStorage.length).toBe(0)
    expect(sessionStorage.length).toBe(0)
  })

  it('enforces exact Wake AuthMode and HMAC constants and rejects invalid modes or empty secrets', async () => {
    expect(WAKE_AUTH_MODES).toEqual(['bearer', 'hmac_sha256'])
    expect(WAKE_HMAC_REPLAY_WINDOW_SECONDS).toBe(300)
    expect(WAKE_TRIGGER_HEADERS).toEqual({
      eventId: 'X-Wake-Event-Id',
      timestamp: 'X-Wake-Timestamp',
      signature: 'X-Wake-Signature',
      secret: 'X-Wake-Secret',
    })
    expect(isWakeAuthMode('bearer')).toBe(true)
    expect(isWakeAuthMode('hmac_sha256')).toBe(true)
    expect(isWakeAuthMode('basic')).toBe(false)

    // Supports WhenWritingNull omission for optional connectedAt / lastActivity / lastTriggeredAt
    expect(isExecutionNodeListResponse({
      enabled: false,
      serverPinSha256: '',
      items: [{ ...NODE_SUMMARY, connectedAt: undefined, lastActivity: undefined }],
    })).toBe(true)

    expect(isWakeListResponse({
      items: [{ ...WAKE_SUMMARY, authMode: 'hmac_sha256' }],
    })).toBe(true)

    expect(isWakeListResponse({
      items: [{ ...WAKE_SUMMARY, authMode: 'unsupported_mode' }],
    })).toBe(false)

    const { fetchImpl } = makeFakeFetch(() => jsonRes({ endpoint: WAKE_SUMMARY, secret: '' }))
    const client = new ZbaClient({ token: 'synthetic-mem-token', fetchImpl })
    await expect(client.rotateWakeSecret('wake-01')).rejects.toMatchObject({
      code: 'invalid_json',
    } satisfies Partial<ZbaRequestError>)
  })

  it('maps ExecutionNode and Wake backend error codes to Chinese copy', () => {
    expect(errorName('execution_nodes_unavailable')).toContain('远端执行节点')
    expect(errorName('execution_node_not_found')).toContain('不存在')
    expect(errorName('invalid_node_id')).toContain('节点 ID')
    expect(errorName('wakes_unavailable')).toContain('Wake')
    expect(errorName('wake_not_found')).toContain('不存在')
    expect(errorName('invalid_wake_auth_mode')).toContain('hmac_sha256')
    expect(errorName('wake_subagent_forbidden')).toContain('子代理')
    expect(errorName('zba_token_forbidden_on_wake')).toContain('ZBA')
  })
})
