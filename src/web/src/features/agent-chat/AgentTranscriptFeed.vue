<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import type { ZbaAgentAttemptView } from '../../api/zba'
import SafeMarkdown from '../../shared/markdown/SafeMarkdown.vue'
import AppIcon from '../../shared/ui/AppIcon.vue'
import ActivityTimelineBlock from './ActivityTimelineBlock.vue'
import type { LiveRunState } from './live-run-state'
import ReasoningBlock from './ReasoningBlock.vue'
import ToolCallCard from './ToolCallCard.vue'
import { rolloutKindLabel, summarizeToolArguments, type TranscriptBlock } from './transcript-groups'

const STARTER_PROMPTS = [
  {
    label: '检查 Bot 通道与定时任务状态',
    prompt: '请检查当前 QQ / 飞书消息通道与定时任务运行状态，汇总异常或需要处理的条目。',
  },
  {
    label: '汇总未完成个人待办',
    prompt: '请汇总当前所有未完成的个人待办，按截止时间与优先级整理清单。',
  },
  {
    label: '在受控工作区核查脚本',
    prompt: '请在当前工作区只读核查构建与校验脚本状态，并报告最近一次检查结论。',
  },
] as const

const props = withDefaults(defineProps<{
  blocks: readonly TranscriptBlock[]
  attempts: readonly ZbaAgentAttemptView[]
  liveRun?: LiveRunState | null
  isDraftMode: boolean
  hasSession: boolean
  nextBeforeSeq: number | null
  busy: boolean
  expandedReading?: boolean
}>(), {
  liveRun: null,
  expandedReading: false,
})

const emit = defineEmits<{
  'load-older': []
  prefill: [promptText: string]
  'open-attempts': [runId: string]
  'scroll-change': [scrolled: boolean]
}>()

const feedEl = ref<HTMLElement | null>(null)
const isNearBottom = ref(true)
let lastScrolled = false
const expandedActivityIds = reactive<Record<string, boolean>>({})
const expandedCompactionIds = reactive<Record<string, boolean>>({})
const reasoningPins = reactive<Record<string, boolean | null>>({})
const pinnedActivityRunIds = reactive<Record<string, boolean>>({})
const pinnedToolStates = reactive<Record<string, boolean>>({})
const rafAssistantText = reactive<Record<number, string>>({})
let rafId: number | null = null

const liveReasoningOrdinalByStep = computed<Map<number, number>>(() => {
  const map = new Map<number, number>()
  const live = props.liveRun
  if (!live) return map
  let ordinal = 0
  for (const step of live.steps) {
    if (step.reasoningText.length > 0 || step.reasoningActive) {
      ordinal += 1
      map.set(step.stepIndex, ordinal)
    }
  }
  return map
})

const persistedReasoningOrdinalByEntryId = computed<Map<string, string>>(() => {
  const map = new Map<string, string>()
  const counts = new Map<string, number>()
  for (const block of props.blocks) {
    if (block.type !== 'entry' || block.entry.kind !== 'reasoning') continue
    const runKey = block.entry.runId || 'history'
    const nextOrdinal = (counts.get(runKey) ?? 0) + 1
    counts.set(runKey, nextOrdinal)
    map.set(block.entry.entryId, block.entry.runId ? `${block.entry.runId}:${nextOrdinal}` : block.entry.entryId)
  }
  return map
})

function isActivityBlockExpanded(block: Extract<TranscriptBlock, { type: 'activity' }>): boolean {
  if (block.id in expandedActivityIds) {
    return Boolean(expandedActivityIds[block.id])
  }
  return Boolean(block.runId && pinnedActivityRunIds[block.runId])
}

function toggleActivity(blockId: string): void {
  const block = props.blocks.find((b) => b.type === 'activity' && b.id === blockId)
  const current = block && block.type === 'activity'
    ? isActivityBlockExpanded(block)
    : Boolean(expandedActivityIds[blockId])
  expandedActivityIds[blockId] = !current
}

function toggleCompaction(entryId: string): void {
  expandedCompactionIds[entryId] = !expandedCompactionIds[entryId]
}

function pinReasoning(key: string, open: boolean): void {
  reasoningPins[key] = open
}

