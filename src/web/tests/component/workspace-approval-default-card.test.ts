import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ZbaRequestError, type ZbaClient } from '../../src/api/zba'
import WorkspaceApprovalDefaultCard from '../../src/features/configuration/WorkspaceApprovalDefaultCard.vue'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
})

function makeClient(overrides: Partial<Record<string, unknown>> = {}): ZbaClient {
  let storedDefault: 'tool_level' | 'full_access' = 'tool_level'
  return {
    baseUrl: '/zba/v1',
    identityLabel: 'synthetic',
    listAgentSessions: vi.fn(async () => ({
      items: [],
      workspaceTotalBytes: 0,
      softLimitWarning: false,
      defaultApprovalMode: storedDefault,
    })),
    updateWorkspaceDefaultApprovalMode: vi.fn(async (mode: 'tool_level' | 'full_access') => {
      storedDefault = mode
      return { defaultApprovalMode: storedDefault }
    }),
    ...overrides,
  } as unknown as ZbaClient
}

describe('WorkspaceApprovalDefaultCard (Q6)', () => {
  it('stays fail-closed in read-only mode without calling /agent/sessions', async () => {
    const client = makeClient()
    const wrapper = mount(WorkspaceApprovalDefaultCard, {
      props: { client, mode: 'read', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(client.listAgentSessions).not.toHaveBeenCalled()
    expect(wrapper.find('[data-testid="wad-readonly"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="wad-save"]').exists()).toBe(false)

    await wrapper.get('[data-testid="wad-enable-admin"]').trigger('click')
    expect(wrapper.emitted('enable-admin')).toHaveLength(1)
  })

  it('requires explicit risk acknowledgment for full_access and reverts to tool_level without checkbox', async () => {
    const client = makeClient()
    const wrapper = mount(WorkspaceApprovalDefaultCard, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(client.listAgentSessions).toHaveBeenCalledTimes(1)
    expect(wrapper.get('[data-testid="wad-status-badge"]').text()).toContain('审批受控')

    const fullRadio = wrapper.get('[data-testid="wad-option-full-access"] input[type="radio"]')
    await fullRadio.setValue(true)
    expect(wrapper.find('[data-testid="wad-full-access-ack"]').exists()).toBe(true)
    expect((wrapper.get('[data-testid="wad-save"]').element as HTMLButtonElement).disabled).toBe(true)
    expect(wrapper.vm.hasUnsavedChanges()).toBe(true)

    await wrapper.get('[data-testid="wad-full-access-ack"]').setValue(true)
    expect((wrapper.get('[data-testid="wad-save"]').element as HTMLButtonElement).disabled).toBe(false)

    await wrapper.get('[data-testid="wad-save"]').trigger('click')
    await flushPromises()

    expect(client.updateWorkspaceDefaultApprovalMode).toHaveBeenCalledWith('full_access')
    expect(wrapper.get('[data-testid="wad-status-badge"]').text()).toContain('完全权限 · 免审批')
    expect(wrapper.get('[data-testid="wad-notice"]').text()).toContain('完全权限 · 免审批')
    expect(wrapper.vm.hasUnsavedChanges()).toBe(false)

    // Reverting to tool_level works without needing the high-risk checkbox
    const controlledRadio = wrapper.get('[data-testid="wad-option-tool-level"] input[type="radio"]')
    await controlledRadio.setValue(true)
    expect(wrapper.find('[data-testid="wad-full-access-ack"]').exists()).toBe(false)
    expect((wrapper.get('[data-testid="wad-save"]').element as HTMLButtonElement).disabled).toBe(false)

    await wrapper.get('[data-testid="wad-save"]').trigger('click')
    await flushPromises()

    expect(client.updateWorkspaceDefaultApprovalMode).toHaveBeenLastCalledWith('tool_level')
    expect(wrapper.get('[data-testid="wad-status-badge"]').text()).toContain('审批受控')
  })

  it('emits auth-expired on HTTP 401 and clears draft when downgraded to read-only', async () => {
    const client = makeClient({
      listAgentSessions: vi.fn(async () => {
        throw new ZbaRequestError(401, 'unauthorized', 'expired')
      }),
    })
    const wrapper = mount(WorkspaceApprovalDefaultCard, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    expect(wrapper.emitted('auth-expired')).toHaveLength(1)

    await wrapper.setProps({ mode: 'read' })
    await flushPromises()
    expect(wrapper.find('[data-testid="wad-readonly"]').exists()).toBe(true)
  })
})
