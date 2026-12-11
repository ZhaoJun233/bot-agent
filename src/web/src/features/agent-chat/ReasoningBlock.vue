<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import AppIcon from '../../shared/ui/AppIcon.vue'

const props = withDefaults(defineProps<{
  text: string
  streaming?: boolean
  durationMs?: number | null
  startedAtMs?: number | null
  truncated?: boolean
  entrySeq?: number | null
  pinned?: boolean | null
}>(), {
  streaming: false,
  durationMs: null,
  startedAtMs: null,
  truncated: false,
  entrySeq: null,
  pinned: null,
})

const emit = defineEmits<{
  'toggle-pin': [open: boolean]
}>()

const localPinned = ref<boolean | null>(null)
const tickNow = ref(Date.now())
let timerId: ReturnType<typeof setInterval> | null = null

const effectivePinned = computed<boolean | null>(() =>
  props.pinned !== null ? props.pinned : localPinned.value
)

const isOpen = computed<boolean>(() => {
  if (effectivePinned.value !== null) {
    return effectivePinned.value
  }
  return props.streaming
})

function syncTimer(active: boolean): void {
  if (timerId !== null) {
    clearInterval(timerId)
    timerId = null
  }
  if (active) {
    tickNow.value = Date.now()
    timerId = setInterval(() => {
      tickNow.value = Date.now()
    }, 100)
  }
}

watch(
  () => props.streaming,
  (streaming) => {
    syncTimer(streaming)
  },
  { immediate: true }
)

onBeforeUnmount(() => {
  syncTimer(false)
})

const durationLabel = computed<string>(() => {
  if (props.durationMs !== null && props.durationMs >= 0) {
    return `${(props.durationMs / 1000).toFixed(1)}s`
  }
  if (props.streaming && props.startedAtMs !== null) {
    const elapsed = Math.max(0, tickNow.value - props.startedAtMs)
    return `${(elapsed / 1000).toFixed(1)}s`
  }
  return ''
})

const summaryText = computed<string>(() => {
  const parts: string[] = [props.streaming ? '正在思考' : '思考过程']
  if (durationLabel.value) parts.push(durationLabel.value)
  if (props.entrySeq !== null) parts.push(`第 ${props.entrySeq} 步`)
  if (props.truncated) parts.push('已截断')
  return parts.join(' · ')
})

function handleToggle(): void {
  const nextOpen = !isOpen.value
  if (props.pinned === null) {
    localPinned.value = nextOpen
  }
  emit('toggle-pin', nextOpen)
}
</script>

<template>
  <div
    class="agw-reasoning-strip"
    :class="{ 'is-streaming': props.streaming, 'is-open': isOpen }"
    data-testid="wc-reasoning-block"
  >
    <button
      type="button"
      class="agw-reasoning-toggle"
      :aria-expanded="isOpen"
      data-testid="wc-reasoning-toggle"
      @click="handleToggle"
    >
      <span class="agw-reasoning-left">
        <span class="agw-reasoning-caret" aria-hidden="true">
          <AppIcon :name="isOpen ? 'chevron-down' : 'chevron-right'" :size="13" />
        </span>
        <span v-if="props.streaming" class="agw-reasoning-pulse" aria-hidden="true" />
        <AppIcon v-else name="brain" :size="13" />
        <span class="agw-reasoning-title">{{ summaryText }}</span>
      </span>
      <span class="agw-reasoning-action">{{ isOpen ? '收起' : '展开' }}</span>
    </button>

    <div v-if="isOpen" class="agw-reasoning-body" data-testid="wc-reasoning-body">
      <pre class="agw-reasoning-pre">{{ props.text }}<span v-if="props.streaming" class="agw-stream-cursor" aria-hidden="true" /></pre>
    </div>
  </div>
</template>

<style scoped>
.agw-reasoning-strip {
  width: 100%;
  min-width: 0;
  border-bottom: 1px solid var(--border);
  background: var(--bg);
}

.agw-reasoning-toggle {
  width: 100%;
  min-height: 32px;
  padding: 5px 16px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: 12px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-reasoning-toggle:hover:not(:disabled) {
    background: var(--surface);
    color: var(--text);
  }
}

.agw-reasoning-left {
  flex: 1 1 auto;
  min-width: 0;
  display: inline-flex;
  align-items: center;
  gap: 7px;
}

.agw-reasoning-caret {
  flex: none;
  display: inline-flex;
  color: var(--text-soft);
}

.agw-reasoning-title {
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.agw-reasoning-strip.is-streaming .agw-reasoning-title {
  color: var(--text);
  font-weight: 600;
}

.agw-reasoning-pulse {
  width: 7px;
  height: 7px;
  flex: none;
  background: var(--primary);
  animation: agw-reason-pulse 1s var(--ease-in-out) infinite;
}

@keyframes agw-reason-pulse {
  0%, 100% { opacity: 1; }
  50% { opacity: 0.3; }
}

.agw-reasoning-action {
  flex: none;
  font-size: 11.5px;
  color: var(--text-soft);
}

.agw-reasoning-body {
  border-top: 1px solid var(--border-subtle);
  border-left: 3px solid var(--primary);
  background: var(--surface);
  padding: 9px 16px 11px 21px;
  min-width: 0;
}

.agw-reasoning-pre {
  margin: 0;
  max-height: 240px;
  overflow-y: auto;
  font-family: var(--font-mono);
  font-size: 12px;
  line-height: 1.55;
  color: var(--text-muted);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.agw-stream-cursor {
  display: inline-block;
  width: 6px;
  height: 13px;
  vertical-align: text-bottom;
  margin-left: 2px;
  background: var(--primary);
  animation: agw-reason-blink 0.9s steps(2, start) infinite;
}

@keyframes agw-reason-blink {
  to { visibility: hidden; }
}

@media (prefers-reduced-motion: reduce) {
  .agw-reasoning-pulse,
  .agw-stream-cursor {
    animation: none;
  }
}
</style>
