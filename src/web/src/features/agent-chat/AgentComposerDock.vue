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
  modelLabel?: string
  cwdLabel?: string
  telemetryText?: string
}>(), {
  attachedTop: false,
  approvalMode: 'tool_level',
  canToggleApprovalMode: true,
  modelLabel: '默认模型',
  cwdLabel: '',
  telemetryText: '',
})

const emit = defineEmits<{
  'update:modelValue': [text: string]
  'update:kind': [kind: ZbaAgentInputKind]
  'toggle-approval-mode': []
  'focus-cwd': []
  submit: []
  stop: []
}>()

const textareaRef = ref<HTMLTextAreaElement | null>(null)

function syncTextareaHeight(): void {
  const el = textareaRef.value
  if (!el) return
  el.style.height = 'auto'
  const nextHeight = Math.min(160, Math.max(54, el.scrollHeight))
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

const modeHintText = computed(() => {
  if (props.isRunning && !props.isDraftMode) return '运行中 · 优先插队'
  if (effectiveKind.value === 'steer') return '优先插队'
  if (effectiveKind.value === 'followup') return '顺延排队'
  return '直接发送'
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
    <div class="agw-composer-upper">
      <textarea
        ref="textareaRef"
        :value="props.modelValue"
        rows="1"
        class="agw-composer-input"
        placeholder="输入指令、追问或运行中插队引导（Enter 发送，Shift+Enter 换行）"
        :disabled="props.disabled"
        data-testid="wc-input-text"
        @input="handleInput"
        @keydown="handleKeydown"
      />

      <div
        class="agw-composer-side-cells"
        role="group"
        aria-label="发送模式"
        data-testid="agent-composer-mode"
      >
        <button
          type="button"
          class="agw-mini-cell"
          :class="{ 'is-active': effectiveKind === 'prompt' }"
          :aria-pressed="effectiveKind === 'prompt'"
          :disabled="props.disabled"
          aria-label="直接发送"
          title="直接发送"
          data-testid="agent-mode-prompt"
          @click="selectKind('prompt')"
        >
          <AppIcon name="spark" :size="14" />
        </button>

        <button
          type="button"
          class="agw-mini-cell"
          :class="{ 'is-active': effectiveKind === 'steer' }"
          :aria-pressed="effectiveKind === 'steer'"
          :disabled="props.disabled || props.isDraftMode"
          aria-label="优先插队"
          title="优先插队（Steer）"
          data-testid="agent-mode-steer"
          @click="selectKind('steer')"
        >
          <AppIcon name="steer" :size="14" />
        </button>

        <button
          type="button"
          class="agw-mini-cell"
          :class="{ 'is-active': effectiveKind === 'followup' }"
          :aria-pressed="effectiveKind === 'followup'"
          :disabled="props.disabled || props.isDraftMode"
          aria-label="顺延排队"
          title="顺延排队（Follow-up）"
          data-testid="agent-mode-followup"
          @click="selectKind('followup')"
        >
          <AppIcon name="queue" :size="14" />
        </button>

        <button
          type="button"
          class="agw-mini-cell"
          :disabled="props.disabled || (props.isRunning && !props.isDraftMode)"
          aria-label="工作目录"
          :title="props.isRunning && !props.isDraftMode ? '会话运行中禁止切换节点/目录以防执行漂移' : (props.cwdLabel ? `工作目录：${props.cwdLabel}` : '工作目录')"
          data-testid="agent-composer-cwd-trigger"
          @click="emit('focus-cwd')"
        >
          <AppIcon name="folder" :size="14" />
        </button>
      </div>
    </div>

    <div class="agw-composer-bar">
      <div class="agw-composer-model agw-mono" :title="`模型配置：${props.modelLabel}`">
        {{ props.modelLabel || '默认模型' }}
      </div>

      <button
        type="button"
        class="agw-perm-btn"
        :class="isFullAccess ? 'agw-perm-btn--full' : 'agw-perm-btn--controlled'"
        :data-approval-mode="props.approvalMode"
        :aria-pressed="isFullAccess"
        :aria-label="isFullAccess ? '免审批生效中，点击一键退回审批受控' : '审批受控，点击切换为完全权限免审批'"
        :disabled="props.disabled || props.archived || !props.canToggleApprovalMode"
        :title="isFullAccess ? '免审批生效中 · 点击一键退回受控' : '审批受控 · 点击切换为免审批'"
        data-testid="agent-approval-mode-switch"
        @click="emit('toggle-approval-mode')"
      >
        <AppIcon :name="isFullAccess ? 'bolt' : 'shield'" :size="15" />
      </button>

      <div class="agw-composer-spacer">
        <span :class="{ 'agw-running-tip': props.isRunning && !props.isDraftMode }">{{ modeHintText }}</span>
      </div>

      <div class="agw-composer-actions">
        <button
          type="submit"
          class="agw-submit-cell agw-composer-submit"
          :class="{ 'is-full-access': isFullAccess }"
          :disabled="!canSubmit"
          :aria-label="submitLabel"
          :title="submitLabel"
          data-testid="wc-input-submit"
        >
          <AppIcon name="send" :size="15" />
        </button>

        <button
          v-if="props.isRunning"
          type="button"
          class="agw-submit-cell agw-stop-cell"
          :disabled="props.disabled"
          aria-label="停止当前运行"
          title="停止当前运行"
          data-testid="agent-composer-stop"
          @click="emit('stop')"
        >
          <AppIcon name="stop" :size="14" />
        </button>
      </div>
    </div>

    <div v-if="props.telemetryText" class="agw-telemetry-bar agw-mono" data-testid="wc-telemetry-bar">
      <span class="agw-telemetry-text">{{ props.telemetryText }}</span>
    </div>
  </form>
</template>

<style scoped>
.agw-archived-hint {
  margin: 0;
  padding: 10px 14px;
  border: 0;
  border-top: 1px solid var(--border);
  border-left: 3px solid var(--border-strong);
  border-radius: 0;
  background: var(--surface);
  color: var(--text-muted);
  font-size: var(--text-sm);
}

.agw-composer {
  display: flex;
  flex-direction: column;
  padding: 0;
  border: 0;
  border-radius: 0;
  background: var(--bg);
  min-width: 0;
}

.agw-composer-upper {
  display: flex;
  align-items: stretch;
  min-height: 64px;
  border-bottom: 1px solid var(--border);
  background: var(--bg);
}

.agw-composer-input {
  flex: 1 1 auto;
  min-width: 0;
  min-height: 46px;
  max-height: 160px;
  padding: 7px 14px;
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

.agw-composer-side-cells {
  flex: 0 0 68px;
  display: grid;
  grid-template-columns: repeat(2, 34px);
  grid-template-rows: repeat(2, minmax(32px, 1fr));
  border-left: 1px solid var(--border);
  background: var(--surface);
}

.agw-mini-cell {
  width: 100%;
  min-width: 32px;
  min-height: 32px;
  padding: 0;
  border: 0;
  border-right: 1px solid var(--border);
  border-bottom: 1px solid var(--border);
  border-radius: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  background: transparent;
  color: var(--text-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-mini-cell:nth-child(2n) {
  border-right: 0;
}

.agw-mini-cell:nth-child(n+3) {
  border-bottom: 0;
}

.agw-mini-cell.is-active {
  background: var(--accent-wash);
  color: var(--accent-deep);
}

.agw-composer-bar {
  height: 32px;
  flex: 0 0 32px;
  display: flex;
  align-items: stretch;
  background: var(--surface);
}

.agw-composer-model {
  display: inline-flex;
  align-items: center;
  max-width: 180px;
  padding: 0 12px;
  border-right: 1px solid var(--border);
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.agw-perm-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 38px;
  min-height: 32px;
  height: 100%;
  padding: 0 10px;
  border: 0;
  border-right: 1px solid var(--border);
  border-radius: 0;
  font-size: var(--text-sm);
  font-weight: 600;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-perm-btn--controlled {
  background: transparent;
  color: var(--text-muted);
}

.agw-perm-btn--full {
  background: var(--signal-red-bg);
  color: var(--signal-red-text);
}

.agw-composer-spacer {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  align-items: center;
  padding: 0 12px;
  font-size: 11.5px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.agw-running-tip {
  color: var(--warn-text);
  font-weight: 600;
}

.agw-composer-actions {
  display: flex;
  align-items: stretch;
  border-left: 1px solid var(--border);
}

.agw-submit-cell {
  min-width: 44px;
  min-height: 32px;
  height: 100%;
  padding: 0 12px;
  border: 0;
  border-right: 1px solid var(--border);
  border-radius: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  background: transparent;
  color: var(--primary);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-submit-cell:last-child {
  border-right: 0;
}

.agw-composer-submit:not(:disabled) {
  background: var(--accent-wash);
  color: var(--accent-deep);
}

.agw-composer-submit.is-full-access {
  background: var(--signal-red);
  color: var(--on-signal-red);
}

.agw-stop-cell {
  color: var(--signal-red-text);
}

.agw-telemetry-bar {
  height: 20px;
  flex: 0 0 20px;
  display: flex;
  align-items: center;
  justify-content: flex-end;
  min-width: 0;
  padding: 0 12px;
  border-top: 1px solid var(--border);
  background: var(--bg);
  font-size: 11px;
  color: var(--text-muted);
  overflow: hidden;
}

.agw-telemetry-text {
  display: block;
  max-width: 100%;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  text-align: right;
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

@media (hover: hover) and (pointer: fine) {
  .agw-mini-cell:hover:not(:disabled),
  .agw-perm-btn--controlled:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text);
  }

  .agw-perm-btn--full:hover:not(:disabled) {
    background: var(--signal-red);
    color: var(--on-signal-red);
  }

  .agw-composer-submit:hover:not(:disabled) {
    background: var(--primary);
    color: var(--on-primary);
  }

  .agw-composer-submit.is-full-access:hover:not(:disabled) {
    background: var(--signal-red-hover);
    color: var(--on-signal-red);
  }

  .agw-stop-cell:hover:not(:disabled) {
    background: var(--signal-red-bg);
  }
}

@media (max-width: 640px) {
  .agw-composer-side-cells {
    flex: 0 0 72px;
    grid-template-columns: repeat(2, 36px);
    grid-template-rows: repeat(2, minmax(36px, 1fr));
  }

  .agw-mini-cell {
    min-width: 36px;
    min-height: 36px;
  }

  .agw-composer-bar {
    height: 38px;
    flex-basis: 38px;
  }

  .agw-perm-btn,
  .agw-submit-cell {
    min-width: 40px;
    min-height: 36px;
  }
}
</style>
