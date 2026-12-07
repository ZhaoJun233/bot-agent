<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch, type DeepReadonly } from 'vue'
import type {
  ZbaAgentAttemptView,
  ZbaApprovalSummary,
  ZbaStatus,
  ZbaSubagentAction,
  ZbaSubagentSummary,
  ZbaWorkspaceApprovalMode,
} from '../../api/zba'
import { remainingTime, stateName } from '../../shared/friendly'
import type { SettingsSectionId } from '../../shared/router/hash-route'
import AppIcon from '../../shared/ui/AppIcon.vue'
import { useModalIsolation } from '../../shared/ui/modal-isolation'
import type { ExecutionTargetOption } from './use-agent-session-store'

export type InspectorTab = 'subagents' | 'approvals' | 'attempts' | 'hub'

const props = withDefaults(defineProps<{
  open: boolean
  activeTab: InspectorTab
  subagents: readonly DeepReadonly<ZbaSubagentSummary>[]
  includeArchivedSubagents: boolean
  approvals: readonly ZbaApprovalSummary[]
  selectedSessionId: string | null
  attempts: readonly ZbaAgentAttemptView[]
  highlightedRunId: string | null
  status: ZbaStatus | null
  executionTargets: readonly ExecutionTargetOption[]
  canWrite: boolean
  disabled: boolean
  docked?: boolean
  sessionApprovalMode?: ZbaWorkspaceApprovalMode
}>(), {
  docked: false,
  sessionApprovalMode: 'tool_level',
})

const emit = defineEmits<{
  close: []
  'update:activeTab': [tab: InspectorTab]
  'update:includeArchivedSubagents': [value: boolean]
  'refresh-subagents': []
  'control-subagent': [childId: string, action: ZbaSubagentAction, text?: string]
  'decide-approval': [approvalId: string, approve: boolean]
  'refresh-attempts': []
  'open-settings': [section: SettingsSectionId]
}>()

const drawerRef = ref<HTMLElement | null>(null)
const subagentDrafts = reactive<Record<string, string>>({})

useModalIsolation(drawerRef, () => props.open && !props.docked)

const channelSummary = computed(() => {
  const components = props.status?.components ?? []
  const channels = components.filter((c) => c.kind === 'driver' || c.kind === 'platform')
  const online = channels.filter((c) => c.available).length
  const offline = channels.filter((c) => !c.available)
  return { channels, online, offline }
})

const remoteTargetsSummary = computed(() => {
  const remotes = props.executionTargets.filter((t) => t.kind === 'remote')
  const online = remotes.filter((t) => t.connected).length
  return { total: remotes.length, online }
})

function subagentApprovalMode(sub: DeepReadonly<ZbaSubagentSummary>): ZbaWorkspaceApprovalMode {
  return (sub.approvalMode ?? props.sessionApprovalMode) === 'full_access' ? 'full_access' : 'tool_level'
}

function invokeSubagent(childId: string, action: ZbaSubagentAction): void {
  const text = (subagentDrafts[childId] ?? '').trim()
  if ((action === 'send' || action === 'followup' || action === 'steer') && !text) return
  emit('control-subagent', childId, action, text || undefined)
  if (action === 'send' || action === 'followup' || action === 'steer') {
    subagentDrafts[childId] = ''
  }
}

function clearDrafts(): void {
  for (const key of Object.keys(subagentDrafts)) {
    delete subagentDrafts[key]
  }
}

function onKeydown(event: KeyboardEvent): void {
  if (props.open && !props.docked && event.key === 'Escape') {
    event.preventDefault()
    emit('close')
  }
}

watch(
  () => [props.open, props.activeTab] as const,
  ([isOpen, tab]) => {
    if (isOpen && tab === 'attempts' && props.selectedSessionId && props.canWrite) {
      emit('refresh-attempts')
    }
  }
)

onMounted(() => {
  window.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown)
})

defineExpose({ clearDrafts })
</script>