function handleLiveToolToggle(runId: string, toolCallId: string, expanded: boolean): void {
  if (!runId) return
  if (toolCallId) {
    pinnedToolStates[`${runId}:${toolCallId}`] = expanded
  }
  if (expanded) {
    pinnedActivityRunIds[runId] = true
    return
  }
  const hasOpenPinnedTool = Object.entries(pinnedToolStates).some(
    ([key, val]) => val && key.startsWith(`${runId}:`)
  )
  pinnedActivityRunIds[runId] = hasOpenPinnedTool
}

function clearRaf(): void {
  if (rafId !== null && typeof globalThis.cancelAnimationFrame === 'function') {
    globalThis.cancelAnimationFrame(rafId)
  }
  rafId = null
}

function syncLiveAssistantText(live: LiveRunState | null): void {
  clearRaf()
  if (!live) {
    for (const k of Object.keys(rafAssistantText)) {
      delete rafAssistantText[Number(k)]
    }
    return
  }

  const flush = (): void => {
    rafId = null
    for (const step of live.steps) {
      rafAssistantText[step.stepIndex] = step.assistantText
    }
  }

  const hasActiveStream = live.steps.some((step) => step.assistantActive && step.assistantText.length > 0)
  if (!hasActiveStream || typeof globalThis.requestAnimationFrame !== 'function') {
    flush()
    return
  }

  const needsImmediateSeed = live.steps.some(
    (step) => step.assistantText.length > 0 && !(step.stepIndex in rafAssistantText)
  )
  if (needsImmediateSeed) {
    flush()
    return
  }

  rafId = globalThis.requestAnimationFrame(flush)
}

watch(
  () => props.liveRun,
  (live) => {
    syncLiveAssistantText(live ?? null)
  },
  { deep: true, immediate: true }
)

onBeforeUnmount(() => {
  clearRaf()
})

function isAttemptIssue(attempt: ZbaAgentAttemptView): boolean {
  const statusLower = attempt.status.trim().toLowerCase()
  const okStatus = statusLower === 'succeeded' || statusLower === 'ok' || statusLower === 'completed'
  return (
    attempt.fallbackReason.trim().length > 0
    || attempt.errorCode.trim().length > 0
    || attempt.safeErrorSummary.trim().length > 0
    || !okStatus
  )
}

interface RunAttemptIssueInfo {
  hasFallback: boolean
  hasError: boolean
}

const attemptIssuesByRun = computed<Map<string, RunAttemptIssueInfo>>(() => {
  const map = new Map<string, RunAttemptIssueInfo>()
  for (const attempt of props.attempts) {
    if (!attempt.runId || !isAttemptIssue(attempt)) continue
    const prev = map.get(attempt.runId) ?? { hasFallback: false, hasError: false }
    const hasFallback = prev.hasFallback || attempt.fallbackReason.trim().length > 0
    const statusLower = attempt.status.trim().toLowerCase()
    const statusErr = !(statusLower === 'succeeded' || statusLower === 'ok' || statusLower === 'completed')
    const hasError = prev.hasError
      || attempt.errorCode.trim().length > 0
      || attempt.safeErrorSummary.trim().length > 0
      || statusErr
    map.set(attempt.runId, { hasFallback, hasError })
  }
  return map
})

const lastAssistantSeqByRun = computed<Map<string, number>>(() => {
  const map = new Map<string, number>()
  for (const block of props.blocks) {
    if (block.type !== 'entry') continue
    const entry = block.entry
    if (entry.kind === 'assistant_message' && entry.runId) {
      map.set(entry.runId, entry.seq)
    }
  }
  return map
})

function attemptHintForEntry(runId: string, seq: number): string | null {
  if (!runId) return null
  if (lastAssistantSeqByRun.value.get(runId) !== seq) return null
  const info = attemptIssuesByRun.value.get(runId)
  if (!info) return null
  if (info.hasError && info.hasFallback) return '本轮调用出现异常与协议回退，查看调用诊断 →'
  if (info.hasError) return '本轮调用出现异常，查看调用诊断 →'
  return '本轮触发协议回退，查看调用诊断 →'
}

function handleScroll(): void {
  const el = feedEl.value
  if (!el) return
  isNearBottom.value = el.scrollHeight - el.scrollTop - el.clientHeight <= 64
  const scrolled = el.scrollTop > 8
  if (scrolled !== lastScrolled) {
    lastScrolled = scrolled
    emit('scroll-change', scrolled)
  }
}

