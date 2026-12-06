import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import type { ZbaClient, ZbaWakeEndpointSummary } from '../../src/api/zba'
import WakeEndpointsSection from '../../src/features/settings/WakeEndpointsSection.vue'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
})

function makeClient(overrides: Partial<Record<string, unknown>> = {}): ZbaClient {
  let items: ZbaWakeEndpointSummary[] = [
    {
      endpointId: 'wk-1',
      targetSessionId: 'ws-main',
      displayName: 'GitHub 构建唤醒',
      authMode: 'hmac_sha256',
      secretMasked: 'wk_****99',
      enabled: true,
      rateLimitPerMin: 30,
      coalesceWindowMs: 5000,
      maxBufferEvents: 20,
      lastTriggeredAt: '2026-12-05T00:05:00Z',
      droppedEventsTotal: 0,
      createdAt: '2026-12-05T00:00:00Z',
      updatedAt: '2026-12-05T00:00:00Z',
    },
  ]

  return {
    baseUrl: '/zba/v1',
    identityLabel: 'synthetic',
    listEvents: vi.fn(async (after: number) => ({
      items: [],
      nextSequence: after,
      resyncRequired: false,
      generatedAt: '2026-12-05T00:00:00Z',
    })),
    listAgentSessions: vi.fn(async () => ({
      items: [
        {
          sessionId: 'ws-main',
          scopeKind: 'workspace_owner',
          scopeKey: 'workspace:owner',
          title: '主会话',
          status: 'active',
          isCurrent: true,
          activeRunId: null,
          headSeq: 4,
          compactionEpoch: 0,
          rolloutBytes: 120,
          softLimitWarning: false,
          targetId: 'local.container',
          updatedAt: '2026-12-05T00:00:00Z',
        },
      ],
      workspaceTotalBytes: 120,
      softLimitWarning: false,
    })),
    listWakes: vi.fn(async () => ({ items: [...items] })),
    createWake: vi.fn(async (req: {
      targetSessionId: string
      displayName: string
      authMode: 'bearer' | 'hmac_sha256'
      rateLimitPerMin?: number
      coalesceWindowMs?: number
      maxBufferEvents?: number
    }) => {
      const created: ZbaWakeEndpointSummary = {
        endpointId: 'wk-2',
        targetSessionId: req.targetSessionId,
        displayName: req.displayName,
        authMode: req.authMode,
        secretMasked: 'wk_****ab',
        enabled: true,
        rateLimitPerMin: req.rateLimitPerMin ?? 20,
        coalesceWindowMs: req.coalesceWindowMs ?? 5000,
        maxBufferEvents: req.maxBufferEvents ?? 32,
        lastTriggeredAt: null,
        droppedEventsTotal: 0,
        createdAt: '2026-12-05T00:10:00Z',
        updatedAt: '2026-12-05T00:10:00Z',
      }
      items = [created, ...items]
      return { endpoint: created, secret: 'synthetic-create-wake-secret-01' }
    }),
    updateWake: vi.fn(async (endpointId: string, req: Record<string, unknown>) => {
      items = items.map((item) => (
        item.endpointId === endpointId
          ? {
            ...item,
            ...(typeof req.displayName === 'string' ? { displayName: req.displayName } : {}),
            ...(typeof req.enabled === 'boolean' ? { enabled: req.enabled } : {}),
            ...(typeof req.authMode === 'string' ? { authMode: req.authMode as 'bearer' | 'hmac_sha256' } : {}),
          }
          : item
      ))
      return items.find((item) => item.endpointId === endpointId)!
    }),
    rotateWakeSecret: vi.fn(async (endpointId: string) => {
      const target = items.find((item) => item.endpointId === endpointId)!
      return { endpoint: target, secret: 'synthetic-rotated-wake-secret-02' }
    }),
    deleteWake: vi.fn(async (endpointId: string) => {
      items = items.filter((item) => item.endpointId !== endpointId)
      return { deleted: true, endpointId }
    }),
    ...overrides,
  } as unknown as ZbaClient
}

describe('WakeEndpointsSection', () => {
  it('strictly avoids calling GET /zba/v1/wakes in read-only mode and prompts admin unlock', async () => {
    const client = makeClient()
    const wrapper = mount(WakeEndpointsSection, {
      props: { client, canWrite: false, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(client.listWakes).not.toHaveBeenCalled()
    expect(client.listAgentSessions).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="wake-readonly-gate"]').exists()).toBe(true)

    await wrapper.get('[data-testid="wake-unlock-admin"]').trigger('click')
    expect(wrapper.emitted('enable-admin')?.length).toBe(1)
  })

  it('creates wake bound to targetSessionId, shows one-time secret modal, and wipes on close & downgrade', async () => {
    const client = makeClient()
    const wrapper = mount(WakeEndpointsSection, {
      attachTo: document.body,
      props: { client, canWrite: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(client.listWakes).toHaveBeenCalledTimes(1)
    expect(wrapper.get('[data-testid="wake-item-wk-1"]').text()).toContain('GitHub 构建唤醒')

    await wrapper.get('[data-testid="wake-target-session-input"]').setValue('ws-bound-empty')
    await wrapper.get('[data-testid="wake-display-name"]').setValue('定时汇总外部唤醒')
    await wrapper.get('[data-testid="wake-auth-mode"]').setValue('hmac_sha256')
    await wrapper.get('[data-testid="wake-create-form"]').trigger('submit')
    await flushPromises()

    expect(client.createWake).toHaveBeenCalledWith(expect.objectContaining({
      targetSessionId: 'ws-bound-empty',
      displayName: '定时汇总外部唤醒',
      authMode: 'hmac_sha256',
    }))
    expect(wrapper.get('[data-testid="wake-secret-value"]').text()).toBe('synthetic-create-wake-secret-01')

    await wrapper.get('[data-testid="wake-secret-close"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wake-secret-modal"]').exists()).toBe(false)

    // Rotate secret -> shows rotated modal, then downgrade clears immediately
    await wrapper.get('[data-testid="wake-rotate-wk-1"]').trigger('click')
    await wrapper.get('[data-testid="wake-rotate-confirm-wk-1"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wake-secret-value"]').text()).toBe('synthetic-rotated-wake-secret-02')

    await wrapper.setProps({ canWrite: false })
    await flushPromises()
    expect(wrapper.find('[data-testid="wake-secret-modal"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wake-list"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wake-readonly-gate"]').exists()).toBe(true)
  })

  it('supports toggle, edit, and delete endpoint actions', async () => {
    const client = makeClient()
    const wrapper = mount(WakeEndpointsSection, {
      props: { client, canWrite: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="wake-toggle-wk-1"]').trigger('click')
    await flushPromises()
    expect(client.updateWake).toHaveBeenCalledWith('wk-1', { enabled: false })
    expect(wrapper.get('[data-testid="wake-item-wk-1"]').text()).toContain('停用')

    await wrapper.get('[data-testid="wake-edit-wk-1"]').trigger('click')
    await wrapper.get('[data-testid="wake-edit-name-wk-1"]').setValue('已重命名唤醒')
    await wrapper.get('[data-testid="wake-edit-save-wk-1"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="wake-item-wk-1"]').text()).toContain('已重命名唤醒')

    await wrapper.get('[data-testid="wake-delete-wk-1"]').trigger('click')
    await wrapper.get('[data-testid="wake-delete-confirm-wk-1"]').trigger('click')
    await flushPromises()
    expect(client.deleteWake).toHaveBeenCalledWith('wk-1')
    expect(wrapper.find('[data-testid="wake-item-wk-1"]').exists()).toBe(false)
  })
})
