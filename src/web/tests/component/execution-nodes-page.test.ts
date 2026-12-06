import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import {
  ZbaRequestError,
  type ZbaClient,
  type ZbaExecutionNodeListResponse,
  type ZbaExecutionNodeSummary,
} from '../../src/api/zba'
import ExecutionNodesPage from '../../src/features/settings/ExecutionNodesPage.vue'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
})

const PIN = 'a'.repeat(64)

function sampleNodes(): ZbaExecutionNodeSummary[] {
  return [
    {
      nodeId: 'edge-1',
      targetId: 'node.edge-1',
      connected: true,
      targetEpoch: 3,
      apiEnabled: true,
      os: 'linux',
      arch: 'x64',
      shell: '/bin/bash',
      agentHome: '/home/botagent/work',
      activeGrants: 2,
      connectedAt: '2026-12-05T00:00:00Z',
      lastActivity: '2026-12-05T00:10:00Z',
    },
  ]
}

function makeClient(overrides: Partial<Record<string, unknown>> = {}): ZbaClient {
  let currentNodes = sampleNodes()
  return {
    baseUrl: '/zba/v1',
    identityLabel: 'synthetic',
    listEvents: vi.fn(async (after: number) => ({
      items: [],
      nextSequence: after,
      resyncRequired: false,
      generatedAt: '2026-12-05T00:00:00Z',
    })),
    listExecutionNodes: vi.fn(async (): Promise<ZbaExecutionNodeListResponse> => ({
      enabled: true,
      serverPinSha256: PIN,
      items: [...currentNodes],
    })),
    createExecutionNodePairing: vi.fn(async (req: { nodeId: string }) => ({
      pairingId: 'pair-1',
      nodeId: req.nodeId,
      pairingToken: 'synthetic-one-time-pairing-token',
      serverPinSha256: PIN,
      expiresAt: '2026-12-05T01:00:00Z',
    })),
    updateExecutionNode: vi.fn(async (nodeId: string, req: { apiEnabled?: boolean }) => {
      currentNodes = currentNodes.map((n) =>
        n.nodeId === nodeId ? { ...n, apiEnabled: req.apiEnabled ?? n.apiEnabled } : n
      )
      return currentNodes[0]!
    }),
    killExecutionNode: vi.fn(async (nodeId: string) => {
      currentNodes = currentNodes.map((n) =>
        n.nodeId === nodeId ? { ...n, connected: false, activeGrants: 0 } : n
      )
      return { ok: true, killedCount: 1, revokedGrants: 2, nodeId }
    }),
    killAllExecutionNodes: vi.fn(async () => {
      currentNodes = currentNodes.map((n) => ({ ...n, connected: false, activeGrants: 0 }))
      return { ok: true, killedCount: 1, revokedGrants: 2, nodeId: null }
    }),
    ...overrides,
  } as unknown as ZbaClient
}

