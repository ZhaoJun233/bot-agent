import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import type { Compatibility } from '../../src/api/compat'
import type { ZbaClient, ZbaHealth, ZbaMeta, ZbaStatus } from '../../src/api/zba'
import SettingsHub from '../../src/features/settings/SettingsHub.vue'
import type { SettingsSectionId } from '../../src/shared/router/hash-route'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
})

const COMPAT: Compatibility = {
  checked: true,
  compatible: true,
  writesEnabled: true,
  reasons: [],
  warnings: [],
}

const HEALTH: ZbaHealth = {
  status: 'ok',
  configured: true,
  ready: true,
  contractVersion: 'zba-1.0',
  checkedAt: '2026-12-06T00:00:00Z',
}

const META: ZbaMeta = {
  contractVersion: 'zba-1.0',
  serverVersion: '2.0.0',
  authentication: 'token',
  scopes: ['read', 'admin'],
  sse: false,
  mcpManagement: false,
  dockerManagement: false,
  maxBodyBytes: 1048576,
  instanceId: 'synthetic-instance',
  features: [],
}

const STATUS: ZbaStatus = {
  state: 'healthy',
  ready: true,
  version: '2.0.0',
  startedAt: '2026-12-06T00:00:00Z',
  updatedAt: '2026-12-06T00:00:00Z',
  configurationApplyState: 'applied',
  components: [],
  recentErrors: [],
}

describe('SettingsHub P2-7 & P2-8 regressions', () => {
  it('avoids double listExecutionNodes calls when returning to execution-nodes and exposes draft badges for execution-nodes and personal', async () => {
    const listExecutionNodes = vi.fn(async () => ({
      enabled: true,
      serverPinSha256: 'a'.repeat(64),
      items: [],
    }))

    const client = {
      baseUrl: '/zba/v1',
      listEvents: vi.fn(async (after: number) => ({
        items: [],
        nextSequence: after,
        resyncRequired: false,
        generatedAt: '2026-12-06T00:00:00Z',
      })),
      listExecutionNodes,
      listScheduledJobs: vi.fn(async () => ({ revision: 1, jobs: [] })),
      readWorkspaceIdentity: vi.fn(async () => ({
        enabled: false,
        shareTodos: false,
        shareKnowledge: false,
        sharePreferences: false,
        links: [],
        workspaceCanonicalPersonId: null,
      })),
      listPersonalTodos: vi.fn(async () => ({ revision: 1, items: [] })),
      readWorkspaceMessages: vi.fn(async () => ({ messages: [], lastSequence: 0 })),
      listWakes: vi.fn(async () => ({ items: [] })),
      listAgentSessions: vi.fn(async () => ({
        items: [],
        workspaceTotalBytes: 0,
        softLimitWarning: false,
      })),
    } as unknown as ZbaClient

    const section = ref<SettingsSectionId>('overview')
    const wrapper = mount({
      components: { SettingsHub },
      setup() {
        const onSelect = (next: SettingsSectionId) => {
          section.value = next
        }
        return { section, onSelect, client, HEALTH, META, STATUS, COMPAT }
      },
      template: `
        <SettingsHub
          :client="client"
          mode="admin"
          :health="HEALTH"
          :meta="META"
          :status="STATUS"
          :compatibility="COMPAT"
          :stale="false"
          :error="null"
          :admin-error="null"
          last-success-at="2026-12-06T00:00:00Z"
          :busy="false"
          :admin-pending="false"
          :section="section"
          :active="true"
          @select-section="onSelect"
        />
      `,
    })
    mounted.push(wrapper)
    await flushPromises()

    // P2-7: 1st entry into execution-nodes triggers 1 fetch; switching away and back triggers 1 fetch (total 2, not 3)
    await wrapper.get('[data-testid="nav-execution-nodes"]').trigger('click')
    await flushPromises()
    expect(section.value).toBe('execution-nodes')
    expect(listExecutionNodes).toHaveBeenCalledTimes(1)

    await wrapper.get('[data-testid="en-pair-node-id"]').setValue('edge-draft-1')
    await flushPromises()
    expect(wrapper.get('[data-testid="nav-execution-nodes-draft"]').text()).toBe('1')

    await wrapper.get('[data-testid="nav-personal"]').trigger('click')
    await flushPromises()
    expect(section.value).toBe('personal')
    await wrapper.get('[data-testid="ws-todo-title"]').setValue('个人草稿项')
    await flushPromises()
    expect(wrapper.get('[data-testid="nav-personal-draft"]').text()).toBe('1')

    await wrapper.get('[data-testid="nav-execution-nodes"]').trigger('click')
    await flushPromises()
    expect(section.value).toBe('execution-nodes')
    expect(listExecutionNodes).toHaveBeenCalledTimes(2)
  })
})