async function scrollToBottom(): Promise<void> {
  await nextTick()
  const el = feedEl.value
  if (!el) return
  el.scrollTop = el.scrollHeight
  isNearBottom.value = true
  const scrolled = el.scrollTop > 8
  if (scrolled !== lastScrolled) {
    lastScrolled = scrolled
    emit('scroll-change', scrolled)
  }
}

watch(
  () => {
    const tail = props.blocks.at(-1)
    const live = props.liveRun
    const liveTail = live?.steps.at(-1)
    const liveSig = live
      ? `${live.runId}:${live.lastSeq}:${live.steps.length}:${liveTail?.reasoningText.length ?? 0}:${liveTail?.assistantText.length ?? 0}:${liveTail?.tools.length ?? 0}`
      : 'none'
    return `${props.blocks.length}:${tail?.id ?? ''}|${liveSig}`
  },
  () => {
    if (isNearBottom.value && (props.blocks.length > 0 || props.liveRun)) {
      void scrollToBottom()
    }
  }
)

function resetExpanded(): void {
  for (const key of Object.keys(expandedActivityIds)) {
    delete expandedActivityIds[key]
  }
  for (const key of Object.keys(expandedCompactionIds)) {
    delete expandedCompactionIds[key]
  }
  for (const key of Object.keys(reasoningPins)) {
    delete reasoningPins[key]
  }
  for (const key of Object.keys(pinnedActivityRunIds)) {
    delete pinnedActivityRunIds[key]
  }
  for (const key of Object.keys(pinnedToolStates)) {
    delete pinnedToolStates[key]
  }
  isNearBottom.value = true
  lastScrolled = false
  emit('scroll-change', false)
}

defineExpose({ resetExpanded, scrollToBottom })
</script>

