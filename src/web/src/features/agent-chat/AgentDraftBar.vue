<script setup lang="ts">
import { computed, ref } from 'vue'
import type { ZbaWorkspaceApprovalMode } from '../../api/zba'
import AppIcon from '../../shared/ui/AppIcon.vue'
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
  'open-cwd-picker': []
}>()

const extraOpen = ref(false)
const cwdInputRef = ref<HTMLInputElement | null>(null)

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

function focusCwd(): void {
  extraOpen.value = true
  cwdInputRef.value?.focus()
}

defineExpose({ focusCwd })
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
        <div class="agw-draft-cwd-group">
          <input
            ref="cwdInputRef"
            v-model="props.draftConfig.cwd"
            type="text"
            aria-label="工作目录"
            placeholder="工作目录（可选）"
            :disabled="props.busy"
            class="agw-draft-control agw-draft-cwd"
            data-testid="agent-draft-cwd"
          />
          <button
            type="button"
            class="agw-draft-cwd-browse"
            :disabled="props.busy"
            aria-label="浏览宿主机或节点工作目录"
            title="浏览或自检测工作目录"
            data-testid="agent-draft-cwd-browse"
            @click="emit('open-cwd-picker')"
          >
            <AppIcon name="folder-open" :size="13" />
          </button>
        </div>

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
        aria-label="切换目录与模型输入"
        title="目录与模型"
        data-testid="agent-draft-more-toggle"
        @click="extraOpen = !extraOpen"
      >
        <AppIcon name="sliders" :size="14" />
        <span>{{ extraOpen ? '收起' : '更多' }}</span>
      </button>

      <button
        type="button"
        class="agw-draft-ghost agw-draft-create"
        :disabled="props.busy"
        title="立即创建空会话"
        data-testid="wc-create-session"
        @click="emit('create-empty')"
      >
        <AppIcon name="plus" :size="14" />
        <span>创建空会话</span>
      </button>
    </div>
  </section>
</template>

<style scoped>
.agw-draft-bar {
  padding: 0;
  border: 0;
  border-bottom: 1px solid var(--border);
  background: var(--surface);
  min-width: 0;
}

.agw-draft-row {
  display: flex;
  align-items: stretch;
  min-height: 32px;
  min-width: 0;
}

.agw-draft-control {
  min-width: 0;
  height: 32px;
  min-height: 32px;
  padding: 2px 8px;
  border: 0;
  border-right: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-size: 12px;
  box-sizing: border-box;
  transition: background-color var(--duration-fast) var(--ease-out);
}

.agw-draft-control:focus {
  background: var(--bg);
  outline: 2px solid var(--primary);
  outline-offset: -2px;
}

.agw-draft-target {
  flex: 0 1 180px;
}

.agw-draft-approval {
  flex: 0 1 136px;
}

.agw-draft-title {
  flex: 1.1 1 110px;
}

.agw-draft-extra {
  display: contents;
}

.agw-draft-cwd-group {
  flex: 1.1 1 138px;
  min-width: 0;
  display: flex;
  align-items: stretch;
}

.agw-draft-cwd {
  flex: 1 1 auto;
  min-width: 0;
  font-family: var(--font-mono);
}

.agw-draft-cwd-browse {
  flex: 0 0 30px;
  min-height: 32px;
  padding: 0;
  border: 0;
  border-right: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-draft-model {
  flex: 0.8 1 96px;
}

.agw-draft-ghost {
  flex: none;
  min-height: 32px;
  padding: 2px 10px;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  border: 0;
  border-left: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: 12px;
  white-space: nowrap;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-draft-more-btn {
  display: none;
}

@media (hover: hover) and (pointer: fine) {
  .agw-draft-control:hover:not(:disabled),
  .agw-draft-cwd-browse:hover:not(:disabled),
  .agw-draft-ghost:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text);
  }
}

@media (max-width: 640px) {
  .agw-draft-row {
    flex-wrap: wrap;
  }

  .agw-draft-control {
    border-bottom: 1px solid var(--border-subtle);
  }

  .agw-draft-target,
  .agw-draft-approval {
    flex: 1 1 50%;
  }

  .agw-draft-title {
    flex: 1 1 100%;
    border-right: 0;
  }

  .agw-draft-more-btn {
    display: inline-flex;
    order: 2;
    border-left: 0;
    border-right: 1px solid var(--border-subtle);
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
  }

  .agw-draft-extra.is-open {
    display: grid;
  }
}
</style>
