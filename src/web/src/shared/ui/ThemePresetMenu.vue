<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { THEME_LABELS, THEMES, type Theme, useTheme } from './theme'
import AppIcon from './AppIcon.vue'

const props = withDefaults(defineProps<{
  compact?: boolean
}>(), {
  compact: false,
})

const { theme, setTheme } = useTheme()
const open = ref(false)
const wrapRef = ref<HTMLElement | null>(null)

const swatches: Readonly<Record<Theme, { bg: string; accent: string }>> = {
  light: { bg: '#F6F2E9', accent: '#6E48D8' },
  dark: { bg: '#0D0E14', accent: '#8B6CF6' },
  paper: { bg: '#FFFFFF', accent: '#18181B' },
  graphite: { bg: '#161618', accent: '#D4D4D8' },
}

const currentLabel = computed(() => THEME_LABELS[theme.value])

function selectTheme(next: Theme): void {
  setTheme(next)
  open.value = false
}

function onGlobalClick(event: MouseEvent): void {
  if (!open.value || !wrapRef.value) return
  if (event.target instanceof Node && !wrapRef.value.contains(event.target)) {
    open.value = false
  }
}

function onGlobalKeydown(event: KeyboardEvent): void {
  if (open.value && event.key === 'Escape') {
    open.value = false
  }
}

onMounted(() => {
  window.addEventListener('click', onGlobalClick)
  window.addEventListener('keydown', onGlobalKeydown)
})

onBeforeUnmount(() => {
  window.removeEventListener('click', onGlobalClick)
  window.removeEventListener('keydown', onGlobalKeydown)
})
</script>

<template>
  <div ref="wrapRef" class="theme-preset-wrap">
    <button
      type="button"
      class="theme-preset-trigger"
      :class="{ 'is-compact': props.compact }"
      aria-haspopup="menu"
      :aria-expanded="open"
      :aria-label="`切换主题预设（当前：${currentLabel}）`"
      :title="`切换主题预设（当前：${currentLabel}）`"
      data-testid="theme-preset-trigger"
      @click="open = !open"
    >
      <span
        class="theme-swatch"
        :style="{ background: swatches[theme].bg, borderColor: swatches[theme].accent }"
        aria-hidden="true"
      />
      <span v-if="!props.compact" class="theme-preset-name">{{ currentLabel }}</span>
      <AppIcon name="chevron-down" :size="13" />
    </button>

    <div
      v-if="open"
      class="theme-preset-menu"
      role="menu"
      aria-label="选择主题预设"
      data-testid="theme-preset-menu"
    >
      <button
        v-for="item in THEMES"
        :key="item"
        type="button"
        role="menuitemradio"
        class="theme-preset-option"
        :aria-checked="theme === item"
        :class="{ 'is-selected': theme === item }"
        :data-testid="`theme-preset-${item}`"
        @click="selectTheme(item)"
      >
        <span
          class="theme-swatch"
          :style="{ background: swatches[item].bg, borderColor: swatches[item].accent }"
          aria-hidden="true"
        />
        <span class="theme-option-label">{{ THEME_LABELS[item] }}</span>
        <AppIcon v-if="theme === item" name="check" :size="14" />
      </button>
    </div>
  </div>
</template>

<style scoped>
.theme-preset-wrap {
  position: relative;
  display: inline-flex;
  align-items: stretch;
  height: 100%;
}

.theme-preset-trigger {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  min-width: 34px;
  min-height: 32px;
  height: 100%;
  padding: 0 9px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  white-space: nowrap;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.theme-preset-trigger.is-compact {
  padding: 0 8px;
}

.theme-swatch {
  width: 11px;
  height: 11px;
  border: 2px solid currentColor;
  flex: none;
  display: inline-block;
}

.theme-preset-menu {
  position: absolute;
  top: calc(100% + 1px);
  right: 0;
  z-index: 40;
  min-width: 148px;
  border: 1px solid var(--border);
  background: var(--surface);
  display: flex;
  flex-direction: column;
  transform-origin: top right;
  animation: preset-pop var(--duration-fast) var(--ease-out);
}

@keyframes preset-pop {
  from { opacity: 0; transform: scale(0.96); }
  to { opacity: 1; transform: scale(1); }
}

.theme-preset-option {
  width: 100%;
  min-height: 34px;
  padding: 6px 10px;
  display: flex;
  align-items: center;
  gap: 8px;
  border: 0;
  border-bottom: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-size: var(--text-sm);
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.theme-preset-option:last-child {
  border-bottom: 0;
}

.theme-preset-option.is-selected {
  background: var(--accent-wash);
  color: var(--accent-deep);
  font-weight: 600;
}

.theme-option-label {
  flex: 1 1 auto;
}

@media (hover: hover) and (pointer: fine) {
  .theme-preset-trigger:hover:not(:disabled),
  .theme-preset-option:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text);
  }
}
</style>
