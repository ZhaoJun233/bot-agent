<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import type { ZbaAgentInputKind, ZbaWorkspaceApprovalMode } from '../../api/zba'
import AppIcon from '../../shared/ui/AppIcon.vue'

const props = withDefaults(defineProps<{
  modelValue: string
  kind: ZbaAgentInputKind
  isDraftMode: boolean
  isRunning: boolean
  disabled: boolean
  archived: boolean
  attachedTop?: boolean
  approvalMode?: ZbaWorkspaceApprovalMode
  canToggleApprovalMode?: boolean
}>(), {
  attachedTop: false,
  approvalMode: 'tool_level',
  canToggleApprovalMode: true,
})

const emit = defineEmits<{
  'update:modelValue': [text: string]
  'update:kind': [kind: ZbaAgentInputKind]
  'toggle-approval-mode': []
  submit: []
}>()

const textareaRef = ref<HTMLTextAreaElement | null>(null)

function syncTextareaHeight(): void {
  const el = textareaRef.value
  if (!el) return
  el.style.height = 'auto'
  const nextHeight = Math.min(180, Math.max(36, el.scrollHeight))
  el.style.height = `${nextHeight}px`
}

const effectiveKind = computed<ZbaAgentInputKind>(() =>
  props.isDraftMode ? 'prompt' : props.kind
)

const canSubmit = computed(() =>
  !props.disabled && !props.archived && props.modelValue.trim().length > 0
)

const submitLabel = computed(() => {
  if (props.isDraftMode || effectiveKind.value === 'prompt') return '发送'
  return effectiveKind.value === 'steer' ? '优先插队' : '顺延排队'
})

const isFullAccess = computed(() => props.approvalMode === 'full_access')

watch(
  () => props.isRunning,
  (running, wasRunning) => {
    if (running && !wasRunning && !props.isDraftMode) {
      emit('update:kind', 'steer')
    }
  }
)

watch(
  () => props.modelValue,
  () => {
    void nextTick(syncTextareaHeight)
  }
)

onMounted(() => {
  syncTextareaHeight()
})

function selectKind(nextKind: ZbaAgentInputKind): void {
  if (props.isDraftMode && nextKind !== 'prompt') return
  emit('update:kind', nextKind)
}

function handleInput(event: Event): void {
  const target = event.target as HTMLTextAreaElement
  emit('update:modelValue', target.value)
  syncTextareaHeight()
}

function handleKeydown(event: KeyboardEvent): void {
  if (event.key !== 'Enter') return
  if (event.isComposing || event.keyCode === 229 || event.shiftKey) return
  event.preventDefault()
  if (canSubmit.value) {
    emit('submit')
  }
}

function handleSubmit(): void {
  if (!canSubmit.value) return
  emit('submit')
}
</script>

<template>
  <p v-if="props.archived" class="agw-archived-hint" data-testid="agent-archived-hint">
    当前会话已归档；如需继续发送，请先从顶栏恢复会话。
  </p>

  <form
    v-else
    class="agw-composer"
    :class="{ 'is-attached-top': props.attachedTop }"
    data-testid="wc-composer"
    @submit.prevent="handleSubmit"
  >
    <textarea
      ref="textareaRef"
      :value="props.modelValue"
      rows="1"
      class="agw-composer-input"
      placeholder="输入指令、追问或运行中优先插队引导（Enter 发送，Shift+Enter 换行）"
      :disabled="props.disabled"
      data-testid="wc-input-text"
      @input="handleInput"
      @keydown="handleKeydown"
    />

    <div class="agw-composer-bar">
      <div class="agw-composer-modes">
        <div
          class="segmented-control"
          role="group"
          aria-label="发送模式"
          data-testid="agent-composer-mode"
        >
          <button
            type="button"
            class="segmented-control-item"
            :aria-pressed="effectiveKind === 'prompt'"
            :disabled="props.disabled"
            data-testid="agent-mode-prompt"
            @click="selectKind('prompt')"
          >
            直接发送
          </button>
          <button
            type="button"
            class="segmented-control-item"
            :aria-pressed="effectiveKind === 'steer'"
            :disabled="props.disabled || props.isDraftMode"
            data-testid="agent-mode-steer"
            @click="selectKind('steer')"
          >
            优先插队
          </button>
          <button
            type="button"
            class="segmented-control-item"
            :aria-pressed="effectiveKind === 'followup'"
            :disabled="props.disabled || props.isDraftMode"
            data-testid="agent-mode-followup"
            @click="selectKind('followup')"
          >
            顺延排队
          </button>
        </div>

        <button
          type="button"
          class="agw-perm-btn"
          :class="isFullAccess ? 'agw-perm-btn--full' : 'agw-perm-btn--controlled'"
          :data-approval-mode="props.approvalMode"
          :aria-pressed="isFullAccess"
          :disabled="props.disabled || props.archived || !props.canToggleApprovalMode"
          :title="isFullAccess ? '当前为完全权限免审批，点击一键退回审批受控' : '点击切换为完全权限免审批模式'"
          data-testid="agent-approval-mode-switch"
          @click="emit('toggle-approval-mode')"
        >
          <AppIcon :name="isFullAccess ? 'bolt' : 'shield'" :size="14" />
          <span>{{ isFullAccess ? '免审批 · 退回受控' : '审批受控' }}</span>
        </button>

        <span v-if="props.isRunning && !props.isDraftMode" class="agw-running-tip">
          运行中已切至优先插队
        </span>
      </div>

      <button
        type="submit"
        class="btn primary agw-composer-submit"
        :class="{ 'is-full-access': isFullAccess }"
        :disabled="!canSubmit"
        data-testid="wc-input-submit"
      >
        {{ submitLabel }}
      </button>
    </div>
  </form>
