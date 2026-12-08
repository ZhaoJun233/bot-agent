<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import AppIcon, { type AppIconName } from '../../shared/ui/AppIcon.vue'
import { formatMaybeJson } from './transcript-groups'

export type ToolCardStatus = 'building' | 'running' | 'waiting_approval' | 'completed' | 'failed'

const props = withDefaults(defineProps<{
  toolCallId?: string | null
  toolName: string
  argumentsText: string
  outputText: string
  argsSummary?: string
  status: ToolCardStatus
  durationMs?: number | null
  autoApproved?: boolean
  truncated?: boolean
  defaultExpanded?: boolean
  seqLabel?: string
}>(), {
  toolCallId: null,
  argsSummary: '',
  durationMs: null,
  autoApproved: false,
  truncated: false,
  defaultExpanded: false,
  seqLabel: '',
})

const emit = defineEmits<{
  'user-toggle': [expanded: boolean]
}>()

const expanded = ref(props.defaultExpanded)
const copiedPane = ref<'args' | 'out' | null>(null)
let copyTimer: ReturnType<typeof setTimeout> | null = null

watch(
  () => props.defaultExpanded,
  (nextVal) => {
    expanded.value = nextVal
  }
)

onBeforeUnmount(() => {
  if (copyTimer !== null) {
    clearTimeout(copyTimer)
    copyTimer = null
  }
})

const toolIcon = computed<AppIconName>(() => {
  const lower = props.toolName.toLowerCase()
  if (lower.includes('shell') || lower.includes('exec') || lower.includes('terminal')) return 'terminal'
  if (lower.includes('search') || lower.includes('grep') || lower.includes('find')) return 'search'
  if (lower.includes('file') || lower.includes('dir') || lower.includes('read') || lower.includes('write') || lower.includes('list')) return 'folder'
  return 'wrench'
})

const statusLabel = computed<string>(() => {
  switch (props.status) {
    case 'building': return '构建参数'
    case 'running': return '执行中'
    case 'waiting_approval': return '等待审批'
    case 'failed': return '失败'
    default: return '已完成'
  }
})

const durationLabel = computed<string>(() => {
  if (props.durationMs === null || props.durationMs < 0) return ''
  if (props.durationMs < 1000) return `${Math.round(props.durationMs)}ms`
  return `${(Math.round(props.durationMs / 100) / 10).toFixed(1)}s`
})

const formattedArgs = computed<string>(() => formatMaybeJson(props.argumentsText))
const cardTestId = computed<string>(() => `wc-tool-card-${props.toolCallId || props.toolName}`)

function toggleExpand(): void {
  const next = !expanded.value
  expanded.value = next
  emit('user-toggle', next)
}

async function copyText(pane: 'args' | 'out', text: string): Promise<void> {
  if (!text) return
  try {
    await globalThis.navigator?.clipboard?.writeText(text)
    copiedPane.value = pane
    if (copyTimer !== null) clearTimeout(copyTimer)
    copyTimer = setTimeout(() => {
      copiedPane.value = null
      copyTimer = null
    }, 1500)
  } catch {
    copiedPane.value = null
  }
}
</script>

