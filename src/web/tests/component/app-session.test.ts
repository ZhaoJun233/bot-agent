import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
// 在收集阶段加载 App，避免冷模块转换占用首例的执行预算。
import App from '../../src/App.vue'

/**
 * App 的会话归属（LIFE-04）。
 *
 * 手动 load() 走的是「health → meta → status」三段读取；验收方证明它在 meta 与
 * status 之间缺少归属复核：A 的 meta 还挂着时切到 B，A 的 meta 一落地就仍然向旧
 * client 发一次 status 只读。reloadStatus 那条后台链路早就补上了这道闸，手动这条
 * 不能只靠最后的成功写回 guard —— 那次多余的旧身份请求本身就该在发出前被拦掉。
 *
 * 这里只替换 ZbaClient 的构造，其余契约类型/错误类型都走真实实现。
 */

const clients = new Map<string, Record<string, unknown>>()
let constructed: string[] = []

vi.mock('../../src/api/zba', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../src/api/zba')>()
  class FakeZbaClient {
    readonly baseUrl = '/zba/v1'
    readonly identityLabel: string = 'synthetic'
    constructor(options: { token?: string } = {}) {
      const token = options.token ?? ''
      constructed.push(token)
      const impl = clients.get(token)
      // 未登记令牌（空令牌）也要有个最小可用实现。
      return { baseUrl: '/zba/v1', identityLabel: 'id-' + token, ...(impl ?? blank()) } as never
    }
  }
  return { ...actual, ZbaClient: FakeZbaClient }
})

/** 完整形状的 wire 对象：缺字段会触发真实的 Vue prop 警告，掩盖真正的失败。 */
function statusOf(state: string) {
  return {
    state,
    ready: true,
    version: '1.0.0',
    startedAt: '2026-10-24T00:00:00Z',
    updatedAt: '2026-10-24T00:00:00Z',
    configurationVersion: 'synthetic-v1',
    configurationApplyState: 'applied',
    components: [],
    recentErrors: []
  }
}

function metaOf(instanceId: string) {
  return {
    contractVersion: 'zba-1.0',
    serverVersion: '1.0.0',
    authentication: 'token',
    scopes: ['read', 'admin'],
    sse: false,
    mcpManagement: false,
    dockerManagement: false,
    maxBodyBytes: 1048576,
    instanceId,
    features: []
  }
}

function blank(): Record<string, unknown> {
  return {
    health: async () => ({ status: 'ok', configured: true, ready: true, contractVersion: 'zba-1.0' }),
    meta: async () => metaOf('blank'),
    status: async () => statusOf('blank'),
    listEvents: async (after: number) => ({
      items: [], nextSequence: after, resyncRequired: false, generatedAt: '2026-10-24T00:00:00Z'
    })
  }
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (cause: unknown) => void
  const promise = new Promise<T>((yes, no) => { resolve = yes; reject = no })
  return { promise, resolve, reject }
}

function sessionClient(id: string, overrides: Record<string, unknown> = {}): Record<string, unknown> {
  const counts = { status: 0 }
  const client = {
    ...blank(),
    identityLabel: id,
    counts,
    meta: async () => metaOf(id),
    status: async () => { counts.status += 1; return statusOf(id) },
    ...overrides
  }
  return client
}

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
  clients.clear()
  constructed = []
  window.location.hash = ''
})

async function mountApp() {
  const wrapper = mount(App, { attachTo: document.body })
  mounted.push(wrapper)
  await flushPromises()
  return wrapper
}

describe('App 会话归属（LIFE-04）', () => {
  it('手动 load 的 meta 与 status 之间复核归属：旧身份不再发第二次读取', async () => {
    const a = sessionClient('A')
    const b = sessionClient('B')
    const metaResponse = deferred<unknown>()
    a.meta = () => metaResponse.promise
    clients.set('A', a); clients.set('B', b)

    const wrapper = await mountApp()
    // script setup 的绑定在 vm 上是自动解包的（ref 已经展开成值）。
    const vm = wrapper.vm as unknown as {
      beginSession: (value: string) => number
      clearSession: () => void
      load: () => Promise<void>
      token: string
    }

    vm.beginSession('A')
    await flushPromises()
    const reading = vm.load()
    await flushPromises()

    // meta 还挂着的时候切身份：会话代数推进，A 的这次 load 已经不再拥有会话。
    vm.clearSession()
    vm.beginSession('B')
    await flushPromises()

    metaResponse.resolve(metaOf('A'))
    await reading
    await flushPromises()

    // 关键断言：A 的 status 一次都没发出去（不是"发了但没写回"）。
    expect((a.counts as { status: number }).status).toBe(0)
    expect(vm.token).toBe('B')
  })

  it('同一会话内 meta 与 status 都正常落地', async () => {
    const a = sessionClient('A')
    clients.set('A', a)
    const wrapper = await mountApp()
    const vm = wrapper.vm as unknown as {
      beginSession: (value: string) => number
      load: () => Promise<void>
      token: string
    }
    vm.beginSession('A')
    await flushPromises()
    await vm.load()
    await flushPromises()
    // 同一会话内三段读取都发出去了：meta 与 status 各一次。
    expect((a.counts as { status: number }).status).toBe(1)
    expect(vm.token).toBe('A')
  })
})