</template>

<style scoped>
.agw-archived-hint {
  margin: 0;
  padding: 10px 14px;
  border: 0;
  border-left: 2px solid var(--border-strong);
  border-radius: 0 var(--radius-sm) var(--radius-sm) 0;
  background: var(--surface-muted);
  color: var(--text-muted);
  font-size: var(--text-sm);
}

.agw-composer {
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding: 6px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-md);
  background: var(--surface);
  box-shadow: var(--shadow-1);
  transition: border-color var(--duration-fast) var(--ease-out), background-color var(--duration-fast) var(--ease-out);
  min-width: 0;
}

.agw-composer.is-attached-top {
  border-top-left-radius: 0;
  border-top-right-radius: 0;
}

.agw-composer:focus-within {
  background: var(--surface);
  border-color: var(--primary);
}

.agw-composer-input {
  width: 100%;
  min-width: 0;
  min-height: 36px;
  max-height: 180px;
  padding: 4px 2px 2px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-family: var(--font-sans);
  font-size: var(--text-body);
  line-height: 1.45;
  resize: none;
  overflow-y: auto;
  box-sizing: border-box;
}

.agw-composer-input:focus {
  outline: none;
}

.agw-composer-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 6px 10px;
  padding-top: 2px;
}

.agw-composer-modes {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px 8px;
  min-width: 0;
}

.agw-perm-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: 28px;
  padding: 2px 10px;
  border-radius: var(--radius-sm);
  font-size: var(--text-sm);
  font-weight: 600;
  white-space: nowrap;
}

.agw-perm-btn--controlled {
  background: var(--surface-muted);
  border-color: var(--border);
  color: var(--text-muted);
}

.agw-perm-btn--full {
  background: var(--signal-red);
  border-color: var(--signal-red);
  color: var(--on-signal-red);
}

@media (hover: hover) and (pointer: fine) {
  .agw-perm-btn--controlled:hover:not(:disabled) {
    background: var(--accent);
    border-color: var(--primary);
    color: var(--accent-deep);
  }
  .agw-perm-btn--full:hover:not(:disabled) {
    background: var(--signal-red-hover);
    border-color: var(--signal-red-hover);
    color: var(--on-signal-red);
  }
  .agw-composer-submit.is-full-access:hover:not(:disabled) {
    background: var(--signal-red-hover);
    border-color: var(--signal-red-hover);
    color: var(--on-signal-red);
  }
}

.agw-composer-submit {
  min-height: var(--control-sm);
  padding: 4px 14px;
  font-size: var(--text-sm);
}

.agw-composer-submit.is-full-access {
  background: var(--signal-red);
  border-color: var(--signal-red);
  color: var(--on-signal-red);
}

.agw-running-tip {
  font-size: var(--text-sm);
  color: var(--warn-text);
}

@media (max-width: 1160px) {
  .agw-running-tip {
    display: none;
  }
}

@media (max-width: 640px) {
  .agw-composer {
    padding: 6px 10px;
    gap: 2px;
  }

  .agw-composer-input {
    min-height: 34px;
  }
}
</style>
