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

  it('prevents reload() overlap from deadlocking saving=true or loading=true or clobbering savedMode across both race orders', async () => {
    let resolveSave!: (value: { defaultApprovalMode: 'tool_level' | 'full_access' }) => void
    let resolveStaleReload!: (value: { items: []; workspaceTotalBytes: number; softLimitWarning: false; defaultApprovalMode: 'tool_level' }) => void
    let listCalls = 0
    const client = makeClient({
      listAgentSessions: vi.fn(() => {
        listCalls += 1
        if (listCalls === 1) {
          return Promise.resolve({
            items: [],
            workspaceTotalBytes: 0,
            softLimitWarning: false,
            defaultApprovalMode: 'tool_level',
          })
        }
        return new Promise((resolve) => {
          resolveStaleReload = resolve
        })
      }),
      updateWorkspaceDefaultApprovalMode: vi.fn(
        () => new Promise<{ defaultApprovalMode: 'tool_level' | 'full_access' }>((resolve) => {
          resolveSave = resolve
        })
      ),
    })

    const wrapper = mount(WorkspaceApprovalDefaultCard, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Case (a): reload() called while save() is already in flight returns immediately without locking saving
    await wrapper.get('[data-testid="wad-option-full-access"] input[type="radio"]').setValue(true)
    await wrapper.get('[data-testid="wad-full-access-ack"]').setValue(true)
    await wrapper.get('[data-testid="wad-save"]').trigger('click')
    await (wrapper.vm as { reload: () => Promise<void> }).reload()
    expect(listCalls).toBe(1)

    resolveSave({ defaultApprovalMode: 'full_access' })
    await flushPromises()
    expect(wrapper.get('[data-testid="wad-status-badge"]').text()).toContain('完全权限 · 免审批')

    // Return saved baseline to tool_level before Case (b)
    await wrapper.get('[data-testid="wad-option-tool-level"] input[type="radio"]').setValue(true)
    await wrapper.get('[data-testid="wad-save"]').trigger('click')
    resolveSave({ defaultApprovalMode: 'tool_level' })
    await flushPromises()
    expect(wrapper.get('[data-testid="wad-status-badge"]').text()).toContain('审批受控')

    // Case (b): reload() started BEFORE save(), then save() commits full_access, then stale reload() finishes later with tool_level
    await wrapper.get('[data-testid="wad-option-full-access"] input[type="radio"]').setValue(true)
    await wrapper.get('[data-testid="wad-full-access-ack"]').setValue(true)
    const staleReloadPromise = (wrapper.vm as { reload: () => Promise<void> }).reload()
    expect(listCalls).toBe(2)

    await wrapper.get('[data-testid="wad-save"]').trigger('click')
    resolveSave({ defaultApprovalMode: 'full_access' })
    await flushPromises()

    resolveStaleReload({ items: [], workspaceTotalBytes: 0, softLimitWarning: false, defaultApprovalMode: 'tool_level' })
    await staleReloadPromise
    await flushPromises()

    expect(wrapper.get('[data-testid="wad-status-badge"]').text()).toContain('完全权限 · 免审批')
    const fullRadioEl = wrapper.get('[data-testid="wad-option-full-access"] input[type="radio"]').element as HTMLInputElement
    const controlledRadioEl = wrapper.get('[data-testid="wad-option-tool-level"] input[type="radio"]').element as HTMLInputElement
    const reloadBtnEl = wrapper.get('[data-testid="wad-reload"]').element as HTMLButtonElement
    expect(fullRadioEl.disabled).toBe(false)
    expect(controlledRadioEl.disabled).toBe(false)
    expect(reloadBtnEl.disabled).toBe(false)
  })
})
