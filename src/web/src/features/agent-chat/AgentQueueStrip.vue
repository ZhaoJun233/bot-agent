<script setup lang="ts">
import { ref } from 'vue'
import type { ZbaAgentInputView } from '../../api/zba'
import { inputKindLabel } from './transcript-groups'

const props = defineProps<{
  items: readonly ZbaAgentInputView[]
  canWrite: boolean
  disabled: boolean
}>()

const emit = defineEmits<{
  edit: [inputId: string, text: string]
  promote: [inputId: string]
  reorder: [orderedInputIds: string[]]
  delete: [inputId: string]
}>()

const editingId = ref<string | null>(null)
const editingText = ref('')

function startEdit(item: ZbaAgentInputView): void {
  editingId.value = item.inputId
  editingText.value = item.text
}

function cancelEdit(): void {
  editingId.value = null
  editingText.value = ''
}

function saveEdit(inputId: string): void {
  const trimmed = editingText.value.trim()
  if (!trimmed) return
  emit('edit', inputId, trimmed)
  cancelEdit()
}

function handleEditKeydown(event: KeyboardEvent, inputId: string): void {
  if (event.key === 'Escape') {
    event.preventDefault()
    cancelEdit()
    return
  }
  if (event.key !== 'Enter') return
  if (event.isComposing || event.keyCode === 229) return
  event.preventDefault()
  saveEdit(inputId)
}

function moveItem(index: number, delta: -1 | 1): void {
  const nextIndex = index + delta
  if (nextIndex < 0 || nextIndex >= props.items.length) return
  const ordered = props.items.map((item) => item.inputId)
  const [moved] = ordered.splice(index, 1)
  if (!moved) return
  ordered.splice(nextIndex, 0, moved)
  emit('reorder', ordered)
}

function sourceKindLabel(source: string): string {
  switch (source) {
    case 'web': return '工作台'
    case 'wake': return '外部唤醒'
    default: return source
  }
}

function resetEditing(): void {
  cancelEdit()
}

defineExpose({ resetEditing })
</script>

<template>
  <section
    v-if="props.items.length > 0"
    class="agw-queue-strip"
    aria-label="待处理输入队列"
    data-testid="wc-queue-panel"
  >
    <div class="agw-queue-head">
      <span class="agw-queue-title">待处理队列</span>
      <span class="agw-queue-count">{{ props.items.length }} 项</span>
    </div>

    <ul class="agw-queue-list">
      <li
        v-for="(item, index) in props.items"
        :key="item.inputId"
        class="agw-queue-item"
        :data-testid="`wc-queue-item-${item.inputId}`"
      >
        <div class="agw-queue-row">
          <div class="agw-queue-meta">
            <span class="agw-queue-kind" :data-kind="item.kind">{{ inputKindLabel(item.kind) }}</span>
            <span class="agw-queue-seq">#{{ item.sortOrder }} · {{ sourceKindLabel(item.sourceKind) }}</span>
          </div>

          <div v-if="editingId === item.inputId" class="agw-queue-edit">
            <input
              v-model="editingText"
              type="text"
              :disabled="props.disabled || !props.canWrite"
              :data-testid="`wc-queue-edit-input-${item.inputId}`"
              @keydown="handleEditKeydown($event, item.inputId)"
            />
            <div class="agw-queue-actions">
              <button
                type="button"
                class="btn primary"
                :disabled="props.disabled || !props.canWrite || !editingText.trim()"
                :data-testid="`wc-queue-edit-save-${item.inputId}`"
                @click="saveEdit(item.inputId)"
              >
                保存
              </button>
              <button
                type="button"
                class="tonal"
                :disabled="props.disabled"
                @click="cancelEdit"
              >
                取消
              </button>
            </div>
          </div>

          <p v-else class="agw-queue-text">{{ item.text }}</p>
        </div>

        <div v-if="props.canWrite && editingId !== item.inputId" class="agw-queue-actions">
          <button
            type="button"
            class="agw-queue-act"
            :disabled="props.disabled"
            :data-testid="`wc-queue-edit-${item.inputId}`"
            @click="startEdit(item)"
          >
            编辑
          </button>
          <button
            v-if="item.kind === 'followup'"
            type="button"
            class="agw-queue-act"
            :disabled="props.disabled"
            :data-testid="`wc-queue-promote-${item.inputId}`"
            @click="emit('promote', item.inputId)"
          >
            升为优先插队
          </button>
          <button
            type="button"
            class="agw-queue-act"
            :disabled="props.disabled || index === 0"
            :data-testid="`wc-queue-up-${item.inputId}`"
            @click="moveItem(index, -1)"
          >
            上移
          </button>
          <button
            type="button"
            class="agw-queue-act"
            :disabled="props.disabled || index === props.items.length - 1"
            :data-testid="`wc-queue-down-${item.inputId}`"
            @click="moveItem(index, 1)"
          >
            下移
          </button>
          <button
            type="button"
            class="agw-queue-act agw-queue-act--danger"
            :disabled="props.disabled"
            :data-testid="`wc-queue-delete-${item.inputId}`"
            @click="emit('delete', item.inputId)"
          >
            删除
          </button>
        </div>
      </li>
    </ul>
  </section>
