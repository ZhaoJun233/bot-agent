<script setup lang="ts">
import { rolloutKindLabel, type TranscriptBlock } from './transcript-groups'

const props = defineProps<{
  block: Extract<TranscriptBlock, { type: 'activity' }>
  expanded: boolean
}>()

const emit = defineEmits<{
  toggle: [blockId: string]
}>()
</script>

<template>
  <div class="agw-activity-group" :data-testid="`wc-activity-group-${props.block.id}`">
    <button
      type="button"
      class="agw-activity-toggle"
      :aria-expanded="props.expanded"
      :data-testid="`wc-activity-toggle-${props.block.id}`"
      @click="emit('toggle', props.block.id)"
    >
      <span class="agw-activity-caret" aria-hidden="true">{{ props.expanded ? '▾' : '▸' }}</span>
      <span class="agw-activity-summary">
        <span>活动轨迹 · {{ props.block.entries.length }} 项（第 {{ props.block.seqStart }}–{{ props.block.seqEnd }} 步）</span>
        <span v-if="props.block.toolNames.length > 0" class="agw-activity-tools">
          · {{ props.block.toolNames.join(', ') }}
        </span>
        <span v-if="props.block.truncatedCount > 0" class="agw-activity-trunc">
          · 含截断
        </span>
      </span>
      <span class="agw-activity-chevron">{{ props.expanded ? '收起' : '展开' }}</span>
    </button>

    <div
      v-if="props.expanded"
      class="agw-activity-timeline"
      :data-testid="`wc-activity-details-${props.block.id}`"
    >
      <div
        v-for="item in props.block.entries"
        :key="item.entryId"
        class="agw-activity-step"
      >
        <div class="agw-activity-step-meta">
          <strong>{{ rolloutKindLabel(item.kind) }}</strong>
          <span v-if="item.toolName"> · {{ item.toolName }}</span>
          <span v-if="item.toolCallId" class="agw-mono"> · {{ item.toolCallId }}</span>
          <span class="agw-mono agw-muted"> · 第 {{ item.seq }} 步</span>
          <span v-if="item.truncated" class="agw-truncated-flag">已截断</span>
        </div>
        <pre class="agw-activity-pre">{{ item.contentText || item.payloadJson }}</pre>
      </div>
    </div>
  </div>
</template>

<style scoped>
.agw-activity-group {
  min-width: 0;
  margin: 2px 0;
}

.agw-activity-toggle {
  width: 100%;
  min-height: 30px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 4px 8px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-activity-toggle:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
}

.agw-activity-caret {
  flex: none;
  color: var(--text-soft);
}

.agw-activity-summary {
  min-width: 0;
  flex: 1;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.agw-activity-tools,
.agw-activity-chevron,
.agw-muted {
  color: var(--text-muted);
}

.agw-activity-trunc {
  color: var(--warn-text);
  font-weight: 500;
}

.agw-activity-chevron {
  flex: none;
  font-size: var(--text-sm);
}

.agw-activity-timeline {
  margin: 4px 0 4px 8px;
  padding-left: 14px;
  border-left: 2px solid var(--primary);
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}

.agw-activity-step {
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.agw-activity-step-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 4px;
  font-size: var(--text-sm);
  color: var(--text);
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-truncated-flag {
  margin-left: 4px;
  color: var(--warn-text);
  font-size: var(--text-sm);
  font-weight: 500;
}

.agw-activity-pre {
  margin: 0;
  padding: 10px 12px;
  max-height: 220px;
  overflow: auto;
  border: 0;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text);
  font-family: var(--font-mono);
  font-size: var(--text-sm);
  line-height: 1.55;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
</style>
