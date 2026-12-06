import { flushPromises, mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import PluginUiFrame from '../../src/features/capabilities/PluginUiFrame.vue'
import type { ZbaClient } from '../../src/api/zba'
import type { ZbaPluginUiSession } from '../../src/api/plugin-ui'

const SHA = 'a'.repeat(64)

function session(overrides: Partial<ZbaPluginUiSession> = {}): ZbaPluginUiSession {
  return {
    sessionId: 'uis-frame-1',
    pluginId: 'preset.feature.stickers',
    version: '1.0.0',
    releaseSha256: SHA,
    generationId: 'gen-1',
    contractVersion: 1,
    entryUrl: `/zba/v1/plugins/preset.feature.stickers/ui/${SHA}/ticket-1/web/index.html`,
    allowedActions: ['dialog.close'],
    backendReady: true,
    versionMatched: true,
    adoptionMode: 'online',
    kind: 'dialog',
    title: '表情包协同与安全库',
    expiresAt: '2026-11-20T06:00:00Z',
    ...overrides,
  }
}

describe('PluginUiFrame lifecycle & iframe security', () => {
  it('closes server session immediately when unmounted before openPluginUiSession resolves', async () => {
    let resolveOpen!: (s: ZbaPluginUiSession) => void
    const openPluginUiSession = vi.fn(() => new Promise<ZbaPluginUiSession>(r => { resolveOpen = r }))
    const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
    const client = { openPluginUiSession, closePluginUiSession } as unknown as ZbaClient

    const wrapper = mount(PluginUiFrame, {
      props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true },
      global: { stubs: { Teleport: true } },
    })

    wrapper.unmount()
    resolveOpen(session())
    await flushPromises()

    expect(closePluginUiSession).toHaveBeenCalledWith('preset.feature.stickers', 'uis-frame-1')
  })

  it('rejects untrusted entryUrl returned by server and closes the lease', async () => {
    const openPluginUiSession = vi.fn().mockResolvedValue(session({ entryUrl: 'https://evil.example/web/index.html' }))
    const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
    const client = { openPluginUiSession, closePluginUiSession } as unknown as ZbaClient

    const wrapper = mount(PluginUiFrame, {
      props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true },
      global: { stubs: { Teleport: true } },
    })
    await flushPromises()

    expect(wrapper.find('iframe').exists()).toBe(false)
    expect(wrapper.text()).toContain('入口地址无效')
    expect(closePluginUiSession).toHaveBeenCalledWith('preset.feature.stickers', 'uis-frame-1')
    wrapper.unmount()
  })

  it('tears down bridge and closes session if iframe emits a second load event for the same session', async () => {
    const openPluginUiSession = vi.fn().mockResolvedValue(session())
    const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
    const client = { openPluginUiSession, closePluginUiSession } as unknown as ZbaClient

    const wrapper = mount(PluginUiFrame, {
      props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true },
      global: { stubs: { Teleport: true } },
    })
    await flushPromises()

    const iframe = wrapper.find('iframe')
    expect(iframe.exists()).toBe(true)
    const postMessage = vi.fn()
    Object.defineProperty(iframe.element, 'contentWindow', { value: { postMessage }, configurable: true })

    await iframe.trigger('load')
    expect(postMessage).toHaveBeenCalledTimes(1)

    // Second load event must NOT re-attach bridge; must tear down and report unexpected navigation.
    await iframe.trigger('load')
    await flushPromises()
    expect(postMessage).toHaveBeenCalledTimes(1)
    expect(wrapper.text()).toContain('非预期跳转')
    expect(closePluginUiSession).toHaveBeenCalledWith('preset.feature.stickers', 'uis-frame-1')
    wrapper.unmount()
  })

  it('does not falsely mark UI stale when EventScheduler emits initial sync', async () => {
    const openPluginUiSession = vi.fn().mockResolvedValue(session())
    const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
    const listEvents = vi.fn().mockResolvedValue({ events: [], latestSequence: 1, resyncRequired: false })
    const client = { openPluginUiSession, closePluginUiSession, listEvents } as unknown as ZbaClient

    const wrapper = mount(PluginUiFrame, {
      props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true },
      global: { stubs: { Teleport: true } },
    })
    await flushPromises()
    expect(wrapper.text()).not.toContain('旧界面已禁止写入')
    wrapper.unmount()
  })

  it('applies bodyFlush on ManagementDialog, reveals iframe cleanly on zba.ui.ready, syncs color-scheme, and ignores forged channel messages', async () => {
    const openPluginUiSession = vi.fn().mockResolvedValue(session())
    const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
    const client = { openPluginUiSession, closePluginUiSession } as unknown as ZbaClient

    const wrapper = mount(PluginUiFrame, {
      props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true, theme: 'dark' },
      attachTo: document.body,
    })
    try {
      await flushPromises()

      const body = document.querySelector('[data-testid="plugin-ui-dialog"] .management-dialog-body')!
      expect(body.classList.contains('management-dialog-body-flush')).toBe(true)
      const iframeEl = document.querySelector('iframe.plugin-ui-iframe') as HTMLIFrameElement
      expect(iframeEl).not.toBeNull()
      expect(iframeEl.classList.contains('is-pending')).toBe(true)
      expect(iframeEl.getAttribute('style')).toContain('color-scheme: dark')
      expect(document.querySelector('[data-testid="plugin-ui-pending"]')).not.toBeNull()

      const postMessage = vi.fn()
      Object.defineProperty(iframeEl, 'contentWindow', { value: { postMessage }, configurable: true })
      iframeEl.dispatchEvent(new Event('load'))
      await flushPromises()

      const initMsg = postMessage.mock.calls[0]![0] as { channelId: string }
      const port2 = postMessage.mock.calls[0]![2]![0] as MessagePort

      // Forged channelId must keep iframe in pending state
      port2.postMessage({ type: 'zba.ui.ready', channelId: 'ch-forged' })
      await new Promise(resolve => setTimeout(resolve, 10))
      await flushPromises()
      expect(iframeEl.classList.contains('is-pending')).toBe(true)

      // Valid ready signal reveals the same iframe instance cleanly without recreating it
      port2.postMessage({ type: 'zba.ui.ready', channelId: initMsg.channelId })
      await new Promise(resolve => setTimeout(resolve, 10))
      await flushPromises()
      expect(document.querySelector('iframe.plugin-ui-iframe')).toBe(iframeEl)
      expect(iframeEl.classList.contains('is-pending')).toBe(false)
      expect(document.querySelector('[data-testid="plugin-ui-pending"]')).toBeNull()

      await wrapper.setProps({ theme: 'light' })
      await flushPromises()
      expect(iframeEl.getAttribute('style')).toContain('color-scheme: light')

      port2.close()
    } finally {
      wrapper.unmount()
      document.body.replaceChildren()
    }
  })

  it('reveals iframe with timeout notice after 4000ms and clears notice when late zba.ui.ready arrives', async () => {
    vi.useFakeTimers()
    let wrapper: ReturnType<typeof mount> | null = null
    try {
      const openPluginUiSession = vi.fn().mockResolvedValue(session())
      const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
      const client = { openPluginUiSession, closePluginUiSession } as unknown as ZbaClient

      wrapper = mount(PluginUiFrame, {
        props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true, theme: 'dark' },
        attachTo: document.body,
      })
      await flushPromises()

      const iframeEl = document.querySelector('iframe.plugin-ui-iframe') as HTMLIFrameElement
      const postMessage = vi.fn()
      Object.defineProperty(iframeEl, 'contentWindow', { value: { postMessage }, configurable: true })
      iframeEl.dispatchEvent(new Event('load'))
      await flushPromises()
      expect(iframeEl.classList.contains('is-pending')).toBe(true)

      await vi.advanceTimersByTimeAsync(4000)
      await flushPromises()
      expect(document.querySelector('iframe.plugin-ui-iframe')).toBe(iframeEl)
      expect(iframeEl.classList.contains('is-pending')).toBe(false)
      expect(document.querySelector('[data-testid="plugin-ui-handshake-timeout"]')).not.toBeNull()

      const initMsg = postMessage.mock.calls[0]![0] as { channelId: string }
      const port2 = postMessage.mock.calls[0]![2]![0] as MessagePort
      port2.postMessage({ type: 'zba.ui.ready', channelId: initMsg.channelId })
      await vi.advanceTimersByTimeAsync(10)
      await flushPromises()
      expect(document.querySelector('[data-testid="plugin-ui-handshake-timeout"]')).toBeNull()

      port2.close()
    } finally {
      wrapper?.unmount()
      document.body.replaceChildren()
      vi.useRealTimers()
    }
  })

  it('clamps zba.ui.resize heights, rejects invalid resize payloads, and resets state on session reopen', async () => {
    Object.defineProperty(window, 'innerWidth', { value: 1440, configurable: true })
    Object.defineProperty(window, 'innerHeight', { value: 900, configurable: true })
    const openPluginUiSession = vi.fn()
      .mockResolvedValueOnce(session({ sessionId: 'uis-frame-1' }))
      .mockResolvedValueOnce(session({
        sessionId: 'uis-frame-2',
        pluginId: 'preset.feature.token-quota',
        entryUrl: `/zba/v1/plugins/preset.feature.token-quota/ui/${SHA}/ticket-2/web/index.html`,
      }))
    const closePluginUiSession = vi.fn().mockResolvedValue({ sessionId: 'uis-frame-1', pluginId: 'preset.feature.stickers', closed: true })
    const client = { openPluginUiSession, closePluginUiSession } as unknown as ZbaClient

    const wrapper = mount(PluginUiFrame, {
      props: { client, pluginId: 'preset.feature.stickers', mode: 'admin', writesEnabled: true, active: true },
      attachTo: document.body,
    })
    try {
      await flushPromises()

      const iframeEl = document.querySelector('iframe.plugin-ui-iframe') as HTMLIFrameElement
      const postMessage = vi.fn()
      Object.defineProperty(iframeEl, 'contentWindow', { value: { postMessage }, configurable: true })
      iframeEl.dispatchEvent(new Event('load'))
      await flushPromises()

      const initMsg = postMessage.mock.calls[0]![0] as { channelId: string }
      const port2 = postMessage.mock.calls[0]![2]![0] as MessagePort

      port2.postMessage({ type: 'zba.ui.ready', channelId: initMsg.channelId })
      port2.postMessage({ type: 'zba.ui.resize', channelId: initMsg.channelId, height: 100 })
      await new Promise(resolve => setTimeout(resolve, 10))
      await flushPromises()
      expect(iframeEl.getAttribute('style')).toContain('height: 220px')

      port2.postMessage({ type: 'zba.ui.resize', channelId: initMsg.channelId, height: 1500 })
      await new Promise(resolve => setTimeout(resolve, 10))
      await flushPromises()
      expect(iframeEl.getAttribute('style')).toContain('height: 680px')

      // Invalid payloads must not overwrite current valid height
      port2.postMessage({ type: 'zba.ui.resize', channelId: initMsg.channelId, height: Number.NaN })
      port2.postMessage({ type: 'zba.ui.resize', channelId: 'ch-wrong', height: 300 })
      await new Promise(resolve => setTimeout(resolve, 10))
      await flushPromises()
      expect(iframeEl.getAttribute('style')).toContain('height: 680px')

      // Switching pluginId reopens session and resets ready/height state
      await wrapper.setProps({ pluginId: 'preset.feature.token-quota' })
      await flushPromises()
      const nextIframe = document.querySelector('iframe.plugin-ui-iframe') as HTMLIFrameElement
      expect(nextIframe.classList.contains('is-pending')).toBe(true)
      expect(nextIframe.getAttribute('style') ?? '').not.toContain('height:')

      port2.close()
    } finally {
      wrapper.unmount()
      document.body.replaceChildren()
    }
  })
})
