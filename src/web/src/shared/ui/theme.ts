import { ref } from 'vue'

export type Theme = 'light' | 'dark' | 'paper' | 'graphite'
export const THEMES: readonly Theme[] = ['light', 'dark', 'paper', 'graphite'] as const
export const THEME_LABELS: Readonly<Record<Theme, string>> = {
  light: '暖纸紫韵',
  dark: '深邃午夜',
  paper: '素纸纯净',
  graphite: '深空石墨',
}

const storageKey = 'botagent-appearance'
const theme = ref<Theme>('light')
let initialized = false

export function isTheme(value: unknown): value is Theme {
  return value === 'light' || value === 'dark' || value === 'paper' || value === 'graphite'
}

/** Projects any of the 4 host presets onto the light/dark polarity expected by 2.0.2 plugin iframes. */
export function resolveColorScheme(value: Theme): 'light' | 'dark' {
  return value === 'dark' || value === 'graphite' ? 'dark' : 'light'
}

/** Appearance is the only persisted preference; session credentials stay in memory. */
export function useTheme() {
  function apply(value: Theme): void {
    theme.value = value
    if (typeof document !== 'undefined') document.documentElement.dataset.theme = value
  }
  function persist(value: Theme): void {
    try { localStorage.setItem(storageKey, value) } catch { /* Storage can be unavailable. */ }
  }
  if (!initialized) {
    initialized = true
    try {
      const saved = localStorage.getItem(storageKey)
      apply(isTheme(saved) ? saved : 'light')
    } catch { apply('light') }
  }
  function setTheme(next: Theme): void {
    apply(next)
    persist(next)
  }
  function toggle(): void {
    const next: Theme = theme.value === 'light'
      ? 'dark'
      : theme.value === 'dark'
        ? 'light'
        : theme.value === 'paper'
          ? 'graphite'
          : 'paper'
    setTheme(next)
  }
  function cycleTheme(): void {
    const index = THEMES.indexOf(theme.value)
    const next = THEMES[(index + 1) % THEMES.length] ?? 'light'
    setTheme(next)
  }
  return { theme, setTheme, toggle, cycleTheme }
}
