<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useModalIsolation } from '../../shared/ui/modal-isolation'

const props = defineProps<{
  open: boolean
  hasPendingApprovals: boolean
  busy: boolean
  isDraftMode: boolean
}>()

const emit = defineEmits<{
  cancel: []
  confirm: []
}>()

const dialogRef = ref<HTMLElement | null>(null)
const cancelBtnRef = ref<HTMLButtonElement | null>(null)

useModalIsolation(dialogRef, () => props.open)

watch(
  () => props.open,
  async (isOpen) => {
    if (!isOpen) return
    await nextTick()
    cancelBtnRef.value?.focus()
  }
)

function onKeydown(event: KeyboardEvent): void {
  if (props.open && event.key === 'Escape' && !props.busy) {
    event.preventDefault()
    emit('cancel')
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
    class="dialog-backdrop"
    data-testid="agent-full-access-backdrop"
    @click.self="!props.busy && emit('cancel')"
  >
    <div
      ref="dialogRef"
      class="dialog agw-full-access-dialog"
      role="dialog"
      aria-modal="true"
      aria-labelledby="agw-fa-title"
      data-testid="agent-full-access-confirm"
    >
      <h2 id="agw-fa-title" class="agw-fa-title">
        确认开启「完全权限（免审批）」？
      </h2>

      <p class="agw-fa-body">
        <template v-if="props.isDraftMode">
          开启后将作为新建会话的初始权限模式，本会话及其派生的子代理后续工具调用将免审批自动放行并完整记录审计轨迹。
        </template>
        <template v-else>
          开启后将随当前会话持久化保存，本会话及其派生的子代理后续工具调用将免审批自动放行并完整记录审计轨迹。
        </template>
      </p>

      <p class="agw-fa-note">
        {{
          props.hasPendingApprovals
            ? '提示：当前已经在途挂起的审批仍保留供你完成最后一次确认；群聊风控与远端节点「全局急停」边界不变。'
            : '提示：仅作用于当前工作台会话及子代理，可随时在输入舱旁一键退回「审批受控」；群聊风控与远端节点「全局急停」边界不变。'
        }}
      </p>

      <div class="dialog-actions agw-fa-actions">
        <button
          ref="cancelBtnRef"
          type="button"
          class="tonal"
          :disabled="props.busy"
          data-testid="agent-full-access-cancel"
          @click="emit('cancel')"
        >
          取消，保持受控
        </button>
        <button
          type="button"
          class="agw-fa-submit"
          :disabled="props.busy"
          data-testid="agent-full-access-submit"
          @click="emit('confirm')"
        >
          确认开启免审批
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.agw-full-access-dialog {
  width: min(460px, 100%);
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.agw-fa-title {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 700;
  color: var(--signal-red-text);
}

.agw-fa-body {
  margin: 0;
  font-size: var(--text-body);
  line-height: 1.65;
  color: var(--text);
}

.agw-fa-note {
  margin: 0;
  font-size: var(--text-sm);
  line-height: 1.6;
  color: var(--text-muted);
}

.agw-fa-actions {
  margin-top: 6px;
}

.agw-fa-submit {
  background: var(--signal-red);
  border-color: var(--signal-red);
  color: var(--on-signal-red);
  font-weight: 600;
}

@media (hover: hover) and (pointer: fine) {
  .agw-fa-submit:hover:not(:disabled) {
    background: var(--signal-red-hover);
    border-color: var(--signal-red-hover);
    color: var(--on-signal-red);
  }
}
</style>
