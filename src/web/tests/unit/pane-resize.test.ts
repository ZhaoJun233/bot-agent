import { afterEach, describe, expect, it, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import {
  CENTER_MIN_WIDTH,
  clampPaneWidths,
  LEFT_DEFAULT_WIDTH,
  LEFT_MAX_WIDTH,
  LEFT_MIN_WIDTH,
  PANE_RESIZER_WIDTH,
  PANE_WIDTHS_STORAGE_KEY,
  RIGHT_DEFAULT_WIDTH,
  RIGHT_MAX_WIDTH,
  RIGHT_MIN_WIDTH,
  usePaneResize,
} from '../../src/features/agent-chat/use-pane-resize'
import PaneResizer from '../../src/features/agent-chat/PaneResizer.vue'

afterEach(() => {
  localStorage.clear()
  vi.restoreAllMocks()
})

describe('clampPaneWidths & usePaneResize', () => {
  it('clamps individual pane bounds [210, 440] and [280, 600]', () => {
    expect(
      clampPaneWidths({ left: 100, right: 900 }, 1920, { leftVisible: true, leftRail: false, rightDocked: true })
    ).toEqual({ left: LEFT_MIN_WIDTH, right: RIGHT_MAX_WIDTH })

    expect(
      clampPaneWidths({ left: 800, right: 100 }, 1920, { leftVisible: true, leftRail: false, rightDocked: true })
    ).toEqual({ left: LEFT_MAX_WIDTH, right: RIGHT_MIN_WIDTH })
  })

  it('protects >= 420px center reading width and 2px resizers when left + right panes exceed viewport', () => {
    const narrow = clampPaneWidths(
      { left: 420, right: 550 },
      1180,
      { leftVisible: true, leftRail: false, rightDocked: true, activeSide: 'right' }
    )
    const totalResizers = 2 * PANE_RESIZER_WIDTH
    expect(narrow.left + narrow.right + totalResizers).toBeLessThanOrEqual(1180 - CENTER_MIN_WIDTH)
    expect(1180 - narrow.left - narrow.right - totalResizers).toBeGreaterThanOrEqual(CENTER_MIN_WIDTH)
  })

  it('persists only non-sensitive widths to botagent.ui.agentPaneWidths.v1 and survives invalid storage', () => {
    localStorage.setItem(PANE_WIDTHS_STORAGE_KEY, '{"left": 310, "right": 420}')
    const origWidth = window.innerWidth
    Object.defineProperty(window, 'innerWidth', { value: 1600, writable: true, configurable: true })
    try {
      const state = usePaneResize({ isLeftRail: () => false, isRightDocked: () => true })
      expect(state.leftWidth.value).toBe(310)
      expect(state.rightWidth.value).toBe(420)

      state.stepResize('left', 32)
      expect(state.leftWidth.value).toBe(342)
      expect(JSON.parse(localStorage.getItem(PANE_WIDTHS_STORAGE_KEY) || '{}')).toEqual({
        left: 342,
        right: 420,
      })

      state.resetWidth('left')
      expect(state.leftWidth.value).toBe(LEFT_DEFAULT_WIDTH)

      state.dispose()

      localStorage.setItem(PANE_WIDTHS_STORAGE_KEY, 'not-json')
      const fallback = usePaneResize({ isLeftRail: () => false, isRightDocked: () => true })
      expect(fallback.leftWidth.value).toBe(LEFT_DEFAULT_WIDTH)
      expect(fallback.rightWidth.value).toBe(RIGHT_DEFAULT_WIDTH)
      fallback.dispose()
    } finally {
      Object.defineProperty(window, 'innerWidth', { value: origWidth, writable: true, configurable: true })
    }
  })
})

describe('PaneResizer.vue', () => {
  it('supports keyboard ArrowLeft/Right, Shift step, Home/End bounds, double-click reset, and ARIA separator semantics', async () => {
    const wrapper = mount(PaneResizer, {
      props: {
        side: 'left',
        value: 264,
        min: LEFT_MIN_WIDTH,
        max: LEFT_MAX_WIDTH,
        dragging: false,
        testId: 'agent-left-resizer',
        label: '调整左侧栏宽度',
      },
    })

    const sep = wrapper.get('[data-testid="agent-left-resizer"]')
    expect(sep.attributes('role')).toBe('separator')
    expect(sep.attributes('aria-orientation')).toBe('vertical')
    expect(sep.attributes('aria-valuenow')).toBe('264')

    await sep.trigger('keydown', { key: 'ArrowRight' })
    await sep.trigger('keydown', { key: 'ArrowLeft', shiftKey: true })
    await sep.trigger('keydown', { key: 'Home' })
    await sep.trigger('keydown', { key: 'End' })
    await sep.trigger('dblclick')

    expect(wrapper.emitted('step')).toEqual([[16], [-48]])
    expect(wrapper.emitted('bound')).toEqual([['min'], ['max']])
    expect(wrapper.emitted('reset')).toEqual([[]])
    wrapper.unmount()
  })
})