<template>
  <div class="agw-feed-shell">
    <div
      ref="feedEl"
      class="agw-transcript"
      data-testid="wc-transcript"
      @scroll="handleScroll"
    >
      <div
        class="agw-reading-col"
        :class="{ 'is-expanded-reading': props.expandedReading }"
      >
        <slot name="header" />

        <div v-if="props.nextBeforeSeq !== null" class="agw-load-older-row">
          <button
            type="button"
            class="agw-load-older-btn"
            :disabled="props.busy"
            data-testid="wc-load-older"
            @click="emit('load-older')"
          >
            加载更早记录（第 {{ props.nextBeforeSeq }} 步之前）
          </button>
        </div>

        <div v-else-if="props.blocks.length > 0" class="agw-feed-begin-note">
          <span>会话起始</span>
          <span class="agw-mono"> · 共 {{ props.blocks.length }} 段记录</span>
        </div>

        <template v-for="block in props.blocks" :key="block.id">
          <ActivityTimelineBlock
            v-if="block.type === 'activity'"
            :block="block"
            :expanded="isActivityBlockExpanded(block)"
            :pinned-tool-states="pinnedToolStates"
            @toggle="toggleActivity"
          />

          <div
            v-else-if="block.entry.kind === 'reasoning'"
            :data-testid="`wc-entry-${block.entry.seq}`"
          >
            <ReasoningBlock
              :text="block.entry.contentText"
              :streaming="false"
              :truncated="block.entry.truncated"
              :entry-seq="block.entry.seq"
              :pinned="reasoningPins[persistedReasoningOrdinalByEntryId.get(block.entry.entryId) ?? block.entry.entryId] ?? null"
              @toggle-pin="(open) => pinReasoning(persistedReasoningOrdinalByEntryId.get(block.entry.entryId) ?? block.entry.entryId, open)"
            />
          </div>

          <article
            v-else-if="block.entry.kind === 'user_input'"
            class="agw-msg-band agw-user-turn"
            :data-testid="`wc-entry-${block.entry.seq}`"
          >
            <div class="agw-turn-meta">
              <strong>本人</strong>
              <span class="agw-mono">第 {{ block.entry.seq }} 步</span>
            </div>
            <p class="agw-user-text">{{ block.entry.contentText }}</p>
          </article>

          <article
            v-else-if="block.entry.kind === 'assistant_message'"
            class="agw-msg-band agw-assistant-turn"
            :data-testid="`wc-entry-${block.entry.seq}`"
          >
            <div class="agw-turn-meta">
              <strong>BotAgent</strong>
              <span class="agw-mono">第 {{ block.entry.seq }} 步</span>
              <span v-if="block.entry.truncated" class="agw-trunc-note">已截断</span>
            </div>
            <SafeMarkdown :text="block.entry.contentText" />
            <button
              v-if="attemptHintForEntry(block.entry.runId, block.entry.seq)"
              type="button"
              class="agw-attempt-hint"
              :data-testid="`agent-attempt-hint-${block.entry.seq}`"
              @click="emit('open-attempts', block.entry.runId)"
            >
              {{ attemptHintForEntry(block.entry.runId, block.entry.seq) }}
            </button>
          </article>

          <article
            v-else-if="block.entry.kind === 'compaction_summary'"
            class="agw-compaction-card"
            data-testid="wc-compaction-card"
          >
            <button
              type="button"
              class="agw-compaction-toggle"
              :aria-expanded="Boolean(expandedCompactionIds[block.entry.entryId])"
              @click="toggleCompaction(block.entry.entryId)"
            >
              <span class="agw-compaction-title">
                <AppIcon :name="expandedCompactionIds[block.entry.entryId] ? 'chevron-down' : 'chevron-right'" :size="13" />
                <span>上下文压缩摘要 · 第 {{ block.entry.compactionEpoch }} 轮次（第 {{ block.entry.seq }} 步）</span>
              </span>
              <span class="agw-compaction-state">{{ expandedCompactionIds[block.entry.entryId] ? '收起' : '展开' }}</span>
            </button>
            <div
              v-show="Boolean(expandedCompactionIds[block.entry.entryId])"
              class="agw-compaction-body"
            >
              <SafeMarkdown :text="block.entry.contentText" />
            </div>
          </article>

          <article
            v-else-if="block.entry.kind === 'subagent_report'"
            class="agw-msg-band agw-subagent-report"
            :data-testid="`wc-entry-${block.entry.seq}`"
          >
            <div class="agw-turn-meta">
              <strong>{{ rolloutKindLabel(block.entry.kind) }}</strong>
              <span class="agw-mono">第 {{ block.entry.seq }} 步</span>
              <span v-if="block.entry.truncated" class="agw-trunc-note">已截断</span>
            </div>
            <SafeMarkdown :text="block.entry.contentText" />
          </article>

          <article
            v-else
            class="agw-msg-band agw-system-notice"
            :data-testid="`wc-entry-${block.entry.seq}`"
          >
            <div class="agw-turn-meta">
              <strong>{{ rolloutKindLabel(block.entry.kind) }}</strong>
              <span class="agw-mono">第 {{ block.entry.seq }} 步</span>
              <span v-if="block.entry.truncated" class="agw-trunc-note">已截断</span>
            </div>
            <p class="agw-system-text">{{ block.entry.contentText }}</p>
          </article>
        </template>

        <div
          v-if="props.liveRun"
          class="agw-live-run"
          data-testid="wc-live-run"
          :data-run-id="props.liveRun.runId"
        >
          <template v-for="step in props.liveRun.steps" :key="`${props.liveRun.runId}-step-${step.stepIndex}`">
            <ReasoningBlock
              v-if="step.reasoningText.length > 0 || step.reasoningActive"
              :text="step.reasoningText"
              :streaming="step.reasoningActive"
              :duration-ms="step.reasoningDurationMs"
              :started-at-ms="step.reasoningStartedAtMs"
              :pinned="reasoningPins[`${props.liveRun.runId}:${liveReasoningOrdinalByStep.get(step.stepIndex) ?? step.stepIndex}`] ?? null"
              @toggle-pin="(open) => pinReasoning(`${props.liveRun!.runId}:${liveReasoningOrdinalByStep.get(step.stepIndex) ?? step.stepIndex}`, open)"
            />

            <div
              v-if="step.tools.length > 0"
              class="agw-live-tools"
              data-testid="wc-live-tools"
            >
              <ToolCallCard
                v-for="tool in step.tools"
                :key="tool.toolCallId"
                :tool-call-id="tool.toolCallId"
                :tool-name="tool.toolName"
                :arguments-text="tool.argumentsJson"
                :output-text="tool.outputText"
                :args-summary="summarizeToolArguments(tool.argumentsJson)"
                :status="tool.status"
                :duration-ms="tool.durationMs"
                :auto-approved="tool.autoApproved"
                :truncated="tool.truncated"
                :default-expanded="pinnedToolStates[`${props.liveRun.runId}:${tool.toolCallId}`] ?? true"
                @user-toggle="(open) => handleLiveToolToggle(props.liveRun!.runId, tool.toolCallId, open)"
              />
            </div>

            <article
              v-if="step.assistantText.length > 0 || step.assistantActive"
              class="agw-msg-band agw-assistant-turn agw-live-assistant"
              data-testid="wc-live-assistant"
            >
              <div class="agw-turn-meta">
                <strong>BotAgent</strong>
                <span class="agw-mono">{{ step.assistantActive ? '流式生成中' : '第 ' + step.stepIndex + ' 步' }}</span>
              </div>
              <div class="agw-live-md-wrap">
                <SafeMarkdown :text="rafAssistantText[step.stepIndex] ?? step.assistantText" />
                <span
                  v-if="step.assistantActive"
                  class="agw-stream-cursor"
                  data-testid="wc-stream-cursor"
                  aria-hidden="true"
                />
              </div>
            </article>
          </template>
        </div>

        <section
          v-if="props.blocks.length === 0 && !props.liveRun"
          class="agw-empty-stage"
          data-testid="agent-empty-stage"
        >
          <h2 class="agw-empty-title">
            {{ props.isDraftMode || !props.hasSession ? '新建 Agent 会话' : '当前会话尚无记录' }}
          </h2>
          <p class="agw-empty-desc">
            {{
              props.isDraftMode || !props.hasSession
                ? '可在下方选择执行节点、工作目录或模型配置；发送首条消息时自动创建会话，也可直接创建空会话。'
                : '可在下方输入指令启动本轮运行，或点击常用起点快速预填输入框。'
            }}
          </p>
          <div class="agw-starter-list">
            <button
              v-for="(item, idx) in STARTER_PROMPTS"
              :key="item.label"
              type="button"
              class="agw-starter-btn"
              :data-testid="`agent-starter-${idx}`"
              @click="emit('prefill', item.prompt)"
            >
              <strong>{{ item.label }}</strong>
              <span>{{ item.prompt }}</span>
            </button>
          </div>
        </section>
      </div>
    </div>

    <button
      v-if="!isNearBottom && (props.blocks.length > 0 || props.liveRun)"
      type="button"
      class="agw-scroll-bottom"
      aria-label="回到底部"
      title="回到底部"
      data-testid="agent-scroll-bottom"
      @click="scrollToBottom"
    >
      <AppIcon name="queue" :size="14" />
      <span>回到底部</span>
    </button>
  </div>
