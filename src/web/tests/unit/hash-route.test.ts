import { describe, expect, it, vi } from 'vitest'
import {
  SETTINGS_SECTIONS,
  formatHashRoute,
  parseHashRoute,
  useHashRoute,
  type HashRouterWindowLike,
} from '../../src/shared/router/hash-route'

function createWindowStub(initialHash = '#/chat'): {
  win: HashRouterWindowLike
  emit: (type: 'hashchange' | 'popstate', nextHash: string) => void
  listenerCount: (type: 'hashchange' | 'popstate') => number
} {
  const listeners = new Map<string, Set<EventListener>>([
    ['hashchange', new Set()],
    ['popstate', new Set()],
  ])
  const win: HashRouterWindowLike = {
    location: {
      hash: initialHash,
      pathname: '/web/',
      search: '',
    },
    history: {
      replaceState(_data, _unused, url) {
        if (typeof url === 'string') {
          const hashIndex = url.indexOf('#')
          win.location.hash = hashIndex >= 0 ? url.slice(hashIndex) : ''
        }
      },
    },
    addEventListener(type, listener) {
      let set = listeners.get(type)
      if (!set) {
        set = new Set()
        listeners.set(type, set)
      }
      set.add(listener)
    },
    removeEventListener(type, listener) {
      listeners.get(type)?.delete(listener)
    },
  }
  return {
    win,
    emit(type, nextHash) {
      win.location.hash = nextHash
      const event = new Event(type)
      for (const listener of [...(listeners.get(type) ?? [])]) {
        listener(event)
      }
    },
    listenerCount(type) {
      return listeners.get(type)?.size ?? 0
    },
  }
}

describe('hash-route deep module', () => {
  it('parses and formats #/chat and all 10 whitelist settings sections', () => {
    expect(SETTINGS_SECTIONS).toHaveLength(10)
    expect(parseHashRoute('')).toEqual({ view: 'agent', section: 'overview' })
    expect(parseHashRoute('#/chat')).toEqual({ view: 'agent', section: 'overview' })
    expect(formatHashRoute({ view: 'agent' })).toBe('#/chat')

    for (const section of SETTINGS_SECTIONS) {
      const formatted = formatHashRoute({ view: 'settings', section })
      expect(formatted).toBe(`#/settings/${section}`)
      expect(parseHashRoute(formatted)).toEqual({ view: 'settings', section })
    }
  })

  it('fails closed and sanitizes invalid hashes or query/token smuggling', () => {
    expect(parseHashRoute('#/chat?token=synthetic-secret')).toEqual({ view: 'agent', section: 'overview' })
    expect(parseHashRoute('#/settings/execution-nodes?secret=abc')).toEqual({ view: 'agent', section: 'overview' })
    expect(parseHashRoute('#/settings/not-a-section')).toEqual({ view: 'agent', section: 'overview' })
    expect(parseHashRoute('#/unknown/path')).toEqual({ view: 'agent', section: 'overview' })

    const { win } = createWindowStub('#/settings/overview?token=leaked')
    const router = useHashRoute({ windowLike: win })
    expect(router.route.value).toEqual({ view: 'agent', section: 'overview' })
    expect(win.location.hash).toBe('#/chat')
    router.dispose()
  })

  it('supports leave guard rejection and restores hash on both navigateTo and external popstate/hashchange', async () => {
    const { win, emit, listenerCount } = createWindowStub('#/chat')
    let blockLeave = false
    const guard = vi.fn(() => !blockLeave)
    const router = useHashRoute({ windowLike: win, guard })

    expect(listenerCount('hashchange')).toBe(1)
    expect(listenerCount('popstate')).toBe(1)

    await expect(router.navigateTo({ view: 'settings', section: 'execution-nodes' })).resolves.toBe(true)
    expect(router.route.value).toEqual({ view: 'settings', section: 'execution-nodes' })
    expect(win.location.hash).toBe('#/settings/execution-nodes')

    // Reject leaving when unsaved drafts exist
    blockLeave = true
    await expect(router.navigateTo({ view: 'agent' })).resolves.toBe(false)
    expect(router.route.value).toEqual({ view: 'settings', section: 'execution-nodes' })
    expect(win.location.hash).toBe('#/settings/execution-nodes')

    // External browser Back while guard rejects restores hash
    emit('hashchange', '#/chat')
    await vi.waitFor(() => {
      expect(win.location.hash).toBe('#/settings/execution-nodes')
    })
    expect(router.route.value).toEqual({ view: 'settings', section: 'execution-nodes' })

    // Allow leaving via popstate
    blockLeave = false
    emit('popstate', '#/chat')
    await vi.waitFor(() => {
      expect(router.route.value.view).toBe('agent')
    })
    expect(win.location.hash).toBe('#/chat')

    router.dispose()
    expect(listenerCount('hashchange')).toBe(0)
    expect(listenerCount('popstate')).toBe(0)
  })

  it('P2-5: deduplicates concurrent popstate + hashchange for the same target without blocking forced overrides', async () => {
    const { win, emit } = createWindowStub('#/settings/execution-nodes')
    let resolveGuard!: (allowed: boolean) => void
    const guard = vi.fn(() => new Promise<boolean>((resolve) => {
      resolveGuard = resolve
    }))

    const router = useHashRoute({ windowLike: win, guard })
    expect(router.route.value).toEqual({ view: 'settings', section: 'execution-nodes' })

    // Browsers frequently fire popstate immediately followed by hashchange for the same navigation.
    emit('popstate', '#/chat')
    emit('hashchange', '#/chat')
    expect(guard).toHaveBeenCalledTimes(1)

    resolveGuard(false)
    await vi.waitFor(() => {
      expect(win.location.hash).toBe('#/settings/execution-nodes')
    })

    // After rejection settles, a fresh navigation can invoke guard again
    let resolveSecond!: (allowed: boolean) => void
    guard.mockImplementationOnce(() => new Promise<boolean>((resolve) => {
      resolveSecond = resolve
    }))
    emit('hashchange', '#/chat')
    expect(guard).toHaveBeenCalledTimes(2)

    // Forced override (e.g. clearSession lock/401) preempts a pending async guard cleanly
    await expect(router.navigateTo({ view: 'agent' }, () => true)).resolves.toBe(true)
    resolveSecond(false)
    await vi.waitFor(() => {
      expect(router.route.value).toEqual({ view: 'agent', section: 'execution-nodes' })
    })

    router.dispose()
  })
})