it('events401 revokes the App session without waiting for a manual refresh', async () => {
  const actual = await import('../../src/api/zba')
  const a = sessionClient('synthetic-auth', { listEvents: async () => { throw new actual.ZbaRequestError(401, 'unauthorized', 'Synthetic') } })
  clients.set('synthetic-auth', a)
  const wrapper = await mountApp()
  const vm = wrapper.vm as unknown as { beginSession: (token: string) => void; load: () => Promise<void>; client: import('../../src/api/zba').ZbaClient; token: string }
  vm.beginSession('synthetic-auth'); await vm.load(); await flushPromises()
  const { acquireScheduler } = await import('../../src/shared/sync/event-scheduler')
  const lease = acquireScheduler(vm.client)
  await lease.scheduler.pollOnce(); await flushPromises()
  expect(vm.token).toBe('')
  expect(wrapper.find('[data-testid="connection-state"]').exists()).toBe(false)
  expect(wrapper.find('[data-testid="agent-workspace-view"]').exists()).toBe(false)
  lease.release()
})

describe('Sidebar storage fallback (synthetic)', () => {
  const railKey = 'botagent.sidebar.rail'

  function railStorage(initial: string | null) {
    const values = new Map<string, string>()
    if (initial !== null) values.set(railKey, initial)
    return {
      get length() { return values.size },
      clear: vi.fn(() => values.clear()),
      getItem: vi.fn((key: string) => values.get(key) ?? null),
      key: vi.fn((index: number) => [...values.keys()][index] ?? null),
      removeItem: vi.fn((key: string) => { values.delete(key) }),
      setItem: vi.fn((key: string, value: string) => { values.set(key, value) })
    } satisfies Storage
  }

  async function mountConnectedSidebar() {
    const wrapper = await mountApp()
    await wrapper.get('[data-testid="token-input"]').setValue('synthetic-sidebar-read-token')
    await wrapper.get('[data-testid="connect-button"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="agent-workspace-view"]').exists()).toBe(true)
    return wrapper
  }

  afterEach(() => {
    // Unmount before restoring the browser boundary, whichever cleanup hook runs first.
    for (const wrapper of mounted.splice(0)) wrapper.unmount()
    vi.unstubAllGlobals()
  })

  it('starts expanded when Storage.getItem throws', async () => {
    const storage = railStorage('1')
    storage.getItem.mockImplementation((key) => {
      if (key === railKey) throw new Error('Synthetic storage read blocked')
      return null
    })
    vi.stubGlobal('localStorage', storage)
    const wrapper = await mountConnectedSidebar()
    const toggle = wrapper.get('[data-testid="sidebar-rail-toggle"]')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(toggle.attributes('aria-label')).toBe('收起侧栏')
    expect(wrapper.find('.app-shell--rail').exists()).toBe(false)
    expect(storage.getItem).toHaveBeenCalledWith(railKey)
  })

  it.each([
    { stored: null, expanded: 'true', attempted: '1' },
    { stored: '1', expanded: 'false', attempted: '0' }
  ])('returns to expanded when Storage.setItem throws (stored=$stored)', async ({ stored, expanded, attempted }) => {
    const storage = railStorage(stored)
    storage.setItem.mockImplementation(() => { throw new Error('Synthetic storage write blocked') })
    vi.stubGlobal('localStorage', storage)
    const wrapper = await mountConnectedSidebar()
    const toggle = wrapper.get('[data-testid="sidebar-rail-toggle"]')
    expect(toggle.attributes('aria-expanded')).toBe(expanded)
    await toggle.trigger('click')
    expect(storage.setItem).toHaveBeenCalledWith(railKey, attempted)
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(toggle.attributes('aria-label')).toBe('收起侧栏')
    expect(wrapper.find('.app-shell--rail').exists()).toBe(false)
  })

  it.each([undefined, null])('stays expanded when Storage is unavailable (%s)', async (storage) => {
    vi.stubGlobal('localStorage', storage)
    const wrapper = await mountConnectedSidebar()
    const toggle = wrapper.get('[data-testid="sidebar-rail-toggle"]')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(toggle.attributes('aria-label')).toBe('收起侧栏')
    expect(wrapper.find('.app-shell--rail').exists()).toBe(false)
  })
})

