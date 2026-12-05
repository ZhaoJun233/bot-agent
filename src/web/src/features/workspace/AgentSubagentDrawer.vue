<script setup lang="ts">
import { reactive } from 'vue'
import type { ZbaSubagentAction, ZbaSubagentSummary } from '../../api/zba'
import { stateName } from '../../shared/friendly'

const props = defineProps<{
  open: boolean
  items: ZbaSubagentSummary[]
  includeArchived: boolean
  canWrite: boolean
  disabled: boolean
}>()

const emit = defineEmits<{
  close: []
  refresh: []
  'update:includeArchived': [value: boolean]
  control: [childId: string, action: ZbaSubagentAction, text?: string]
}>()

const drafts = reactive<Record<string, string>>({})

function invoke(childId: string, action: ZbaSubagentAction): void {
  const text = (drafts[childId] ?? '').trim()
  if ((action === 'send' || action === 'followup' || action === 'steer') && !text) return
  emit('control', childId, action, text || undefined)
  if (action === 'send' || action === 'followup' || action === 'steer') {
    drafts[childId] = ''
  }
}

function clearDrafts(): void {
  for (const key of Object.keys(drafts)) {
    delete drafts[key]
  }
}

defineExpose({ clearDrafts })
</script>

<template>
  <section v-if="open" class="wc-subagent-drawer" data-testid="wc-subagent-drawer">
    <div class="wc-drawer-head">
      <div class="wc-drawer-title">
        <strong>1 层异步子代理</strong>
        <span class="muted">仅限 workspace:owner 根会话；不可二次派生，绝无 IM 外发权</span>
      </div>
      <div class="wc-drawer-tools">
        <label class="wc-check-inline">
          <input
            type="checkbox"
            :checked="includeArchived"
            data-testid="wc-sub-include-archived"
            @change="emit('update:includeArchived', ($event.target as HTMLInputElement).checked)"
          />
          显示已归档
        </label>
        <button type="button" class="tonal" :disabled="disabled" data-testid="wc-sub-refresh" @click="emit('refresh')">刷新</button>
        <button type="button" class="tonal" data-testid="wc-sub-close" @click="emit('close')">收起</button>
      </div>
    </div>

    <ul v-if="items.length > 0" class="wc-sub-list">
      <li
        v-for="sub in items"
        :key="sub.childSessionId"
        class="wc-sub-card"
        :data-testid="`wc-sub-card-${sub.childSessionId}`"
      >
        <div class="wc-sub-top">
          <strong>{{ sub.title }}</strong>
          <span class="badge" :data-testid="`wc-sub-state-${sub.childSessionId}`">{{ stateName(sub.state) }}</span>
        </div>
        <div class="wc-sub-meta muted">
          <span>ID: {{ sub.childSessionId }}</span>
          <span v-if="sub.modelProfileId"> · 模型: {{ sub.modelProfileId }}</span>
          <span> · 上下文: {{ sub.inheritContext ? '已继承' : '隔离' }}</span>
          <span> · 最近汇报 seq={{ sub.lastReportSeq }}</span>
        </div>
        <div class="wc-sub-tools">
          <span class="muted">授权工具：</span>
          <span v-for="tool in sub.delegatedTools" :key="tool" class="wc-tool-chip">{{ tool }}</span>
          <span v-if="sub.delegatedTools.length === 0" class="muted">只读默认子集</span>
        </div>
        <div v-if="canWrite" class="wc-sub-controls">
          <input
            v-model="drafts[sub.childSessionId]"
            type="text"
            placeholder="给子代理发送指令或 Steer…"
            :disabled="disabled || sub.state === 'archived'"
            :data-testid="`wc-sub-input-${sub.childSessionId}`"
          />
          <div class="wc-btn-row">
            <button
              type="button"
              class="btn primary"
              :disabled="disabled || sub.state === 'archived' || !(drafts[sub.childSessionId] ?? '').trim()"
              :data-testid="`wc-sub-send-${sub.childSessionId}`"
              @click="invoke(sub.childSessionId, 'send')"
            >
              发送
            </button>
            <button
              type="button"
              class="tonal"
              :disabled="disabled || sub.state === 'archived' || !(drafts[sub.childSessionId] ?? '').trim()"
              :data-testid="`wc-sub-steer-${sub.childSessionId}`"
              @click="invoke(sub.childSessionId, 'steer')"
            >
              引导
            </button>
            <button
              type="button"
              class="tonal"
              :disabled="disabled || sub.state === 'archived'"
              :data-testid="`wc-sub-stop-${sub.childSessionId}`"
              @click="invoke(sub.childSessionId, 'stop')"
            >
              停止
            </button>
            <button
              type="button"
              class="danger"
              :disabled="disabled || sub.state === 'archived'"
              :data-testid="`wc-sub-archive-${sub.childSessionId}`"
              @click="invoke(sub.childSessionId, 'archive')"
            >
              归档
            </button>
          </div>
        </div>
      </li>
    </ul>
    <p v-else class="muted wc-sub-empty">当前根会话尚未派生子代理（可由 Agent 通过 `spawn_agent` 工具发起）。</p>
  </section>
</template>

<style scoped>
.wc-subagent-drawer {
  border: 1px solid var(--border);
  border-radius: var(--radius);
  padding: 10px;
  background: var(--surface-muted);
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}

.wc-drawer-head {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  align-items: flex-start;
  gap: 8px;
}

.wc-drawer-title {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.wc-drawer-title span {
  font-size: var(--text-xs);
}

.wc-drawer-tools {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}

.wc-check-inline {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: var(--text-xs);
}

.wc-sub-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.wc-sub-card {
  border: 1px solid var(--border);
  border-radius: var(--radius-sm);
  padding: 8px;
  background: var(--surface);
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.wc-sub-top {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  align-items: center;
  gap: 6px;
}

.wc-sub-meta,
.wc-sub-tools {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
  font-size: var(--text-xs);
  overflow-wrap: anywhere;
}

.wc-tool-chip {
  font-family: var(--font-mono);
  font-size: var(--text-xs);
  padding: 1px 6px;
  border-radius: var(--radius-sm);
  background: var(--accent);
  color: var(--on-accent);
}

.wc-sub-controls {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wc-sub-controls input {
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

.wc-sub-empty {
  margin: 0;
  font-size: var(--text-xs);
}
</style>
