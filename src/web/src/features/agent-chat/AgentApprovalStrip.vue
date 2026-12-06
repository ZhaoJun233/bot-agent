<script setup lang="ts">
import { computed } from 'vue'
import type { ZbaApprovalSummary } from '../../api/zba'
import { remainingTime } from '../../shared/friendly'

const props = defineProps<{
  approvals: readonly ZbaApprovalSummary[]
  busy: boolean
}>()

const emit = defineEmits<{
  decide: [approvalId: string, approve: boolean]
  'open-drawer': []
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
    </div>

    <div class="agw-approval-actions">
      <button
        type="button"
        class="btn primary"
        :disabled="props.busy"
        :data-testid="`agent-approval-approve-${firstApproval.id}`"
        @click="emit('decide', firstApproval.id, true)"
      >
        同意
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
        抽屉详情
      </button>
    </div>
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
  border-left: 2px solid var(--warn-text);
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
  transition: background-color var(--duration-fast) var(--ease), color var(--duration-fast) var(--ease);
}

.agw-approval-detail-btn:hover:not(:disabled) {
  background: var(--surface);
  color: var(--text);
}

@media (max-width: 640px) {
  .agw-approval-strip {
    padding: 7px 10px;
    gap: 6px 10px;
  }
}
</style>