describe('App dual-view Hash routing (#/chat <-> #/settings/:section)', () => {
  it('lands on #/chat AgentWorkspaceView by default and switches cleanly to SettingsHub and back', async () => {
    const wrapper = await mountApp()
    await wrapper.get('[data-testid="token-input"]').setValue('synthetic-hash-nav-token')
    await wrapper.get('[data-testid="connect-button"]').trigger('click')
    await flushPromises()

    expect(wrapper.find('[data-testid="agent-workspace-view"]').isVisible()).toBe(true)
    expect(wrapper.find('[data-testid="settings-hub"]').exists()).toBe(false)

    await wrapper.get('[data-testid="open-settings-hub"]').trigger('click')
    await flushPromises()
    expect(window.location.hash).toBe('#/settings/overview')
    expect(wrapper.find('[data-testid="settings-hub"]').isVisible()).toBe(true)
    expect(wrapper.find('[data-testid="overview"]').exists()).toBe(true)

    await wrapper.get('[data-testid="nav-execution-nodes"]').trigger('click')
    await flushPromises()
    expect(window.location.hash).toBe('#/settings/execution-nodes')

    await wrapper.get('[data-testid="settings-back-to-agent"]').trigger('click')
    await flushPromises()
    expect(window.location.hash).toBe('#/chat')
    expect(wrapper.find('[data-testid="agent-workspace-view"]').isVisible()).toBe(true)
  })

  it('sanitizes unsafe hash containing query params back to #/chat without leaking secrets', async () => {
    window.location.hash = '#/settings/overview?token=synthetic-leaked-secret'
    const wrapper = await mountApp()
    await wrapper.get('[data-testid="token-input"]').setValue('synthetic-sanitize-token')
    await wrapper.get('[data-testid="connect-button"]').trigger('click')
    await flushPromises()

    expect(window.location.hash).toBe('#/chat')
    expect(window.location.hash).not.toContain('token')
    expect(wrapper.find('[data-testid="agent-workspace-view"]').isVisible()).toBe(true)
  })

  it('P2-4: triggers listApprovals only once per approval waiting event when App and AgentWorkspaceView share EventScheduler in admin mode', async () => {
    const listApprovals = vi.fn(async () => [])
    const listEvents = vi.fn(async (after: number): Promise<{
      items: import('../../src/api/zba').ZbaEvent[]
      nextSequence: number
      resyncRequired: boolean
      generatedAt: string
    }> => ({
      items: [],
      nextSequence: after,
      resyncRequired: false,
      generatedAt: '2026-12-06T00:00:00Z',
    }))
    clients.set('approval-once', sessionClient('approval-once', {
      checkAdmin: async () => true,
      listApprovals,
      listEvents,
      listExecutionNodes: async () => ({ enabled: false, serverPinSha256: '', items: [] }),
      listAgentSessions: async () => ({ items: [], workspaceTotalBytes: 0, softLimitWarning: false }),
    }))

    const wrapper = await mountApp()
    await wrapper.get('[data-testid="token-input"]').setValue('approval-once')
    await wrapper.get('[data-testid="connect-button"]').trigger('click')
    await flushPromises()

    await wrapper.get('[data-testid="global-admin-toggle"]').trigger('click')
    await flushPromises()

    const vm = wrapper.vm as unknown as { client: import('../../src/api/zba').ZbaClient }
    const { acquireScheduler } = await import('../../src/shared/sync/event-scheduler')
    const lease = acquireScheduler(vm.client)

    // Initial sync initializes cursor without extra listApprovals burst assertion
    await lease.scheduler.pollOnce()
    await flushPromises()
    listApprovals.mockClear()

    // Incremental approval.waiting event while in admin mode must call listApprovals strictly ONCE (App host-approvals only)
    listEvents.mockResolvedValueOnce({
      items: [{ sequence: 1, type: 'agent.tool.approval.waiting', at: '2026-12-06T00:00:01Z' }],
      nextSequence: 1,
      resyncRequired: false,
      generatedAt: '2026-12-06T00:00:01Z',
    })
    await lease.scheduler.pollOnce()
    await flushPromises()

    expect(listApprovals).toHaveBeenCalledTimes(1)
    lease.release()
  })
})