</template>

<style scoped>
.agw-feed-shell {
  position: relative;
  flex: 1 1 auto;
  min-height: 0;
  min-width: 0;
  display: flex;
  flex-direction: column;
  background: var(--bg);
}

.agw-transcript {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  overscroll-behavior: contain;
  padding: 0;
}

.agw-reading-col {
  width: 100%;
  min-width: 0;
  display: flex;
  flex-direction: column;
}

.agw-load-older-row {
  display: flex;
  justify-content: center;
  border-bottom: 1px solid var(--border);
  background: var(--surface);
}

.agw-load-older-btn {
  width: 100%;
  min-height: 32px;
  padding: 5px 14px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-feed-begin-note {
  padding: 7px 16px;
  text-align: center;
  font-size: 11.5px;
  color: var(--text-muted);
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg);
}

.agw-msg-band {
  width: 100%;
  min-width: 0;
  padding: 14px 18px;
  border-bottom: 1px solid var(--border);
  border-left: 3px solid transparent;
  box-sizing: border-box;
}

.agw-user-turn {
  background: var(--band-user);
  border-left-color: var(--primary);
}

.agw-assistant-turn {
  background: var(--band-assistant);
  border-left-color: var(--assistant-bar);
  display: flex;
  flex-direction: column;
  align-items: flex-start;
}

.agw-assistant-turn :deep(.safe-md) {
  max-width: min(75ch, 100%);
}

.agw-assistant-turn :deep(.safe-md code) {
  background: var(--code-bg);
  padding: 1px 5px;
}

.agw-live-run {
  display: flex;
  flex-direction: column;
  width: 100%;
  min-width: 0;
}

.agw-live-tools {
  padding: 8px 14px 10px 18px;
  border-bottom: 1px solid var(--border);
  border-left: 3px solid var(--primary);
  background: var(--surface);
  display: flex;
  flex-direction: column;
  gap: 0;
  min-width: 0;
}

