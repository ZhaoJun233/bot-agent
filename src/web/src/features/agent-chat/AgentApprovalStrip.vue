<script setup lang="ts">
import { computed } from 'vue'
import type { ZbaApprovalSummary } from '../../api/zba'
import { remainingTime } from '../../shared/friendly'
import AppIcon from '../../shared/ui/AppIcon.vue'

const props = withDefaults(defineProps<{
  approvals: readonly ZbaApprovalSummary[]
  busy: boolean
  fullAccess?: boolean
  showFullAccessBanner?: boolean
}>(), {
  fullAccess: false,
  showFullAccessBanner: false,
})

const emit = defineEmits<{
  decide: [approvalId: string, approve: boolean]
  'open-drawer': []
  'revert-controlled': []
}>()

const firstApproval = computed(() => props.approvals[0] ?? null)
</script>

<template>
  <section
    v-if="firstApproval"
    class="agw-approval-strip"
    role="region"
    aria-label="待审批工具确认"
    data-testid="agent-approval-strip"
  >
    <div class="agw-approval-copy">
      <div class="agw-approval-head">
        <span class="agw-approval-tag">待审批工具</span>
        <strong class="agw-approval-tool">{{ firstApproval.toolId }}</strong>
        <span class="agw-approval-expiry">{{ remainingTime(firstApproval.expiresAt) }}</span>
        <span v-if="props.approvals.length > 1" class="agw-approval-more">
          另有 {{ props.approvals.length - 1 }} 项待审批
        </span>
      </div>
      <p class="agw-approval-summary">{{ firstApproval.summary }}</p>
      <p
        v-if="props.fullAccess"
        class="agw-approval-subnote"
        data-testid="agent-approval-full-access-note"
      >
        已切入免审批模式：后续新工具将自动直通，请先结束当前在途待审批项。
      </p>
    </div>

    <div class="agw-approval-actions">
      <button
        type="button"
        class="btn primary"
        :disabled="props.busy"
        :data-testid="`agent-approval-approve-${firstApproval.id}`"
        @click="emit('decide', firstApproval.id, true)"
      >
        同意放行
      </button>
      <button
        type="button"
        class="danger"
        :disabled="props.busy"
        :data-testid="`agent-approval-reject-${firstApproval.id}`"
        @click="emit('decide', firstApproval.id, false)"
      >
        拒绝
      </button>
      <button
        type="button"
        class="agw-approval-detail-btn"
        :disabled="props.busy"
        data-testid="agent-approval-detail"
        @click="emit('open-drawer')"
      >
        检视详情
      </button>
    </div>
  </section>

  <section
    v-else-if="props.fullAccess && props.showFullAccessBanner"
    class="agw-full-access-banner"
    role="status"
    data-testid="agent-full-access-banner"
  >
    <div class="agw-banner-copy">
      <AppIcon name="bolt" :size="14" />
      <span>
        <strong>完全权限免审批生效中</strong> · 本会话及子代理后续工具将自动放行并记录审计
      </span>
    </div>
    <button
      type="button"
      class="agw-banner-revert"
      :disabled="props.busy"
      data-testid="agent-full-access-revert"
      @click="emit('revert-controlled')"
    >
      切回审批受控
    </button>
  </section>
</template>

<style scoped>
.agw-approval-strip {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 4px 10px;
  padding: 6px 12px;
  border: 0;
  border-left: 3px solid var(--signal-red);
  border-radius: 0;
  background: var(--warn-bg);
  color: var(--text);
  min-width: 0;
}

.agw-approval-copy {
  flex: 1 1 280px;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 1px;
}

.agw-approval-head {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  font-size: var(--text-sm);
  line-height: 1.3;
}

.agw-approval-tag {
  font-weight: 600;
  color: var(--warn-text);
}

.agw-approval-tool {
  font-family: var(--font-mono);
  font-weight: 600;
}

.agw-approval-expiry,
.agw-approval-more {
  color: var(--text-muted);
  font-size: var(--text-sm);
}

.agw-approval-summary {
  margin: 0;
  font-size: var(--text-sm);
  color: var(--text);
  line-height: 1.35;
  overflow-wrap: anywhere;
}

.agw-approval-subnote {
  margin: 2px 0 0;
  font-size: var(--text-sm);
  color: var(--signal-red-text);
  font-weight: 500;
  line-height: 1.35;
}

.agw-full-access-banner {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 6px 12px;
  padding: 6px 12px;
  border-left: 3px solid var(--signal-red);
  background: var(--signal-red-bg);
  color: var(--signal-red-text);
  font-size: var(--text-sm);
  min-width: 0;
}

.agw-banner-copy {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  line-height: 1.35;
}

.agw-banner-revert {
  min-height: 26px;
  padding: 2px 10px;
  border: 1px solid var(--signal-red);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--signal-red-text);
  font-size: var(--text-sm);
  font-weight: 600;
  white-space: nowrap;
}

.agw-approval-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  flex: none;
}

.agw-approval-actions button {
  min-height: 28px;
  padding: 3px 10px;
}

.agw-approval-detail-btn {
  padding: 4px 8px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-approval-detail-btn:hover:not(:disabled) {
    background: var(--surface);
    color: var(--text);
  }
  .agw-banner-revert:hover:not(:disabled) {
    background: var(--signal-red);
    border-color: var(--signal-red);
    color: var(--on-signal-red);
  }
}

@media (max-width: 640px) {
  .agw-approval-strip {
    padding: 7px 10px;
    gap: 6px 10px;
  }
}
</style>
