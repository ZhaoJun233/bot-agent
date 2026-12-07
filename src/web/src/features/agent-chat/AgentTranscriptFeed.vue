<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import type { ZbaAgentAttemptView } from '../../api/zba'
import SafeMarkdown from '../../shared/markdown/SafeMarkdown.vue'
import ActivityTimelineBlock from './ActivityTimelineBlock.vue'
import { rolloutKindLabel, type TranscriptBlock } from './transcript-groups'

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
  isDraftMode: boolean
  hasSession: boolean
  nextBeforeSeq: number | null
  busy: boolean
  expandedReading?: boolean
}>(), {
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

function toggleActivity(blockId: string): void {
  expandedActivityIds[blockId] = !expandedActivityIds[blockId]
}

function toggleCompaction(entryId: string): void {
  expandedCompactionIds[entryId] = !expandedCompactionIds[entryId]
}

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
    return `${props.blocks.length}:${tail?.id ?? ''}`
  },
  () => {
    if (isNearBottom.value && props.blocks.length > 0) {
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

        <template v-for="block in props.blocks" :key="block.id">
          <ActivityTimelineBlock
            v-if="block.type === 'activity'"
            :block="block"
            :expanded="Boolean(expandedActivityIds[block.id])"
            @toggle="toggleActivity"
          />

          <article
            v-else-if="block.entry.kind === 'user_input'"
            class="agw-user-turn"
            :data-testid="`wc-entry-${block.entry.seq}`"
          >
            <div class="agw-user-bubble">
              <div class="agw-turn-meta">
                <strong>本人</strong>
                <span class="agw-mono">第 {{ block.entry.seq }} 步</span>
              </div>
              <p class="agw-user-text">{{ block.entry.contentText }}</p>
            </div>
          </article>

          <article
            v-else-if="block.entry.kind === 'assistant_message'"
            class="agw-assistant-turn"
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
            <div class="agw-compaction-divider">
              <span class="agw-compaction-line" aria-hidden="true" />
              <button
                type="button"
                class="agw-compaction-toggle"
                :aria-expanded="Boolean(expandedCompactionIds[block.entry.entryId])"
                @click="toggleCompaction(block.entry.entryId)"
              >
                上下文压缩摘要 · 第 {{ block.entry.compactionEpoch }} 轮次（第 {{ block.entry.seq }} 步）
                {{ expandedCompactionIds[block.entry.entryId] ? '收起' : '展开' }}
              </button>
              <span class="agw-compaction-line" aria-hidden="true" />
            </div>
            <div
              v-show="Boolean(expandedCompactionIds[block.entry.entryId])"
              class="agw-compaction-body"
            >
              <SafeMarkdown :text="block.entry.contentText" />
            </div>
          </article>

          <article
            v-else-if="block.entry.kind === 'subagent_report'"
            class="agw-subagent-report"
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
            class="agw-system-notice"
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

        <section
          v-if="props.blocks.length === 0"
          class="agw-empty-stage"
          data-testid="agent-empty-stage"
        >
          <h2 class="agw-empty-title">
            {{ props.isDraftMode || !props.hasSession ? '新建 Agent 会话' : '当前会话尚无记录' }}
          </h2>
          <p class="agw-empty-desc">
            {{
              props.isDraftMode || !props.hasSession
                ? '可在下方选择执行节点、工作目录或模型配置；发送首条消息时自动创建会话，也可直接点击「直接创建空会话」。'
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
      v-if="!isNearBottom && props.blocks.length > 0"
      type="button"
      class="agw-scroll-bottom"
      data-testid="agent-scroll-bottom"
      @click="scrollToBottom"
    >
      回到底部 ↓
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
}

.agw-transcript {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  overscroll-behavior: contain;
  padding: 20px 28px 20px;
}

.agw-reading-col {
  width: 100%;
  max-width: clamp(760px, 62vw, var(--reading-max));
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 20px;
  min-width: 0;
  transition: max-width var(--duration) var(--ease-out);
}

.agw-reading-col.is-expanded-reading {
  max-width: var(--reading-expanded);
}

@media (max-width: 1479px) {
  .agw-reading-col {
    max-width: var(--reading-max);
  }
}

.agw-load-older-row {
  display: flex;
  justify-content: center;
}

.agw-load-older-btn {
  min-height: 30px;
  padding: 4px 12px;
  border: 0;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text-muted);
  font-size: var(--text-sm);
  transition: color var(--duration-fast) var(--ease);
}

@media (hover: hover) and (pointer: fine) {
  .agw-load-older-btn:hover:not(:disabled) {
    color: var(--text);
  }
}

.agw-turn-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  gap: 6px;
  font-size: var(--text-sm);
  color: var(--text-soft);
  margin-bottom: 4px;
}

.agw-turn-meta strong {
  color: var(--text-muted);
  font-weight: 600;
  transition: color var(--duration-fast) var(--ease);
}

.agw-user-turn:focus-within .agw-turn-meta strong,
.agw-assistant-turn:focus-within .agw-turn-meta strong {
  color: var(--text);
}

@media (hover: hover) and (pointer: fine) {
  .agw-user-turn:hover .agw-turn-meta strong,
  .agw-assistant-turn:hover .agw-turn-meta strong {
    color: var(--text);
  }
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-trunc-note {
  color: var(--warn-text);
  font-weight: 500;
}

.agw-user-turn {
  display: flex;
  justify-content: flex-end;
  min-width: 0;
}

.agw-user-bubble {
  max-width: min(65ch, 88%);
  padding: 10px 16px;
  border: 0;
  border-radius: var(--radius-lg);
  background: var(--surface-muted);
  min-width: 0;
}

.agw-user-text {
  margin: 0;
  font-size: var(--text-body);
  line-height: 1.6;
  color: var(--text);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.agw-assistant-turn {
  width: 100%;
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  min-width: 0;
  padding: 16px 20px;
  background: var(--surface);
  border: 1px solid var(--border-subtle);
  border-radius: var(--radius-md);
  box-sizing: border-box;
}

.agw-attempt-hint {
  margin-top: 8px;
  min-height: 28px;
  padding: 4px 10px;
  border: 0;
  border-left: 2px solid var(--warn-text);
  border-radius: 0 var(--radius-sm) var(--radius-sm) 0;
  background: var(--warn-bg);
  color: var(--warn-text);
  font-size: var(--text-sm);
  font-weight: 500;
  text-align: left;
  transition: opacity var(--duration-fast) var(--ease);
}

@media (hover: hover) and (pointer: fine) {
  .agw-attempt-hint:hover:not(:disabled) {
    opacity: 0.9;
  }
  .agw-compaction-toggle:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
  .agw-starter-btn:hover:not(:disabled) {
    border-left-color: var(--primary);
    background: var(--accent-tint);
  }
}

.agw-compaction-card {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}

.agw-compaction-divider {
  display: flex;
  align-items: center;
  gap: 12px;
}

.agw-compaction-line {
  flex: 1 1 24px;
  height: 1px;
  background: var(--border-subtle);
}

.agw-compaction-toggle {
  min-height: 28px;
  padding: 2px 8px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-compaction-body {
  padding: 8px 0 8px 14px;
  border: 0;
  border-left: 2px solid var(--border);
  border-radius: 0;
  background: transparent;
}

.agw-subagent-report {
  padding: 10px 0 10px 16px;
  border-left: 2px solid var(--primary);
  min-width: 0;
}

.agw-system-notice {
  padding: 8px 14px;
  border: 0;
  border-left: 2px solid var(--border-strong);
  border-radius: 0 var(--radius-sm) var(--radius-sm) 0;
  background: var(--surface-muted);
  min-width: 0;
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
  margin: 28px auto 8px;
  width: 100%;
  max-width: 660px;
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.agw-empty-title {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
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
  grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
  gap: 10px;
  margin-top: 4px;
}

.agw-starter-btn {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 6px;
  padding: 12px 14px;
  border: 0;
  border-left: 2px solid transparent;
  border-radius: var(--radius-md);
  background: var(--surface-muted);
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
  font-size: var(--text-sm);
  line-height: 1.5;
  color: var(--text-muted);
}

.agw-scroll-bottom {
  position: absolute;
  right: 24px;
  bottom: 16px;
  z-index: 10;
  min-height: 34px;
  padding: 4px 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--text);
  font-size: var(--text-sm);
  box-shadow: var(--shadow-1);
}

@media (min-width: 901px) {
  .agw-reading-col {
    gap: 26px;
  }
}

@media (max-width: 640px) {
  .agw-transcript {
    padding: 16px 14px 20px;
  }

  .agw-user-bubble {
    max-width: 100%;
  }

  .agw-scroll-bottom {
    right: 12px;
    bottom: 8px;
    min-height: 30px;
    padding: 3px 10px;
  }
}
</style>