<template>
  <div
    v-if="props.open && !props.docked"
    class="agw-drawer-backdrop"
    aria-hidden="true"
    @click="emit('close')"
  />

  <aside
    v-if="props.open"
    ref="drawerRef"
    class="agw-inspector-drawer"
    :class="{ 'is-docked': props.docked }"
    :role="props.docked ? 'complementary' : 'dialog'"
    :aria-modal="props.docked ? undefined : 'true'"
    :aria-label="props.docked ? '实时检视伴随栏' : '上下文检视抽屉'"
    :data-testid="props.docked ? 'agent-companion-dock' : 'agent-inspector-drawer'"
  >
    <div class="agw-drawer-top">
      <h2>{{ props.docked ? '实时检视伴随栏' : '上下文检视' }}</h2>
      <button
        type="button"
        :class="props.docked ? 'agw-companion-collapse' : 'agw-drawer-close'"
        :data-testid="props.docked ? 'agent-companion-collapse' : 'wc-sub-close'"
        :aria-label="props.docked ? '收起伴随栏' : '关闭检视抽屉'"
        @click="emit('close')"
      >
        <span v-if="props.docked">收起</span>
        <AppIcon name="close" :size="props.docked ? 14 : 16" />
      </button>
    </div>

    <div class="agw-drawer-tabs" role="tablist" aria-label="检视面板">
      <button
        type="button"
        role="tab"
        class="agw-drawer-tab"
        :aria-selected="props.activeTab === 'subagents'"
        data-testid="inspector-tab-subagents"
        @click="emit('update:activeTab', 'subagents')"
      >
        子代理 ({{ props.subagents.length }})
      </button>
      <button
        type="button"
        role="tab"
        class="agw-drawer-tab"
        :aria-selected="props.activeTab === 'approvals'"
        data-testid="inspector-tab-approvals"
        @click="emit('update:activeTab', 'approvals')"
      >
        待审批 ({{ props.approvals.length }})
      </button>
      <button
        type="button"
        role="tab"
        class="agw-drawer-tab"
        :aria-selected="props.activeTab === 'attempts'"
        data-testid="inspector-tab-attempts"
        @click="emit('update:activeTab', 'attempts')"
      >
        调用诊断
      </button>
      <button
        type="button"
        role="tab"
        class="agw-drawer-tab"
        :aria-selected="props.activeTab === 'hub'"
        data-testid="inspector-tab-hub"
        @click="emit('update:activeTab', 'hub')"
      >
        中枢状态
      </button>
    </div>

    <div class="agw-drawer-body">
      <section
        v-if="props.activeTab === 'subagents'"
        class="agw-drawer-panel"
        data-testid="wc-subagent-drawer"
      >
        <div class="agw-panel-bar">
          <label class="agw-inline-check">
            <input
              type="checkbox"
              :checked="props.includeArchivedSubagents"
              data-testid="wc-sub-include-archived"
              @change="emit('update:includeArchivedSubagents', ($event.target as HTMLInputElement).checked)"
            />
            显示已归档
          </label>
          <button
            type="button"
            class="agw-drawer-ghost"
            :disabled="props.disabled || !props.selectedSessionId"
            data-testid="wc-sub-refresh"
            @click="emit('refresh-subagents')"
          >
            刷新
          </button>
        </div>

        <ul v-if="props.subagents.length > 0" class="agw-drawer-list">
          <li
            v-for="sub in props.subagents"
            :key="sub.childSessionId"
            class="agw-drawer-item"
            :data-testid="`wc-sub-card-${sub.childSessionId}`"
          >
            <div class="agw-item-head">
              <strong>{{ sub.title }}</strong>
              <span class="agw-state-tag" :data-testid="`wc-sub-state-${sub.childSessionId}`">
                {{ stateName(sub.state) }}
              </span>
            </div>
            <div class="agw-item-meta">
              <span class="agw-mono">{{ sub.childSessionId }}</span>
              <span v-if="sub.modelProfileId"> · 模型 {{ sub.modelProfileId }}</span>
              <span> · {{ sub.inheritContext ? '继承上下文' : '隔离上下文' }}</span>
              <span class="agw-mono"> · 第 {{ sub.lastReportSeq }} 步</span>
            </div>
            <div class="agw-item-meta">
              <span
                :class="subagentApprovalMode(sub) === 'full_access' ? 'agw-perm-inherit-full' : ''"
                :data-testid="`wc-sub-approval-${sub.childSessionId}`"
              >
                权限继承：{{ subagentApprovalMode(sub) === 'full_access' ? '完全权限 · 免审批' : '审批受控' }}
              </span>
            </div>
            <div class="agw-item-tools">
              <span>授权工具：</span>
              <span v-for="tool in sub.delegatedTools" :key="tool" class="agw-tool-chip">{{ tool }}</span>
              <span v-if="sub.delegatedTools.length === 0">只读默认子集</span>
            </div>
            <div v-if="props.canWrite" class="agw-sub-controls">
              <input
                v-model="subagentDrafts[sub.childSessionId]"
                type="text"
                placeholder="给子代理发送指令或优先插队…"
                :disabled="props.disabled || sub.state === 'archived'"
                :data-testid="`wc-sub-input-${sub.childSessionId}`"
              />
              <div class="agw-btn-row">
                <button
                  type="button"
                  class="btn primary"
                  :disabled="props.disabled || sub.state === 'archived' || !(subagentDrafts[sub.childSessionId] ?? '').trim()"
                  :data-testid="`wc-sub-send-${sub.childSessionId}`"
                  @click="invokeSubagent(sub.childSessionId, 'send')"
                >
                  发送
                </button>
                <button
                  type="button"
                  class="tonal"
                  :disabled="props.disabled || sub.state === 'archived' || !(subagentDrafts[sub.childSessionId] ?? '').trim()"
                  :data-testid="`wc-sub-steer-${sub.childSessionId}`"
                  @click="invokeSubagent(sub.childSessionId, 'steer')"
                >
                  引导
                </button>
                <button
                  type="button"
                  class="tonal"
                  :disabled="props.disabled || sub.state === 'archived'"
                  :data-testid="`wc-sub-stop-${sub.childSessionId}`"
                  @click="invokeSubagent(sub.childSessionId, 'stop')"
                >
                  停止
                </button>
                <button
                  type="button"
                  class="danger"
                  :disabled="props.disabled || sub.state === 'archived'"
                  :data-testid="`wc-sub-archive-${sub.childSessionId}`"
                  @click="invokeSubagent(sub.childSessionId, 'archive')"
                >
                  归档
                </button>
              </div>
            </div>
          </li>
        </ul>

        <p v-else class="agw-empty-copy">
          当前会话尚未派生 1 层异步子代理。
        </p>
      </section>

      <section
        v-else-if="props.activeTab === 'approvals'"
        class="agw-drawer-panel"
        data-testid="inspector-approvals-panel"
      >
        <ul v-if="props.approvals.length > 0" class="agw-drawer-list">
          <li
            v-for="item in props.approvals"
            :key="item.id"
            class="agw-drawer-item"
            :data-testid="`inspector-approval-${item.id}`"
          >
            <div class="agw-item-head">
              <strong class="agw-mono">{{ item.toolId }}</strong>
              <span class="agw-state-tag">{{ remainingTime(item.expiresAt) }}</span>
            </div>
            <p class="agw-item-summary">{{ item.summary }}</p>
            <div class="agw-btn-row">
              <button
                type="button"
                class="btn primary"
                :disabled="props.disabled || !props.canWrite"
                :data-testid="`inspector-approve-${item.id}`"
                @click="emit('decide-approval', item.id, true)"
              >
                同意放行
              </button>
              <button
                type="button"
                class="danger"
                :disabled="props.disabled || !props.canWrite"
                :data-testid="`inspector-reject-${item.id}`"
                @click="emit('decide-approval', item.id, false)"
              >
                拒绝
              </button>
            </div>
          </li>
        </ul>

        <p v-else class="agw-empty-copy">当前没有待审批的工具调用请求。</p>

        <button
          type="button"
          class="link-button agw-link-btn"
          data-testid="inspector-goto-tasks"
          @click="emit('open-settings', 'tasks')"
        >
          查看全部后台任务与审批 →
        </button>
      </section>

      <section
        v-else-if="props.activeTab === 'attempts'"
        class="agw-drawer-panel"
        data-testid="inspector-attempts-panel"
      >
        <div class="agw-panel-bar">
          <span class="agw-panel-note">模型调用诊断明细</span>
          <button
            type="button"
            class="agw-drawer-ghost"
            :disabled="props.disabled || !props.selectedSessionId"
            data-testid="inspector-attempts-refresh"
            @click="emit('refresh-attempts')"
          >
            刷新明细
          </button>
        </div>

        <ul v-if="props.attempts.length > 0" class="agw-drawer-list">
          <li
            v-for="attempt in props.attempts"
            :key="attempt.attemptId"
            class="agw-drawer-item"
            :class="{ 'is-highlighted': props.highlightedRunId && attempt.runId === props.highlightedRunId }"
            :data-testid="`inspector-attempt-${attempt.attemptId}`"
          >
            <div class="agw-item-head">
              <strong class="agw-mono">{{ attempt.modelId }}</strong>
              <span class="agw-state-tag">{{ stateName(attempt.status) }}</span>
            </div>
            <div class="agw-item-meta">
              <span class="agw-mono">第 {{ attempt.stepIndex }}.{{ attempt.attemptIndex }} 步</span>
              <span> · {{ attempt.protocolMode }}</span>
              <span class="agw-mono"> · {{ attempt.durationMs }} 毫秒</span>
            </div>
            <div class="agw-item-meta agw-mono">
              <span>输入 {{ attempt.promptTokens }}</span>
              <span v-if="attempt.cachedPromptTokens !== undefined && attempt.cachedPromptTokens !== null">
                · 缓存 {{ attempt.cachedPromptTokens }}
              </span>
              <span> · 输出 {{ attempt.completionTokens }}</span>
            </div>
            <p v-if="attempt.fallbackReason" class="agw-warn-copy">
              回退原因：{{ attempt.fallbackReason }}
            </p>
            <p v-if="attempt.errorCode || attempt.safeErrorSummary" class="agw-bad-copy">
              {{ [attempt.errorCode, attempt.safeErrorSummary].filter(Boolean).join(' · ') }}
            </p>
          </li>
        </ul>

        <p v-else class="agw-empty-copy">
          {{ props.selectedSessionId ? '当前会话暂无模型调用诊断记录。' : '请先选择一个已创建的会话。' }}
        </p>
      </section>

      <section
        v-else
        class="agw-drawer-panel"
        data-testid="inspector-hub-panel"
      >
        <div class="agw-hub-summary">
          <div v-if="props.selectedSessionId" class="agw-hub-row">
            <span>当前会话权限</span>
            <strong :class="props.sessionApprovalMode === 'full_access' ? 'agw-perm-inherit-full' : ''">
              {{ props.sessionApprovalMode === 'full_access' ? '完全权限 · 免审批' : '审批受控' }}
            </strong>
          </div>
          <div class="agw-hub-row">
            <span>宿主运行状态</span>
            <strong>{{ stateName(props.status?.state ?? 'unknown') }}</strong>
          </div>
          <div class="agw-hub-row">
            <span>Bot 与消息通道</span>
            <strong class="agw-mono">
              {{ channelSummary.online }}/{{ channelSummary.channels.length }} 在线
            </strong>
          </div>
          <div class="agw-hub-row">
            <span>近期系统告警</span>
            <strong class="agw-mono">{{ props.status?.recentErrors.length ?? 0 }} 项</strong>
          </div>
          <div class="agw-hub-row">
            <span>远端执行节点</span>
            <strong class="agw-mono">
              {{ remoteTargetsSummary.online }}/{{ remoteTargetsSummary.total }} 在线
            </strong>
          </div>
        </div>

        <div class="agw-hub-links">
          <button
            type="button"
            class="agw-hub-link-btn"
            data-testid="inspector-goto-platforms"
            @click="emit('open-settings', 'platforms')"
          >
            Bot 与消息通道
          </button>
          <button
            type="button"
            class="agw-hub-link-btn"
            data-testid="inspector-goto-execution-nodes"
            @click="emit('open-settings', 'execution-nodes')"
          >
            执行节点
          </button>
          <button
            type="button"
            class="agw-hub-link-btn"
            data-testid="inspector-goto-personal"
            @click="emit('open-settings', 'personal')"
          >
            自动化与个人
          </button>
          <button
            type="button"
            class="agw-hub-link-btn"
            data-testid="inspector-goto-overview"
            @click="emit('open-settings', 'overview')"
          >
            系统健康概览
          </button>
        </div>
      </section>
    </div>
  </aside>
