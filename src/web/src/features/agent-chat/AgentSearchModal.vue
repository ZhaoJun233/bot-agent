<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { ZbaAgentSearchHitView } from '../../api/zba'
import AppIcon from '../../shared/ui/AppIcon.vue'
import { useModalIsolation } from '../../shared/ui/modal-isolation'
import { rolloutKindLabel } from './transcript-groups'

const props = defineProps<{
  open: boolean
  query: string
  searchedQuery: string | null
  hits: readonly ZbaAgentSearchHitView[]
  searching: boolean
  disabled: boolean
}>()

const emit = defineEmits<{
  close: []
  'update:query': [value: string]
  search: []
  clear: []
  'select-hit': [hit: ZbaAgentSearchHitView]
}>()

const dialogRef = ref<HTMLElement | null>(null)
const inputRef = ref<HTMLInputElement | null>(null)

useModalIsolation(dialogRef, () => props.open)

watch(
  () => props.open,
  async (isOpen) => {
    if (!isOpen) return
    await nextTick()
    inputRef.value?.focus()
  }
)

function handleInput(event: Event): void {
  const target = event.target as HTMLInputElement
  emit('update:query', target.value)
}

function handleEnter(event: KeyboardEvent): void {
  if (event.isComposing || event.keyCode === 229) return
  event.preventDefault()
  if (props.query.trim() && !props.searching && !props.disabled) {
    emit('search')
  }
}

function onKeydown(event: KeyboardEvent): void {
  if (props.open && event.key === 'Escape') {
    event.preventDefault()
    emit('close')
  }
}

onMounted(() => {
  window.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown)
})
</script>

<template>
  <div
    v-if="props.open"
    class="dialog-backdrop agw-search-backdrop"
    data-testid="agent-search-backdrop"
    @click.self="emit('close')"
  >
    <div
      ref="dialogRef"
      class="dialog agw-search-dialog"
      role="dialog"
      aria-modal="true"
      aria-label="检索工作台会话历史"
      data-testid="agent-search-modal"
    >
      <div class="agw-search-head">
        <h2>检索历史会话</h2>
        <button
          type="button"
          class="agw-search-close"
          aria-label="关闭检索弹窗"
          data-testid="agent-search-close"
          @click="emit('close')"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>

      <div class="agw-search-bar" data-testid="wc-search-bar">
        <input
          ref="inputRef"
          :value="props.query"
          type="search"
          placeholder="输入关键词检索工作台会话记录…"
          :disabled="props.disabled || props.searching"
          data-testid="wc-search-input"
          @input="handleInput"
          @keydown.enter="handleEnter"
        />
        <button
          type="button"
          class="btn primary"
          :disabled="props.disabled || props.searching || !props.query.trim()"
          data-testid="wc-search-submit"
          @click="emit('search')"
        >
          检索
        </button>
        <button
          v-if="props.searchedQuery !== null"
          type="button"
          class="tonal"
          data-testid="wc-search-clear"
          @click="emit('clear')"
        >
          清除
        </button>
      </div>

      <div v-if="props.searchedQuery !== null" class="agw-search-results" data-testid="wc-search-results">
        <p class="agw-search-meta">
          搜索「{{ props.searchedQuery }}」命中 {{ props.hits.length }} 条：
        </p>

        <ul v-if="props.hits.length > 0" class="agw-hit-list">
          <li v-for="hit in props.hits" :key="hit.entryId">
            <button
              type="button"
              class="agw-hit-btn"
              :data-testid="`wc-search-hit-${hit.entryId}`"
              @click="emit('select-hit', hit)"
            >
              <strong class="agw-mono">{{ hit.sessionId }} · 第 {{ hit.seq }} 步（{{ rolloutKindLabel(hit.kind) }}）</strong>
              <span class="agw-hit-snippet">{{ hit.snippet }}</span>
            </button>
          </li>
        </ul>

        <p v-else class="agw-empty-hint">
          未找到匹配的工作台历史记录。
        </p>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* Ctrl+K 检索弹窗要求零迟滞、即按即出 */
.agw-search-backdrop,
.agw-search-dialog {
  animation: none;
}

.agw-search-dialog {
  width: min(620px, 100%);
  border-radius: var(--radius-lg);
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.agw-search-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.agw-search-head h2 {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
}

.agw-search-close {
  width: 32px;
  min-width: 32px;
  height: 32px;
  min-height: 32px;
  padding: 0;
  display: inline-grid;
  place-items: center;
  border: 1px solid var(--border);
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
}

.agw-search-bar {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}

.agw-search-bar input {
  flex: 1 1 240px;
  min-width: 0;
  min-height: var(--control-h);
  padding: 6px 10px;
  border: 1px solid var(--border-input);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--text);
  font-size: var(--text-body);
}

.agw-search-results {
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-height: 360px;
  overflow-y: auto;
}

.agw-search-meta,
.agw-empty-hint {
  margin: 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.agw-hit-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.agw-hit-btn {
  width: 100%;
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 4px;
  padding: 10px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--text);
  text-align: left;
  transition: border-color var(--duration-fast) var(--ease-out), background-color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-hit-btn:hover:not(:disabled) {
    border-color: var(--primary);
    background: var(--accent-tint);
  }
}

.agw-mono {
  font-family: var(--font-mono);
  font-size: var(--text-sm);
}

.agw-hit-snippet {
  font-size: var(--text-sm);
  color: var(--text-muted);
  line-height: 1.5;
  overflow-wrap: anywhere;
}
</style>