<template>
  <article
    class="agw-tool-card"
    :class="`is-${props.status}`"
    :data-testid="cardTestId"
  >
    <button
      type="button"
      class="agw-tool-head"
      :aria-expanded="expanded"
      :data-testid="`wc-tool-toggle-${props.toolCallId || props.toolName}`"
      @click="toggleExpand"
    >
      <span class="agw-tool-left">
        <AppIcon :name="toolIcon" :size="13" />
        <span class="agw-tool-name agw-mono">{{ props.toolName }}</span>
        <span v-if="props.argsSummary" class="agw-tool-arg agw-mono">{{ props.argsSummary }}</span>
      </span>

      <span class="agw-tool-right">
        <span
          v-if="props.autoApproved"
          class="agw-tool-chip agw-tool-chip--bypass"
          data-testid="wc-tool-auto-approved"
        >
          免审批
        </span>
        <span class="agw-tool-chip" :class="`agw-tool-chip--${props.status}`">
          {{ statusLabel }}
        </span>
        <span v-if="durationLabel" class="agw-tool-dur agw-mono">{{ durationLabel }}</span>
        <span v-if="props.seqLabel" class="agw-tool-seq agw-mono">{{ props.seqLabel }}</span>
        <AppIcon :name="expanded ? 'chevron-down' : 'chevron-right'" :size="13" />
      </span>
    </button>

    <div
      v-if="expanded"
      class="agw-tool-detail"
      :data-testid="`wc-tool-detail-${props.toolCallId || props.toolName}`"
    >
      <section class="agw-tool-pane">
        <div class="agw-tool-pane-head">
          <span>输入参数</span>
          <button
            v-if="formattedArgs"
            type="button"
            class="agw-copy-btn"
            aria-label="复制工具输入参数"
            @click="copyText('args', formattedArgs)"
          >
            <AppIcon :name="copiedPane === 'args' ? 'check' : 'copy'" :size="12" />
            <span>{{ copiedPane === 'args' ? '已复制' : '复制' }}</span>
          </button>
        </div>
        <pre class="agw-tool-pre">{{ formattedArgs || '（无参数）' }}</pre>
      </section>

      <section class="agw-tool-pane">
        <div class="agw-tool-pane-head">
          <span>
            执行输出
            <span v-if="props.truncated" class="agw-tool-trunc" data-testid="wc-tool-truncated"> · 已截断</span>
          </span>
          <button
            v-if="props.outputText"
            type="button"
            class="agw-copy-btn"
            aria-label="复制工具执行输出"
            @click="copyText('out', props.outputText)"
          >
            <AppIcon :name="copiedPane === 'out' ? 'check' : 'copy'" :size="12" />
            <span>{{ copiedPane === 'out' ? '已复制' : '复制' }}</span>
          </button>
        </div>
        <pre class="agw-tool-pre">{{
          props.outputText || (props.status === 'running' || props.status === 'waiting_approval' ? '等待输出…' : '（无输出）')
        }}</pre>
      </section>
    </div>
  </article>
</template>

<style scoped>
.agw-tool-card {
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--bg);
  min-width: 0;
}

.agw-tool-card + .agw-tool-card {
  border-top: 0;
}

.agw-tool-head {
  width: 100%;
  min-height: 32px;
  padding: 5px 10px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-size: 12px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-tool-head:hover:not(:disabled),
  .agw-copy-btn:hover:not(:disabled) {
    background: var(--surface-hover);
  }
}

.agw-tool-left {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 7px;
  color: var(--text-muted);
}

.agw-tool-name {
  font-weight: 600;
  color: var(--text);
  flex: none;
}

.agw-tool-arg {
  min-width: 0;
  font-size: 11.5px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.agw-tool-right {
  flex: none;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--text-muted);
  font-size: 11.5px;
}

.agw-tool-chip {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  font-size: 11px;
  font-weight: 600;
  border-radius: 0;
}

.agw-tool-chip--completed {
  background: var(--ok-bg);
  color: var(--ok-text);
}

.agw-tool-chip--running,
.agw-tool-chip--building {
  background: var(--accent-wash);
  color: var(--accent-deep);
}

.agw-tool-chip--waiting_approval {
  background: var(--warn-bg);
  color: var(--warn-text);
}

.agw-tool-chip--failed {
  background: var(--bad-bg);
  color: var(--bad-text);
}

.agw-tool-chip--bypass {
  background: var(--signal-red-bg);
  color: var(--signal-red-text);
}

.agw-tool-dur,
.agw-tool-seq {
  font-size: 11px;
  color: var(--text-muted);
}

.agw-tool-detail {
  border-top: 1px solid var(--border-subtle);
  background: var(--surface);
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
}

.agw-tool-pane {
  padding: 8px 10px;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 5px;
}

.agw-tool-pane + .agw-tool-pane {
  border-left: 1px solid var(--border-subtle);
}

.agw-tool-pane-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
}

.agw-tool-trunc {
  color: var(--warn-text);
}

.agw-copy-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 6px;
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--bg);
  color: var(--text-muted);
  font-size: 11px;
  transition: background-color var(--duration-fast) var(--ease-out);
}

.agw-tool-pre {
  margin: 0;
  padding: 6px 8px;
  max-height: 160px;
  overflow: auto;
  border: 1px solid var(--border-subtle);
  border-radius: 0;
  background: var(--bg);
  color: var(--text);
  font-family: var(--font-mono);
  font-size: 11.5px;
  line-height: 1.5;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

@media (max-width: 640px) {
  .agw-tool-detail {
    grid-template-columns: 1fr;
  }

  .agw-tool-pane + .agw-tool-pane {
    border-left: 0;
    border-top: 1px solid var(--border-subtle);
  }
}
</style>
