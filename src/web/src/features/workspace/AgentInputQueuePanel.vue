<script setup lang="ts">
import { ref } from 'vue'
import type { ZbaAgentInputView } from '../../api/zba'
import { inputKindLabel } from './transcript-groups'

const props = defineProps<{
  items: ZbaAgentInputView[]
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

function moveItem(index: number, delta: -1 | 1): void {
  const nextIndex = index + delta
  if (nextIndex < 0 || nextIndex >= props.items.length) return
  const ordered = props.items.map((item) => item.inputId)
  const [moved] = ordered.splice(index, 1)
  if (!moved) return
  ordered.splice(nextIndex, 0, moved)
  emit('reorder', ordered)
}

function resetEditing(): void {
  cancelEdit()
}

defineExpose({ resetEditing })
</script>

<template>
  <section class="wc-queue-panel" data-testid="wc-queue-panel">
    <div class="wc-subhead">
      <strong>待处理输入队列</strong>
      <span class="badge">{{ items.length }}</span>
    </div>
    <ul v-if="items.length > 0" class="wc-queue-list">
      <li
        v-for="(item, index) in items"
        :key="item.inputId"
        class="wc-queue-item"
        :data-testid="`wc-queue-item-${item.inputId}`"
      >
        <div class="wc-queue-meta">
          <span class="wc-kind-pill" :class="`wc-kind--${item.kind}`">{{ inputKindLabel(item.kind) }}</span>
          <span class="muted">#{{ item.sortOrder }} · {{ item.sourceKind }}</span>
        </div>

        <div v-if="editingId === item.inputId" class="wc-queue-edit">
          <input
            v-model="editingText"
            type="text"
            :disabled="disabled || !canWrite"
            :data-testid="`wc-queue-edit-input-${item.inputId}`"
          />
          <div class="wc-btn-row">
            <button
              type="button"
              class="btn primary"
              :disabled="disabled || !canWrite || !editingText.trim()"
              :data-testid="`wc-queue-edit-save-${item.inputId}`"
              @click="saveEdit(item.inputId)"
            >
              保存
            </button>
            <button type="button" class="tonal" :disabled="disabled" @click="cancelEdit">取消</button>
          </div>
        </div>
        <p v-else class="wc-queue-text">{{ item.text }}</p>

        <div v-if="canWrite && editingId !== item.inputId" class="wc-btn-row">
          <button
            type="button"
            class="tonal"
            :disabled="disabled"
            :data-testid="`wc-queue-edit-${item.inputId}`"
            @click="startEdit(item)"
          >
            编辑
          </button>
          <button
            v-if="item.kind === 'followup'"
            type="button"
            class="tonal"
            :disabled="disabled"
            :data-testid="`wc-queue-promote-${item.inputId}`"
            @click="emit('promote', item.inputId)"
          >
            升为 Steer
          </button>
          <button
            type="button"
            class="tonal"
            :disabled="disabled || index === 0"
            :data-testid="`wc-queue-up-${item.inputId}`"
            @click="moveItem(index, -1)"
          >
            上移
          </button>
          <button
            type="button"
            class="tonal"
            :disabled="disabled || index === items.length - 1"
            :data-testid="`wc-queue-down-${item.inputId}`"
            @click="moveItem(index, 1)"
          >
            下移
          </button>
          <button
            type="button"
            class="danger"
            :disabled="disabled"
            :data-testid="`wc-queue-delete-${item.inputId}`"
            @click="emit('delete', item.inputId)"
          >
            删除
          </button>
        </div>
      </li>
    </ul>
    <p v-else class="muted wc-empty-hint">队列为空；运行中可追加 Steer（优先引导）或 FollowUp（收尾续跑）。</p>
  </section>
</template>

<style scoped>
.wc-queue-panel {
  border: 1px solid var(--border);
  border-radius: var(--radius);
  padding: 8px 10px;
  background: var(--surface);
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.wc-subhead {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.wc-queue-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wc-queue-item {
  border: 1px solid var(--border-subtle);
  border-radius: var(--radius-sm);
  padding: 6px 8px;
  background: var(--surface-muted);
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.wc-queue-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  font-size: var(--text-xs);
}

.wc-kind-pill {
  display: inline-block;
  padding: 2px 6px;
  border-radius: var(--radius-sm);
  font-weight: 600;
  background: var(--neutral-bg);
  color: var(--neutral-text);
}

.wc-kind--steer {
  background: var(--warn-bg);
  color: var(--warn-text);
}

.wc-kind--followup {
  background: var(--accent);
  color: var(--on-accent);
}

.wc-queue-text {
  margin: 0;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  font-size: var(--text-sm);
}

.wc-queue-edit {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wc-queue-edit input {
  width: 100%;
  box-sizing: border-box;
  padding: 6px 8px;
  border-radius: var(--radius-sm);
  border: 1px solid var(--border-input);
  background: var(--surface);
  color: var(--text);
}

.wc-btn-row {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.wc-empty-hint {
  margin: 0;
  font-size: var(--text-xs);
}
</style>
