<script setup lang="ts">
import { computed, ref } from 'vue'
import type { ZbaWorkspaceApprovalMode } from '../../api/zba'
import type { AgentDraftConfig, ExecutionTargetOption } from './use-agent-session-store'

const props = withDefaults(defineProps<{
  draftConfig: AgentDraftConfig
  executionTargets: readonly ExecutionTargetOption[]
  busy: boolean
  workspaceDefaultApprovalMode?: ZbaWorkspaceApprovalMode
}>(), {
  workspaceDefaultApprovalMode: 'tool_level',
})

const emit = defineEmits<{
  'create-empty': []
}>()

const extraOpen = ref(false)

const selectedApprovalMode = computed<ZbaWorkspaceApprovalMode>(
  () => props.draftConfig.approvalMode ?? props.workspaceDefaultApprovalMode
)

function handleApprovalChange(event: Event): void {
  const value = (event.target as HTMLSelectElement).value
  props.draftConfig.approvalMode = value === 'full_access' ? 'full_access' : 'tool_level'
}

function targetOptionText(target: ExecutionTargetOption): string {
  if (target.kind === 'local') return target.label
  const onlineText = target.connected ? '在线' : '离线'
  const apiText = target.apiEnabled ? '已授权' : '未启用'
  return `${target.label} · ${onlineText} · ${apiText}`
}
</script>

<template>
  <section class="agw-draft-bar" aria-label="草稿新会话参数" data-testid="agent-draft-bar">
    <div class="agw-draft-row">
      <select
        v-model="props.draftConfig.targetId"
        aria-label="执行节点"
        title="执行节点"
        :disabled="props.busy"
        class="agw-draft-control agw-draft-target"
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

      <select
        :value="selectedApprovalMode"
        aria-label="新建会话审批模式"
        title="新建会话审批模式"
        :disabled="props.busy"
        class="agw-draft-control agw-draft-approval"
        data-testid="agent-draft-approval-mode"
        @change="handleApprovalChange"
      >
        <option value="tool_level">审批受控</option>
        <option value="full_access">完全权限 · 免审批</option>
      </select>

      <input
        v-model="props.draftConfig.title"
        type="text"
        aria-label="会话标题"
        placeholder="会话标题（可选）"
        :disabled="props.busy"
        class="agw-draft-control agw-draft-title"
        data-testid="wc-new-title"
      />

      <div class="agw-draft-extra" :class="{ 'is-open': extraOpen }">
        <input
          v-model="props.draftConfig.cwd"
          type="text"
          aria-label="工作目录"
          placeholder="工作目录（可选）"
          :disabled="props.busy"
          class="agw-draft-control agw-draft-cwd"
          data-testid="agent-draft-cwd"
        />

        <input
          v-model="props.draftConfig.modelProfileId"
          type="text"
          aria-label="模型配置"
          placeholder="模型配置（可选）"
          :disabled="props.busy"
          class="agw-draft-control agw-draft-model"
          data-testid="agent-draft-model"
        />
      </div>

      <button
        type="button"
        class="agw-draft-ghost agw-draft-more-btn"
        :aria-expanded="extraOpen"
        data-testid="agent-draft-more-toggle"
        @click="extraOpen = !extraOpen"
      >
        {{ extraOpen ? '收起选项 ▴' : '目录与模型 ▾' }}
      </button>

      <button
        type="button"
        class="agw-draft-ghost agw-draft-create"
        :disabled="props.busy"
        data-testid="wc-create-session"
        @click="emit('create-empty')"
      >
        直接创建空会话
      </button>
    </div>
  </section>
</template>

<style scoped>
.agw-draft-bar {
  padding: 0;
  border: 0;
  background: transparent;
  min-width: 0;
}

.agw-draft-row {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}

.agw-draft-control {
  min-width: 0;
  height: 30px;
  min-height: 30px;
  padding: 3px 8px;
  border: 1px solid transparent;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text);
  font-size: var(--text-sm);
  box-sizing: border-box;
  transition: border-color var(--duration-fast) var(--ease), background-color var(--duration-fast) var(--ease);
}

@media (hover: hover) and (pointer: fine) {
  .agw-draft-control:hover:not(:disabled) {
    border-color: var(--border);
  }
}

.agw-draft-control:focus {
  background: var(--surface);
  border-color: var(--primary);
  outline: none;
}

.agw-draft-target {
  flex: 0 1 190px;
}

.agw-draft-approval {
  flex: 0 1 142px;
}

.agw-draft-title {
  flex: 1.1 1 110px;
}

.agw-draft-extra {
  display: contents;
}

.agw-draft-cwd {
  flex: 0.9 1 100px;
}

.agw-draft-model {
  flex: 0.8 1 90px;
}

.agw-draft-ghost {
  flex: none;
  min-height: 30px;
  padding: 3px 8px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  white-space: nowrap;
  transition: background-color var(--duration-fast) var(--ease), color var(--duration-fast) var(--ease);
}

@media (hover: hover) and (pointer: fine) {
  .agw-draft-ghost:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
}

.agw-draft-more-btn {
  display: none;
}

@media (max-width: 640px) {
  .agw-draft-row {
    flex-wrap: wrap;
    gap: 6px;
  }

  .agw-draft-target {
    flex: 1 1 44%;
  }

  .agw-draft-approval {
    flex: 1 1 44%;
  }

  .agw-draft-title {
    flex: 1 1 100%;
  }

  .agw-draft-more-btn {
    display: inline-flex;
    align-items: center;
    order: 2;
  }

  .agw-draft-create {
    order: 3;
    margin-left: auto;
  }

  .agw-draft-extra {
    display: none;
    order: 4;
    width: 100%;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 6px;
  }

  .agw-draft-extra.is-open {
    display: grid;
  }
}
</style>
