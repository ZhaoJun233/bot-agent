import { getCurrentScope, onScopeDispose, ref, readonly, type Ref } from 'vue'

export const SETTINGS_SECTIONS = [
  'overview',
  'platforms',
  'providers',
  'execution-nodes',
  'plugins',
  'configuration',
  'personal',
  'tasks',
  'traces',
  'logs',
] as const

export type SettingsSectionId = (typeof SETTINGS_SECTIONS)[number]
export type TopView = 'agent' | 'settings'

export interface HashRouteState {
  readonly view: TopView
  readonly section: SettingsSectionId
}

export interface HashRouteTarget {
  readonly view: TopView
  readonly section?: SettingsSectionId
}

export type RouteLeaveGuard = (
  from: HashRouteState,
  to: HashRouteState
) => boolean | Promise<boolean>

export interface HashRouterWindowLike {
  location: {
    hash: string
    pathname?: string
    search?: string
  }
  history?: {
    replaceState?: (data: unknown, unused: string, url?: string | URL | null) => void
  }
  addEventListener: (type: string, listener: EventListener) => void
  removeEventListener: (type: string, listener: EventListener) => void
}

export interface UseHashRouteOptions {
  defaultSection?: SettingsSectionId
  guard?: RouteLeaveGuard
  windowLike?: HashRouterWindowLike | null
}

const SETTINGS_SECTION_SET = new Set<string>(SETTINGS_SECTIONS)
const FORBIDDEN_HASH_CHARS = /[?&=\\\s]/

export function isSettingsSectionId(value: string): value is SettingsSectionId {
  return SETTINGS_SECTION_SET.has(value)
}

interface StrictParseResult {
  state: HashRouteState
  valid: boolean
}

function parseHashStrict(
  rawHash: string,
  fallbackSection: SettingsSectionId = 'overview'
): StrictParseResult {
  const fallback: HashRouteState = { view: 'agent', section: fallbackSection }
  if (typeof rawHash !== 'string') return { state: fallback, valid: false }

  const withoutPrefix = rawHash.startsWith('#') ? rawHash.slice(1) : rawHash
  if (withoutPrefix === '' || withoutPrefix === '/') {
    return { state: fallback, valid: true }
  }
  if (FORBIDDEN_HASH_CHARS.test(withoutPrefix) || !withoutPrefix.startsWith('/')) {
    return { state: fallback, valid: false }
  }

  const trimmed = withoutPrefix.replace(/\/+$/, '')
  const segments = trimmed.split('/').filter((seg) => seg.length > 0)

  if (segments.length === 1 && segments[0] === 'chat') {
    return { state: fallback, valid: true }
  }
  if (segments.length === 2 && segments[0] === 'settings' && isSettingsSectionId(segments[1] ?? '')) {
    return {
      state: { view: 'settings', section: segments[1] as SettingsSectionId },
      valid: true,
    }
  }

  return { state: fallback, valid: false }
}

/**
 * 严格白名单解析 URL Hash（仅接受 `#/chat` 与 `#/settings/<section>`）。
 * 任何未知路径、查询串（如 `?token=`）或潜在敏感参数一律 Fail-Closed 回落到会话主视图。
 */
export function parseHashRoute(
  rawHash: string,
  fallbackSection: SettingsSectionId = 'overview'
): HashRouteState {
  return parseHashStrict(rawHash, fallbackSection).state
}

export function formatHashRoute(target: HashRouteTarget): string {
  if (target.view === 'settings') {
    const section = target.section && isSettingsSectionId(target.section) ? target.section : 'overview'
    return `#/settings/${section}`
  }
  return '#/chat'
}

function defaultWindow(): HashRouterWindowLike | null {
  return typeof window !== 'undefined' ? (window as unknown as HashRouterWindowLike) : null
}

function writeHash(win: HashRouterWindowLike | null, hash: string, replaceOnly: boolean): void {
  if (!win) return
  if (win.location.hash === hash) return
  if (replaceOnly && typeof win.history?.replaceState === 'function') {
    try {
      const base = `${win.location.pathname ?? ''}${win.location.search ?? ''}${hash}`
      win.history.replaceState(null, '', base)
      return
    } catch {
      // Fall back to direct hash assignment when synthetic window stubs disallow replaceState.
    }
  }
  win.location.hash = hash
}