describe('ExecutionNodesPage', () => {
  it('renders backend-disabled guide cleanly when response.enabled is false', async () => {
    const client = makeClient({
      listExecutionNodes: vi.fn(async () => ({ enabled: false, serverPinSha256: '', items: [] })),
    })
    const wrapper = mount(ExecutionNodesPage, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(wrapper.find('[data-testid="en-disabled-guide"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="en-error"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="en-pair-submit"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="en-kill-all"]').exists()).toBe(false)
  })

  it('allows safe read-only inspection of status and metrics while locking mutations', async () => {
    const client = makeClient()
    const wrapper = mount(ExecutionNodesPage, {
      props: { client, mode: 'read', writesEnabled: false, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(client.listExecutionNodes).toHaveBeenCalledTimes(1)
    expect(wrapper.get('[data-testid="en-node-edge-1"]').text()).toContain('在线')
    expect(wrapper.get('[data-testid="en-node-edge-1"]').text()).toContain('node.edge-1')
    expect((wrapper.get('[data-testid="en-kill-all"]').element as HTMLButtonElement).disabled).toBe(true)
    expect((wrapper.get('[data-testid="en-toggle-api-edge-1"]').element as HTMLButtonElement).disabled).toBe(true)

    await wrapper.get('[data-testid="en-unlock-admin"]').trigger('click')
    expect(wrapper.emitted('enable-admin')?.length).toBe(1)
  })

  it('displays one-time pairing secret in modal and wipes it on close, navigate, or downgrade', async () => {
    const client = makeClient()
    const wrapper = mount(ExecutionNodesPage, {
      attachTo: document.body,
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="en-pair-node-id"]').setValue('edge-2')
    await wrapper.get('[data-testid="en-pair-ttl"]').setValue(900)
    await wrapper.get('form.en-pair-form').trigger('submit')
    await flushPromises()

    expect(client.createExecutionNodePairing).toHaveBeenCalledWith({ nodeId: 'edge-2', ttlSeconds: 900 })
    expect(wrapper.get('[data-testid="en-pairing-token"]').text()).toBe('synthetic-one-time-pairing-token')
    expect(wrapper.get('[data-testid="en-pairing-pin"]').text()).toBe(PIN)

    // Close wipes secret
    await wrapper.get('[data-testid="en-pairing-close"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="en-pairing-modal"]').exists()).toBe(false)

    // Generate again, then downgrade to read -> immediate wipe
    await wrapper.get('[data-testid="en-pair-node-id"]').setValue('edge-3')
    await wrapper.get('form.en-pair-form').trigger('submit')
    await flushPromises()
    expect(wrapper.find('[data-testid="en-pairing-modal"]').exists()).toBe(true)

    await wrapper.setProps({ mode: 'read', writesEnabled: false })
    await flushPromises()
    expect(wrapper.find('[data-testid="en-pairing-modal"]').exists()).toBe(false)
    expect((wrapper.get('[data-testid="en-pair-node-id"]').element as HTMLInputElement).value).toBe('')
  })

  it('supports ApiEnabled toggle, single-node Kill confirm, and KillAll double confirmation', async () => {
    const client = makeClient()
    const wrapper = mount(ExecutionNodesPage, {
      attachTo: document.body,
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="en-toggle-api-edge-1"]').trigger('click')
    await flushPromises()
    expect(client.updateExecutionNode).toHaveBeenCalledWith('edge-1', { apiEnabled: false })
    expect(wrapper.get('[data-testid="en-node-edge-1"]').text()).toContain('API 已停用')

    await wrapper.get('[data-testid="en-kill-edge-1"]').trigger('click')
    expect(client.killExecutionNode).not.toHaveBeenCalled()
    await wrapper.get('[data-testid="en-kill-confirm-edge-1"]').trigger('click')
    await flushPromises()
    expect(client.killExecutionNode).toHaveBeenCalledWith('edge-1', 'panel_operator_kill')

    // Global KillAll requires modal + ack checkbox
    await wrapper.get('[data-testid="en-kill-all"]').trigger('click')
    await flushPromises()
    const confirmBtn = wrapper.get('[data-testid="en-kill-all-confirm"]').element as HTMLButtonElement
    expect(confirmBtn.disabled).toBe(true)
    expect(client.killAllExecutionNodes).not.toHaveBeenCalled()

    await wrapper.get('[data-testid="en-kill-all-ack"]').setValue(true)
    await wrapper.get('[data-testid="en-kill-all-confirm"]').trigger('click')
    await flushPromises()
    expect(client.killAllExecutionNodes).toHaveBeenCalledWith('panel_operator_kill_all')
    expect(wrapper.find('[data-testid="en-kill-all-modal"]').exists()).toBe(false)
  })

  it('does not emit auth-expired on non-forbidden 403 error, only on 401/forbidden', async () => {
    const client = makeClient({
      killExecutionNode: vi.fn(async () => {
        throw new ZbaRequestError(403, 'scope_not_allowed', '禁止越权')
      }),
    })
    const wrapper = mount(ExecutionNodesPage, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="en-kill-edge-1"]').trigger('click')
    await wrapper.get('[data-testid="en-kill-confirm-edge-1"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="en-error"]').exists()).toBe(true)
    expect(wrapper.emitted('auth-expired')).toBeUndefined()
  })
})
