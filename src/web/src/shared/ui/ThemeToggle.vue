<script setup lang="ts">
import { computed } from 'vue'
import AppIcon from './AppIcon.vue'
import { resolveColorScheme, THEME_LABELS, useTheme } from './theme'

const props = withDefaults(defineProps<{
  testId?: string
}>(), {
  testId: 'theme-toggle',
})

const { theme, toggle } = useTheme()
const scheme = computed(() => resolveColorScheme(theme.value))
const label = computed(() => (scheme.value === 'light' ? '切换到深色主题' : '切换到浅色主题'))
const titleText = computed(() => `${label.value}（当前：${THEME_LABELS[theme.value]}）`)
</script>

<template>
  <button
    type="button"
    class="theme-toggle"
    :data-testid="props.testId"
    :aria-label="label"
    :title="titleText"
    @click="toggle"
  >
    <AppIcon :name="scheme === 'light' ? 'moon' : 'sun'" :size="16" />
  </button>
</template>
