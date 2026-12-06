<script setup lang="ts">
import { computed, watch } from 'vue'
import type { ZbaAgentInputKind } from '../../api/zba'

const props = defineProps<{
  modelValue: string
  kind: ZbaAgentInputKind
  isDraftMode: boolean
  isRunning: boolean
  disabled: boolean
  archived: boolean
}>()

const emit = defineEmits<{
  'update:modelValue': [text: string]
  'update:kind': [kind: ZbaAgentInputKind]
  submit: []
}>()

const effectiveKind = computed<ZbaAgentInputKind>(() =>
  props.isDraftMode ? 'prompt' : props.kind
)

const canSubmit = computed(() =>
  !props.disabled && !props.archived && props.modelValue.trim().length > 0
)

const submitLabel = computed(() => {
  if (props.isDraftMode || effectiveKind.value === 'prompt') return '发送'
  return '加入队列'
})

watch(
  () => props.isRunning,
  (running, wasRunning) => {
    if (running && !wasRunning && !props.isDraftMode) {
      emit('update:kind', 'steer')
    }
  }
)

function selectKind(nextKind: ZbaAgentInputKind): void {
  if (props.isDraftMode && nextKind !== 'prompt') return
  emit('update:kind', nextKind)
}

function handleInput(event: Event): void {
  const target = event.target as HTMLTextAreaElement
  emit('update:modelValue', target.value)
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
    data-testid="wc-composer"
    @submit.prevent="handleSubmit"
  >
    <textarea
      :value="props.modelValue"
      rows="3"
      class="agw-composer-input"
      placeholder="输入指令、追问或运行中 Steer 引导（Enter 发送，Shift+Enter 换行）"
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
          aria-label="提交模式"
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
            Prompt
          </button>
          <button
            type="button"
            class="segmented-control-item"
            :aria-pressed="effectiveKind === 'steer'"
            :disabled="props.disabled || props.isDraftMode"
            data-testid="agent-mode-steer"
            @click="selectKind('steer')"
          >
            Steer
          </button>
          <button
            type="button"
            class="segmented-control-item"
            :aria-pressed="effectiveKind === 'followup'"
            :disabled="props.disabled || props.isDraftMode"
            data-testid="agent-mode-followup"
            @click="selectKind('followup')"
          >
            FollowUp
          </button>
        </div>

        <span v-if="props.isRunning && !props.isDraftMode" class="agw-running-tip">
          运行中建议 Steer 优先插队
        </span>
      </div>

      <button
        type="submit"
        class="btn primary"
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
  padding: 12px 14px;
  border: 1px solid var(--border);
  border-radius: var(--radius-md);
  background: var(--surface-muted);
  color: var(--text-muted);
  font-size: var(--text-sm);
}

.agw-composer {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 10px 12px;
  border: 1px solid var(--border-input);
  border-radius: var(--radius-md);
  background: var(--surface);
  transition: border-color var(--duration-fast) var(--ease);
  min-width: 0;
}

.agw-composer:focus-within {
  border-color: var(--primary);
}

.agw-composer-input {
  width: 100%;
  min-width: 0;
  min-height: 76px;
  max-height: 220px;
  padding: 2px 0;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-family: var(--font-sans);
  font-size: var(--text-body);
  line-height: 1.55;
  resize: vertical;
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
  gap: 8px 12px;
  padding-top: 8px;
  border-top: 1px solid var(--border-subtle);
}

.agw-composer-modes {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.agw-running-tip {
  font-size: var(--text-sm);
  color: var(--warn-text);
}

@media (max-width: 640px) {
  .agw-composer {
    padding: 8px 10px;
    gap: 6px;
  }

  .agw-composer-input {
    min-height: 54px;
  }
}
</style>
