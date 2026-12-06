<script setup lang="ts">
import type { AgentDraftConfig, ExecutionTargetOption } from './use-agent-session-store'

const props = defineProps<{
  draftConfig: AgentDraftConfig
  executionTargets: readonly ExecutionTargetOption[]
  busy: boolean
}>()

const emit = defineEmits<{
  'create-empty': []
}>()

function targetOptionText(target: ExecutionTargetOption): string {
  if (target.kind === 'local') return target.label
  const onlineText = target.connected ? '在线' : '离线'
  const apiText = target.apiEnabled ? '已授权' : '未启用'
  return `${target.label} · ${onlineText} · ${apiText}`
}
</script>

<template>
  <section class="agw-draft-bar" aria-label="草稿新会话参数" data-testid="agent-draft-bar">
    <div class="agw-draft-grid">
      <label class="agw-draft-field">
        <span>执行节点</span>
        <select
          v-model="props.draftConfig.targetId"
          :disabled="props.busy"
          data-testid="agent-draft-target"
        >
          <option
            v-for="target in props.executionTargets"
            :key="target.targetId"
            :value="target.targetId"
          >
            {{ targetOptionText(target) }}
          </option>
        </select>
      </label>

      <label class="agw-draft-field">
        <span>工作目录</span>
        <input
          v-model="props.draftConfig.cwd"
          type="text"
          placeholder="工作目录 cwd（可选）"
          :disabled="props.busy"
          data-testid="agent-draft-cwd"
        />
      </label>

      <label class="agw-draft-field">
        <span>模型配置</span>
        <input
          v-model="props.draftConfig.modelProfileId"
          type="text"
          placeholder="模型配置（可选）"
          :disabled="props.busy"
          data-testid="agent-draft-model"
        />
      </label>

      <label class="agw-draft-field agw-draft-title-field">
        <span>会话标题</span>
        <input
          v-model="props.draftConfig.title"
          type="text"
          placeholder="会话标题（可选，缺省取首句）"
          :disabled="props.busy"
          data-testid="wc-new-title"
        />
      </label>

      <div class="agw-draft-actions">
        <button
          type="button"
          class="tonal"
          :disabled="props.busy"
          data-testid="wc-create-session"
          @click="emit('create-empty')"
        >
          直接创建空会话
        </button>
      </div>
    </div>
  </section>
</template>

<style scoped>
.agw-draft-bar {
  padding: 10px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-md);
  background: var(--surface-muted);
  min-width: 0;
}

.agw-draft-grid {
  display: grid;
  grid-template-columns: minmax(210px, 1.35fr) minmax(150px, 1fr) minmax(140px, 1fr);
  gap: 8px 10px;
  align-items: end;
  min-width: 0;
}

.agw-draft-title-field {
  grid-column: 1 / 3;
}

.agw-draft-field {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}

.agw-draft-field > span {
  font-size: var(--text-sm);
  font-weight: 500;
  color: var(--text-muted);
}

.agw-draft-field input,
.agw-draft-field select {
  width: 100%;
  min-width: 0;
  min-height: var(--control-h);
  padding: 6px 10px;
  border: 1px solid var(--border-input);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--text);
  font-size: var(--text-sm);
  box-sizing: border-box;
}

.agw-draft-actions {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  min-width: 0;
}

.agw-draft-actions button {
  width: 100%;
  min-height: var(--control-h);
  white-space: nowrap;
}

@media (max-width: 720px) {
  .agw-draft-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }

  .agw-draft-title-field {
    grid-column: 1 / -1;
  }

  .agw-draft-actions {
    grid-column: 1 / -1;
    justify-content: flex-start;
  }

  .agw-draft-actions button {
    width: auto;
  }
}

@media (max-width: 480px) {
  .agw-draft-grid {
    grid-template-columns: 1fr;
  }
}
</style>