</template>

<style scoped>
.agw-drawer-backdrop {
  position: fixed;
  inset: 0;
  z-index: 49;
  background: var(--bg);
  opacity: 0.24;
}

.agw-inspector-drawer {
  position: fixed;
  top: 0;
  right: 0;
  bottom: 0;
  z-index: 50;
  width: min(360px, 100vw);
  display: flex;
  flex-direction: column;
  background: var(--surface);
  border-left: 1px solid var(--border);
  box-shadow: var(--shadow-2);
  box-sizing: border-box;
  min-width: 0;
  animation: drawer-slide-in var(--duration) var(--ease-drawer);
}

.agw-inspector-drawer.is-docked {
  position: static;
  top: auto;
  right: auto;
  bottom: auto;
  z-index: auto;
  width: var(--companion-w);
  flex: 0 0 var(--companion-w);
  height: 100%;
  background: var(--bg-soft);
  border-left: 1px solid var(--border);
  box-shadow: none;
  animation: none;
}

@keyframes drawer-slide-in {
  from { opacity: 0.85; clip-path: inset(0 0 0 20px); }
  to { opacity: 1; clip-path: inset(0 0 0 0); }
}

.agw-drawer-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  min-height: 44px;
  padding: 6px 16px;
  border-bottom: 1px solid var(--border);
}

