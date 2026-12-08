<script setup lang="ts">
import { computed } from 'vue'
import AppIcon from '../../shared/ui/AppIcon.vue'
import ToolCallCard from './ToolCallCard.vue'
import { pairActivityItems, rolloutKindLabel, type TranscriptBlock } from './transcript-groups'

const props = defineProps<{
  block: Extract<TranscriptBlock, { type: 'activity' }>
  expanded: boolean
  pinnedToolStates?: Readonly<Record<string, boolean>>
}>()

const emit = defineEmits<{
  toggle: [blockId: string]
}>()

const timelineItems = computed(() => pairActivityItems(props.block.entries))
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
      <span class="agw-activity-caret" aria-hidden="true">
        <AppIcon :name="props.expanded ? 'chevron-down' : 'chevron-right'" :size="13" />
      </span>
      <span class="agw-activity-summary">
        <strong>events</strong>
        <span>
          事件轨迹
          <template v-if="props.block.toolCount > 0"> · {{ props.block.toolCount }} 个工具</template>
          · {{ props.block.entries.length }} 项（第 {{ props.block.seqStart }}–{{ props.block.seqEnd }} 步）
        </span>
        <span v-if="props.block.toolNames.length > 0" class="agw-activity-tools agw-mono">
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
      <template v-for="item in timelineItems" :key="item.id">
        <ToolCallCard
          v-if="item.type === 'tool'"
          :tool-call-id="item.toolCallId"
          :tool-name="item.toolName"
          :arguments-text="item.argumentsText"
          :output-text="item.outputText"
          :args-summary="item.argsSummary"
          :status="item.status"
          :duration-ms="item.durationMs"
          :auto-approved="item.autoApproved"
          :truncated="item.truncated"
          :default-expanded="Boolean(props.block.runId && item.toolCallId && props.pinnedToolStates?.[`${props.block.runId}:${item.toolCallId}`])"
          :seq-label="item.seqLabel"
        />

        <div v-else class="agw-activity-step">
          <div class="agw-activity-step-meta">
            <strong>{{ rolloutKindLabel(item.entry.kind) }}</strong>
            <span class="agw-mono agw-muted"> · 第 {{ item.entry.seq }} 步</span>
            <span v-if="item.entry.truncated" class="agw-truncated-flag">已截断</span>
          </div>
          <pre class="agw-activity-pre">{{ item.entry.contentText || item.entry.payloadJson }}</pre>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.agw-activity-group {
  min-width: 0;
  border-bottom: 1px solid var(--border);
  background: var(--bg);
}

.agw-activity-toggle {
  width: 100%;
  min-height: 34px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 16px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: 12.5px;
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-activity-toggle:hover:not(:disabled) {
    background: var(--surface);
    color: var(--text);
  }
}

.agw-activity-caret {
  flex: none;
  display: inline-flex;
  color: var(--text-soft);
}

.agw-activity-summary {
  min-width: 0;
  flex: 1;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.agw-activity-summary strong {
  color: var(--text);
  font-weight: 600;
}

.agw-activity-tools,
.agw-activity-chevron,
.agw-muted {
  color: var(--text-muted);
}

.agw-activity-trunc {
  color: var(--warn-text);
  font-weight: 600;
}

.agw-activity-chevron {
  flex: none;
  font-size: 12px;
}

.agw-activity-timeline {
  border-top: 1px solid var(--border-subtle);
  border-left: 3px solid var(--primary);
  background: var(--surface);
  padding: 8px 14px 10px 18px;
  display: flex;
  flex-direction: column;
  gap: 0;
  min-width: 0;
}

.agw-activity-step {
  min-width: 0;
  padding: 8px 10px;
  border: 1px solid var(--border);
  background: var(--bg);
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.agw-activity-step-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 4px;
  font-size: 12px;
  color: var(--text);
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-truncated-flag {
  margin-left: 4px;
  color: var(--warn-text);
  font-size: 11.5px;
  font-weight: 600;
}

.agw-activity-pre {
  margin: 0;
  padding: 8px 10px;
  max-height: 220px;
  overflow: auto;
  border: 1px solid var(--border-subtle);
  border-radius: 0;
  background: var(--bg);
  color: var(--text);
  font-family: var(--font-mono);
  font-size: 12px;
  line-height: 1.55;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
</style>
