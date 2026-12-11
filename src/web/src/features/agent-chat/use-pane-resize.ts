import { computed, getCurrentScope, onScopeDispose, ref } from 'vue'

export const PANE_WIDTHS_STORAGE_KEY = 'botagent.ui.agentPaneWidths.v1'
export const LEFT_DEFAULT_WIDTH = 264
export const LEFT_MIN_WIDTH = 210
export const LEFT_MAX_WIDTH = 440
export const SIDEBAR_RAIL_WIDTH = 44

export const RIGHT_DEFAULT_WIDTH = 380
export const RIGHT_MIN_WIDTH = 280
export const RIGHT_MAX_WIDTH = 600

export const CENTER_MIN_WIDTH = 420
export const PANE_RESIZER_WIDTH = 1
export const LEFT_RESIZE_MIN_VIEWPORT = 901
export const RIGHT_DOCK_MIN_VIEWPORT = 1180
export const RIGHT_AUTO_DOCK_MIN_VIEWPORT = 1440

export type PaneSide = 'left' | 'right'

export interface PaneWidths {
  left: number
  right: number
}

export interface ClampPaneOptions {
  leftVisible: boolean
  leftRail: boolean
  rightDocked: boolean
  activeSide?: PaneSide | null
}

function clampRange(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min
  return Math.min(max, Math.max(min, Math.round(value)))
}

/** Ensures side panes stay within allowed bounds while preserving CENTER_MIN_WIDTH >= 420px. */
export function clampPaneWidths(
  raw: PaneWidths,
  viewportWidth: number,
  options: ClampPaneOptions
): PaneWidths {
  let left = clampRange(raw.left, LEFT_MIN_WIDTH, LEFT_MAX_WIDTH)
  let right = clampRange(raw.right, RIGHT_MIN_WIDTH, RIGHT_MAX_WIDTH)

  if (!Number.isFinite(viewportWidth) || viewportWidth <= 0) {
    return { left, right }
  }

  const fixedLeft = !options.leftVisible ? 0 : options.leftRail ? SIDEBAR_RAIL_WIDTH : left
  const fixedRight = options.rightDocked ? right : 0
  const totalResizerWidth =
    (options.leftVisible && !options.leftRail ? PANE_RESIZER_WIDTH : 0)
    + (options.rightDocked ? PANE_RESIZER_WIDTH : 0)
  const maxTotalPanes = Math.max(0, viewportWidth - CENTER_MIN_WIDTH - totalResizerWidth)

  if (!options.leftVisible || options.leftRail) {
    if (options.rightDocked && fixedLeft + right > maxTotalPanes) {
      right = clampRange(maxTotalPanes - fixedLeft, RIGHT_MIN_WIDTH, RIGHT_MAX_WIDTH)
    }
    return { left, right }
  }

  if (!options.rightDocked) {
    if (left > maxTotalPanes) {
      left = clampRange(maxTotalPanes, LEFT_MIN_WIDTH, LEFT_MAX_WIDTH)
    }
    return { left, right }
  }

  const total = fixedLeft + fixedRight
  if (total <= maxTotalPanes) {
    return { left, right }
  }

  if (options.activeSide === 'left') {
    const allowedLeft = Math.max(LEFT_MIN_WIDTH, maxTotalPanes - right)
    left = clampRange(Math.min(left, allowedLeft), LEFT_MIN_WIDTH, LEFT_MAX_WIDTH)
    const remaining = maxTotalPanes - left
    if (right > remaining) {
      right = clampRange(remaining, RIGHT_MIN_WIDTH, RIGHT_MAX_WIDTH)
    }
  } else {
    const allowedRight = Math.max(RIGHT_MIN_WIDTH, maxTotalPanes - left)
    right = clampRange(Math.min(right, allowedRight), RIGHT_MIN_WIDTH, RIGHT_MAX_WIDTH)
    const remaining = maxTotalPanes - right
    if (left > remaining) {
      left = clampRange(remaining, LEFT_MIN_WIDTH, LEFT_MAX_WIDTH)
    }
  }

  return { left, right }
}

function readStoredPaneWidths(): PaneWidths {
  try {
    const raw = globalThis.localStorage?.getItem(PANE_WIDTHS_STORAGE_KEY)
    if (!raw) return { left: LEFT_DEFAULT_WIDTH, right: RIGHT_DEFAULT_WIDTH }
    const parsed = JSON.parse(raw) as Partial<PaneWidths> | null
    if (!parsed || typeof parsed !== 'object') {
      return { left: LEFT_DEFAULT_WIDTH, right: RIGHT_DEFAULT_WIDTH }
    }
    const left = typeof parsed.left === 'number' && Number.isFinite(parsed.left)
      ? clampRange(parsed.left, LEFT_MIN_WIDTH, LEFT_MAX_WIDTH)
      : LEFT_DEFAULT_WIDTH
    const right = typeof parsed.right === 'number' && Number.isFinite(parsed.right)
      ? clampRange(parsed.right, RIGHT_MIN_WIDTH, RIGHT_MAX_WIDTH)
      : RIGHT_DEFAULT_WIDTH
    return { left, right }
  } catch {
    return { left: LEFT_DEFAULT_WIDTH, right: RIGHT_DEFAULT_WIDTH }
  }
}

function persistPaneWidths(widths: PaneWidths): void {
  try {
    // Only non-sensitive UI widths are persisted here; tokens stay strictly in memory.
    globalThis.localStorage?.setItem(
      PANE_WIDTHS_STORAGE_KEY,
      JSON.stringify({
        left: clampRange(widths.left, LEFT_MIN_WIDTH, LEFT_MAX_WIDTH),
        right: clampRange(widths.right, RIGHT_MIN_WIDTH, RIGHT_MAX_WIDTH),
      })
    )
  } catch {
    /* Storage can be disabled in restricted contexts. */
  }
}