</template>

<style scoped>
.agw-queue-strip {
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding: 4px 12px;
  border: 0;
  border-radius: 0;
  background: transparent;
  min-width: 0;
}

.agw-queue-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  font-size: var(--text-sm);
  line-height: 1.25;
}

.agw-queue-title {
  font-weight: 600;
  color: var(--text);
}

.agw-queue-count,
.agw-queue-seq {
  color: var(--text-muted);
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-queue-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.agw-queue-item {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 2px 10px;
  padding: 3px 0;
  border-bottom: 1px solid var(--border-subtle);
  min-width: 0;
}

.agw-queue-item:last-child {
  border-bottom: 0;
  padding-bottom: 1px;
}

.agw-queue-row {
  flex: 1 1 240px;
  min-width: 0;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 4px 8px;
}

.agw-queue-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  font-size: var(--text-sm);
  line-height: 1.25;
}

.agw-queue-kind {
  padding: 1px 6px;
  border: 0;
  border-radius: var(--radius-sm);
  background: var(--neutral-bg);
  color: var(--neutral-text);
  font-weight: 600;
}

.agw-queue-kind[data-kind="steer"] {
  background: var(--warn-bg);
  color: var(--warn-text);
}

.agw-queue-kind[data-kind="followup"] {
  background: var(--accent-soft);
  color: var(--accent-deep);
}

.agw-queue-text {
  margin: 0;
  min-width: 0;
  flex: 1 1 180px;
  font-size: var(--text-sm);
  color: var(--text);
  line-height: 1.35;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.agw-queue-edit {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.agw-queue-edit input {
  width: 100%;
  min-width: 0;
  min-height: var(--control-sm);
  padding: 5px 8px;
  border: 1px solid var(--border-input);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--text);
  font-size: var(--text-sm);
  box-sizing: border-box;
}

.agw-queue-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 4px;
}

.agw-queue-actions button {
  min-height: var(--control-sm);
  padding-inline: 10px;
  font-size: var(--text-sm);
}

.agw-queue-actions .agw-queue-act {
  min-height: 26px;
  padding: 2px 6px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  transition: background-color var(--duration-fast) var(--ease), color var(--duration-fast) var(--ease);
}

@media (hover: hover) and (pointer: fine) {
  .agw-queue-actions .agw-queue-act:hover:not(:disabled) {
    background: var(--surface);
    color: var(--text);
  }

  .agw-queue-actions .agw-queue-act--danger:hover:not(:disabled) {
    background: var(--bad-bg);
    color: var(--bad-text);
  }
}
</style>