.agw-drawer-top h2 {
  margin: 0;
  font-size: var(--text-sm);
  font-weight: 700;
}

.agw-drawer-close {
  width: 32px;
  min-width: 32px;
  height: 32px;
  min-height: 32px;
  padding: 0;
  display: inline-grid;
  place-items: center;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-companion-collapse {
  min-height: 28px;
  padding: 2px 8px;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  font-weight: 500;
  white-space: nowrap;
}

@media (hover: hover) and (pointer: fine) {
  .agw-drawer-close:hover:not(:disabled),
  .agw-companion-collapse:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
}

.agw-perm-inherit-full {
  color: var(--signal-red-text);
  font-weight: 600;
}

.agw-drawer-tabs {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  border-bottom: 1px solid var(--border);
  background: var(--surface);
}

.agw-drawer-tab {
  min-height: 38px;
  padding: 6px 4px;
  border: 0;
  border-bottom: 2px solid transparent;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  font-weight: 500;
  white-space: nowrap;
}

.agw-drawer-tab[aria-selected="true"] {
  color: var(--accent-deep);
  border-bottom-color: var(--primary);
  background: var(--surface);
  font-weight: 600;
}

.agw-drawer-body {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  overscroll-behavior: contain;
  padding: 14px 16px;
}

.agw-drawer-panel {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 0;
}

.agw-panel-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.agw-panel-note,
.agw-inline-check {
  font-size: var(--text-sm);
  color: var(--text-muted);
  display: inline-flex;
  align-items: center;
  gap: 6px;
}

.agw-drawer-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.agw-drawer-item {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 12px 0;
  border-bottom: 1px solid var(--border-subtle);
  min-width: 0;
}

.agw-drawer-item:last-child {
  border-bottom: 0;
}

.agw-drawer-item.is-highlighted {
  padding-left: 10px;
  border-left: 2px solid var(--primary);
}

.agw-item-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  font-size: var(--text-sm);
}