export interface HashRouteController {
  route: Readonly<Ref<HashRouteState>>
  navigateTo: (target: HashRouteTarget, guardOverride?: RouteLeaveGuard) => Promise<boolean>
  syncFromHash: () => Promise<void>
  dispose: () => void
}

export function useHashRoute(options: UseHashRouteOptions = {}): HashRouteController {
  const defaultSection = options.defaultSection ?? 'overview'
  const win = options.windowLike === undefined ? defaultWindow() : options.windowLike

  const initialParsed = parseHashStrict(win?.location.hash ?? '#/chat', defaultSection)
  const route = ref<HashRouteState>(initialParsed.state)
  if (win && !initialParsed.valid) {
    writeHash(win, formatHashRoute(initialParsed.state), true)
  }

  let navSeq = 0
  let disposed = false
  let pendingTransition: { targetKey: string; seq: number; promise: Promise<boolean> } | null = null

  function normalizeTarget(target: HashRouteTarget): HashRouteState {
    if (target.view === 'settings') {
      const section = target.section && isSettingsSectionId(target.section)
        ? target.section
        : route.value.section
      return { view: 'settings', section }
    }
    const keptSection = target.section && isSettingsSectionId(target.section)
      ? target.section
      : route.value.section
    return { view: 'agent', section: keptSection }
  }

  async function applyTransition(
    nextState: HashRouteState,
    guardFn: RouteLeaveGuard | undefined,
    replaceHash: boolean,
    dedupe: boolean
  ): Promise<boolean> {
    if (disposed) return false
    const current = route.value
    const sameView = current.view === nextState.view
      && (current.view === 'agent' || current.section === nextState.section)
    const targetHash = formatHashRoute(nextState)

    if (sameView) {
      ++navSeq
      pendingTransition = null
      route.value = nextState
      writeHash(win, targetHash, true)
      return true
    }

    if (dedupe && pendingTransition && pendingTransition.targetKey === targetHash) {
      return pendingTransition.promise
    }

    const seq = ++navSeq
    const promise = (async () => {
      try {
        let allowed = true
        if (typeof guardFn === 'function') {
          allowed = await guardFn(current, nextState)
        }
        if (disposed || seq !== navSeq) return false

        if (!allowed) {
          writeHash(win, formatHashRoute(current), true)
          return false
        }

        route.value = nextState
        writeHash(win, targetHash, replaceHash)
        return true
      } finally {
        if (pendingTransition?.seq === seq) {
          pendingTransition = null
        }
      }
    })()

    pendingTransition = { targetKey: targetHash, seq, promise }
    return promise
  }

  async function navigateTo(
    target: HashRouteTarget,
    guardOverride?: RouteLeaveGuard
  ): Promise<boolean> {
    const nextState = normalizeTarget(target)
    return applyTransition(nextState, guardOverride ?? options.guard, false, guardOverride === undefined)
  }

  async function syncFromHash(): Promise<void> {
    if (disposed || !win) return
    const parsed = parseHashStrict(win.location.hash, route.value.section)
    if (!parsed.valid) {
      const sanitized = parsed.state
      const changed = await applyTransition(sanitized, options.guard, true, true)
      if (!changed) {
        writeHash(win, formatHashRoute(route.value), true)
      } else {
        writeHash(win, formatHashRoute(sanitized), true)
      }
      return
    }
    await applyTransition(parsed.state, options.guard, true, true)
  }

  const onExternalHashChange: EventListener = () => {
    void syncFromHash()
  }

  if (win) {
    win.addEventListener('hashchange', onExternalHashChange)
    win.addEventListener('popstate', onExternalHashChange)
  }

  function dispose(): void {
    if (disposed) return
    disposed = true
    ++navSeq
    pendingTransition = null
    if (win) {
      win.removeEventListener('hashchange', onExternalHashChange)
      win.removeEventListener('popstate', onExternalHashChange)
    }
  }

  if (getCurrentScope()) {
    onScopeDispose(dispose)
  }

  return {
    route: readonly(route),
    navigateTo,
    syncFromHash,
    dispose,
  }
}