export interface UsePaneResizeOptions {
  isLeftRail: () => boolean
  isRightDocked: () => boolean
}

export function usePaneResize(options: UsePaneResizeOptions) {
  const initial = readStoredPaneWidths()
  const storedLeft = ref(initial.left)
  const storedRight = ref(initial.right)
  const activeSide = ref<PaneSide | null>(null)
  const viewportWidth = ref(typeof window !== 'undefined' ? window.innerWidth : 1440)

  let cleanupDragListeners: (() => void) | null = null
  let dragStartX = 0
  let dragStartWidth = 0
  let capturedEl: HTMLElement | null = null
  let capturedPointerId: number | null = null

  const clampedWidths = computed(() =>
    clampPaneWidths(
      { left: storedLeft.value, right: storedRight.value },
      viewportWidth.value,
      {
        leftVisible: viewportWidth.value >= LEFT_RESIZE_MIN_VIEWPORT,
        leftRail: options.isLeftRail(),
        rightDocked: options.isRightDocked(),
        activeSide: activeSide.value,
      }
    )
  )

  const leftWidth = computed(() => clampedWidths.value.left)
  const rightWidth = computed(() => clampedWidths.value.right)

  function releaseCapture(): void {
    if (capturedEl && capturedPointerId !== null && typeof capturedEl.releasePointerCapture === 'function') {
      try {
        if (capturedEl.hasPointerCapture?.(capturedPointerId) !== false) {
          capturedEl.releasePointerCapture(capturedPointerId)
        }
      } catch {
        /* Ignore already-released capture errors in synthetic test environments. */
      }
    }
    capturedEl = null
    capturedPointerId = null
  }

  function finishDrag(persist = true): void {
    cleanupDragListeners?.()
    cleanupDragListeners = null
    releaseCapture()
    if (activeSide.value !== null && persist) {
      persistPaneWidths(clampedWidths.value)
    }
    activeSide.value = null
  }

  function applyWidth(side: PaneSide, candidate: number, persist: boolean): void {
    const raw: PaneWidths = side === 'left'
      ? { left: candidate, right: storedRight.value }
      : { left: storedLeft.value, right: candidate }
    const next = clampPaneWidths(raw, viewportWidth.value, {
      leftVisible: viewportWidth.value >= LEFT_RESIZE_MIN_VIEWPORT,
      leftRail: options.isLeftRail(),
      rightDocked: options.isRightDocked(),
      activeSide: side,
    })
    if (side === 'left') {
      storedLeft.value = next.left
    } else {
      storedRight.value = next.right
    }
    if (persist) {
      persistPaneWidths({ left: storedLeft.value, right: storedRight.value })
    }
  }

  function startResize(side: PaneSide, event: PointerEvent): void {
    if (event.button !== 0 && event.pointerType === 'mouse') return
    finishDrag(false)
    event.preventDefault()

    activeSide.value = side
    dragStartX = event.clientX
    dragStartWidth = side === 'left' ? leftWidth.value : rightWidth.value

    if (event.currentTarget instanceof HTMLElement && typeof event.currentTarget.setPointerCapture === 'function') {
      try {
        event.currentTarget.setPointerCapture(event.pointerId)
        capturedEl = event.currentTarget
        capturedPointerId = event.pointerId
      } catch {
        capturedEl = null
        capturedPointerId = null
      }
    }

    const onPointerMove = (moveEvent: PointerEvent) => {
      const dx = moveEvent.clientX - dragStartX
      const candidate = side === 'left' ? dragStartWidth + dx : dragStartWidth - dx
      applyWidth(side, candidate, false)
    }

    const onPointerEnd = () => {
      finishDrag(true)
    }

    window.addEventListener('pointermove', onPointerMove)
    window.addEventListener('pointerup', onPointerEnd)
    window.addEventListener('pointercancel', onPointerEnd)

    cleanupDragListeners = () => {
      window.removeEventListener('pointermove', onPointerMove)
      window.removeEventListener('pointerup', onPointerEnd)
      window.removeEventListener('pointercancel', onPointerEnd)
    }
  }

  function stepResize(side: PaneSide, deltaPx: number): void {
    const base = side === 'left' ? leftWidth.value : rightWidth.value
    applyWidth(side, base + deltaPx, true)
  }

  function resetWidth(side: PaneSide): void {
    applyWidth(side, side === 'left' ? LEFT_DEFAULT_WIDTH : RIGHT_DEFAULT_WIDTH, true)
  }

  function setBound(side: PaneSide, bound: 'min' | 'max'): void {
    const target = side === 'left'
      ? (bound === 'min' ? LEFT_MIN_WIDTH : LEFT_MAX_WIDTH)
      : (bound === 'min' ? RIGHT_MIN_WIDTH : RIGHT_MAX_WIDTH)
    applyWidth(side, target, true)
  }

  function syncViewport(): void {
    if (typeof window !== 'undefined') {
      viewportWidth.value = window.innerWidth
    }
  }

  function dispose(): void {
    finishDrag(false)
  }

  if (getCurrentScope()) {
    onScopeDispose(dispose)
  }

  return {
    leftWidth,
    rightWidth,
    activeSide,
    viewportWidth,
    startResize,
    stepResize,
    resetWidth,
    setBound,
    syncViewport,
    dispose,
  }
}