.agw-state-tag {
  padding: 2px 7px;
  border: 0;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text-muted);
  font-size: var(--text-sm);
  font-weight: 500;
}

.agw-item-meta,
.agw-item-tools {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  font-size: var(--text-sm);
  color: var(--text-muted);
  overflow-wrap: anywhere;
}

.agw-tool-chip {
  font-family: var(--font-mono);
  padding: 1px 6px;
  border: 0;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text);
}

.agw-drawer-ghost {
  min-height: 28px;
  padding: 3px 8px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-size: var(--text-sm);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-drawer-ghost:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
}

.agw-item-summary,
.agw-empty-copy,
.agw-warn-copy,
.agw-bad-copy {
  margin: 0;
  font-size: var(--text-sm);
  line-height: 1.55;
  overflow-wrap: anywhere;
}

.agw-warn-copy {
  color: var(--warn-text);
}

.agw-bad-copy {
  color: var(--bad-text);
}

.agw-sub-controls {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-top: 4px;
}

.agw-sub-controls input {
  width: 100%;
  min-height: var(--control-sm);
  padding: 5px 8px;
  border: 1px solid var(--border-input);
  border-radius: var(--radius-sm);
  background: var(--surface);
  color: var(--text);
  font-size: var(--text-sm);
  box-sizing: border-box;
}

.agw-btn-row {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.agw-btn-row button {
  min-height: var(--control-sm);
  padding-inline: 10px;
  font-size: var(--text-sm);
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-hub-summary {
  display: flex;
  flex-direction: column;
}

.agw-hub-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 10px 0;
  border-bottom: 1px solid var(--border-subtle);
  font-size: var(--text-sm);
}

.agw-hub-row span {
  color: var(--text-muted);
}

.agw-hub-links {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px;
}

.agw-hub-link-btn {
  min-height: var(--control-h);
  padding: 6px 10px;
  border: 0;
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  color: var(--text);
  font-size: var(--text-sm);
  font-weight: 500;
  text-align: center;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-hub-link-btn:hover:not(:disabled) {
    background: var(--accent-soft);
    color: var(--accent-deep);
  }
}

.agw-link-btn {
  align-self: flex-start;
}
</style>