.agw-live-md-wrap {
  width: 100%;
  min-width: 0;
}

.agw-stream-cursor {
  display: inline-block;
  width: 7px;
  height: 14px;
  vertical-align: text-bottom;
  margin-top: 2px;
  background: var(--primary);
  animation: agw-feed-blink 0.9s steps(2, start) infinite;
}

@keyframes agw-feed-blink {
  to { visibility: hidden; }
}

@media (prefers-reduced-motion: reduce) {
  .agw-stream-cursor {
    animation: none;
  }
}

.agw-turn-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 8px;
  font-size: 12px;
  color: var(--text-soft);
  margin-bottom: 5px;
}

.agw-turn-meta strong {
  color: var(--text-muted);
  font-weight: 600;
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-trunc-note {
  color: var(--warn-text);
  font-weight: 600;
}

.agw-user-text {
  margin: 0;
  font-size: var(--text-body);
  line-height: 1.62;
  color: var(--text);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.agw-attempt-hint {
  margin-top: 8px;
  min-height: 28px;
  padding: 4px 10px;
  border: 0;
  border-left: 3px solid var(--warn-text);
  border-radius: 0;
  background: var(--warn-bg);
  color: var(--warn-text);
  font-size: var(--text-sm);
  font-weight: 500;
  text-align: left;
  transition: opacity var(--duration-fast) var(--ease-out);
}

.agw-compaction-card {
  width: 100%;
  border-bottom: 1px solid var(--border);
  background: var(--bg);
}

.agw-compaction-toggle {
  width: 100%;
  min-height: 34px;
  padding: 6px 16px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-compaction-title {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}

.agw-compaction-state {
  font-size: 11.5px;
  color: var(--text-soft);
}

.agw-compaction-body {
  padding: 10px 18px 12px 24px;
  border-top: 1px solid var(--border-subtle);
  border-left: 3px solid var(--primary);
  background: var(--surface);
}

.agw-subagent-report {
  background: var(--surface);
  border-left-color: var(--primary);
}

.agw-system-notice {
  background: var(--surface);
  border-left-color: var(--border-strong);
}

.agw-system-text {
  margin: 0;
  font-size: var(--text-sm);
  line-height: 1.6;
  color: var(--text-muted);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.agw-empty-stage {
  margin: 28px auto;
  padding: 0 22px;
  width: 100%;
  max-width: 720px;
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.agw-empty-title {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 700;
  letter-spacing: -0.02em;
  color: var(--text);
}

.agw-empty-desc {
  margin: 0;
  font-size: var(--text-body);
  line-height: 1.6;
  color: var(--text-muted);
}

.agw-starter-list {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
  border-top: 1px solid var(--border);
  border-left: 1px solid var(--border);
  margin-top: 4px;
}

.agw-starter-btn {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 6px;
  padding: 12px 14px;
  border: 0;
  border-right: 1px solid var(--border);
  border-bottom: 1px solid var(--border);
  border-left: 3px solid transparent;
  border-radius: 0;
  background: var(--surface);
  color: var(--text);
  text-align: left;
  transition: border-color var(--duration-fast) var(--ease-out), background-color var(--duration-fast) var(--ease-out);
}

.agw-starter-btn strong {
  font-size: var(--text-sm);
  font-weight: 600;
  color: var(--text);
}

.agw-starter-btn span {
  font-size: 12px;
  line-height: 1.5;
  color: var(--text-muted);
}

.agw-scroll-bottom {
  position: absolute;
  right: 16px;
  bottom: 12px;
  z-index: 10;
  min-height: 32px;
  padding: 4px 10px;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  color: var(--text);
  font-size: 12px;
}

@media (hover: hover) and (pointer: fine) {
  .agw-load-older-btn:hover:not(:disabled),
  .agw-compaction-toggle:hover:not(:disabled),
  .agw-scroll-bottom:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text);
  }

  .agw-attempt-hint:hover:not(:disabled) {
    opacity: 0.9;
  }

  .agw-starter-btn:hover:not(:disabled) {
    border-left-color: var(--primary);
    background: var(--accent-tint);
  }
}

@media (max-width: 640px) {
  .agw-msg-band {
    padding: 12px 14px;
  }

  .agw-empty-stage {
    margin: 18px auto;
    padding: 0 14px;
  }

  .agw-starter-list {
    grid-template-columns: 1fr;
  }
}
</style>
