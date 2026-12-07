<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type {
  ZbaAgentSearchHitView,
  ZbaApprovalSummary,
  ZbaClient,
  ZbaStatus,
  ZbaSubagentAction,
} from '../../api/zba'
import { errorName, remainingTime, sessionStateName } from '../../shared/friendly'
import type { SettingsSectionId } from '../../shared/router/hash-route'
import AppIcon from '../../shared/ui/AppIcon.vue'
import ErrorNotice from '../../shared/ui/ErrorNotice.vue'
import SignalLineTrack, { type SignalLineStop } from '../../shared/ui/SignalLineTrack.vue'
import { restoreFocus } from '../../shared/ui/focus-restore'
import { toUiError, type UiError } from '../../shared/ui/ui-error'
import AgentApprovalStrip from './AgentApprovalStrip.vue'
import AgentComposerDock from './AgentComposerDock.vue'
import AgentDraftBar from './AgentDraftBar.vue'
import AgentFullAccessModal from './AgentFullAccessModal.vue'
import AgentInspectorDrawer, { type InspectorTab } from './AgentInspectorDrawer.vue'
import AgentQueueStrip from './AgentQueueStrip.vue'
import AgentSearchModal from './AgentSearchModal.vue'
import AgentThreadSidebar from './AgentThreadSidebar.vue'
import AgentTranscriptFeed from './AgentTranscriptFeed.vue'
import { formatBytes } from './transcript-groups'
import { isApprovalForSession, useAgentSessionStore } from './use-agent-session-store'

const props = withDefaults(defineProps<{
  client: ZbaClient
  mode: 'read' | 'admin'
  writesEnabled: boolean
  active: boolean
  status?: ZbaStatus | null
  approvals?: readonly ZbaApprovalSummary[]
  totalSettingsDraftCount?: number
  rail?: boolean
}>(), {
  status: null,
  approvals: undefined,
  totalSettingsDraftCount: 0,
  rail: false,
})

const emit = defineEmits<{
  'open-settings': [section?: SettingsSectionId]
  'toggle-admin': []
  'toggle-rail': []
  lock: []
  'approvals-changed': []
  'auth-expired': [err: UiError]
}>()

const canWrite = computed(() => props.mode === 'admin' && props.writesEnabled)

const error = ref<UiError | null>(null)
const notice = ref<string | null>(null)
const mobileSidebarOpen = ref(false)
const moreMenuOpen = ref(false)
const searchOpen = ref(false)
const inspectorOpen = ref(false)
const inspectorTab = ref<InspectorTab>('subagents')
const highlightedRunId = ref<string | null>(null)
const transcriptScrolled = ref(false)
const fullAccessConfirmOpen = ref(false)
const isUltrawide = ref(typeof window !== 'undefined' ? window.innerWidth >= 1480 : false)
const companionCollapsed = ref(false)

const headerHeadingRef = ref<HTMLElement | null>(null)
const moreWrapRef = ref<HTMLElement | null>(null)
const transcriptRef = ref<InstanceType<typeof AgentTranscriptFeed> | null>(null)
const queueStripRef = ref<InstanceType<typeof AgentQueueStrip> | null>(null)
const inspectorRef = ref<InstanceType<typeof AgentInspectorDrawer> | null>(null)

let searchTriggerEl: HTMLElement | null = null
let inspectorTriggerEl: HTMLElement | null = null
let fullAccessTriggerEl: HTMLElement | null = null
let disconnectEvents: (() => void) | null = null

function handleError(cause: unknown): void {
  const ui = toUiError(cause)
  const resolved = errorName(ui.code)
  error.value = resolved ? { ...ui, message: resolved } : ui
  if (ui.status === 401 || (ui.status === 403 && ui.code === 'forbidden')) {
    emit('auth-expired', ui)
  }
}

function handleNotice(msg: string): void {
  error.value = null
  notice.value = msg
}

const store = useAgentSessionStore({
  getClient: () => props.client,
  canWrite: () => canWrite.value,
  manageApprovals: () => props.approvals === undefined,
  onError: handleError,
  onNotice: handleNotice,
})

const effectiveApprovals = computed<readonly ZbaApprovalSummary[]>(() =>
  props.approvals !== undefined ? props.approvals : store.pendingApprovals.value
)

const selectedSubagentIds = computed(() =>
  new Set(store.subagents.value.map((sub) => sub.childSessionId))
)

const subagentParentMap = computed<Record<string, string>>(() => {
  const map: Record<string, string> = {}
  for (const sub of store.subagents.value) {
    map[sub.childSessionId] = sub.parentSessionId
  }
  return map
})

const sessionApprovals = computed<readonly ZbaApprovalSummary[]>(() => {
  if (store.isDraftMode.value) return []
  const sid = store.selectedSession.value?.sessionId
  if (!sid) return []
  return effectiveApprovals.value.filter((item) =>
    isApprovalForSession(item, sid, selectedSubagentIds.value)
  )
})

const hasAttachedTray = computed(
  () =>
    sessionApprovals.value.length > 0
    || store.pendingInputs.value.length > 0
    || (!store.isDraftMode.value
      && Boolean(store.selectedSession.value)
      && store.effectiveApprovalMode.value === 'full_access')
)

const isCompanionDocked = computed(
  () => canWrite.value && isUltrawide.value && !companionCollapsed.value
)

const expandedReading = computed(
  () => canWrite.value && isUltrawide.value && companionCollapsed.value
)

const inspectorRendered = computed(() => isCompanionDocked.value || inspectorOpen.value)

const agentSignalStops = computed<SignalLineStop[]>(() => {
  if (store.isDraftMode.value || !store.selectedSession.value) return []
  const session = store.selectedSession.value
  const isFullAccess = store.effectiveApprovalMode.value === 'full_access'
  const pendingCount = sessionApprovals.value.length
  const running = store.isRunning.value

  const ingressStop: SignalLineStop = {
    id: 'session-ingress',
    label: running ? '任务执行中' : '消息已入站',
    meta: `第 ${session.headSeq} 步`,
    tone: running ? 'active' : 'ok',
  }

  const onlineRemotes = store.executionTargets.value.filter(
    (item) => item.kind === 'remote' && item.connected
  ).length
  const targetStop: SignalLineStop = {
    id: 'target-check',
    label: session.targetId === 'local.container' ? '本地容器检查' : `节点 ${session.targetId}`,
    meta: onlineRemotes > 0 ? `${onlineRemotes} 台远端在线` : '本地执行就绪',
    tone: 'ok',
  }

  let approvalStop: SignalLineStop
  if (isFullAccess && pendingCount > 0) {
    approvalStop = {
      id: 'approval-gate',
      label: '在途审批末次确认 · 后续将直通',
      meta: `剩余 ${pendingCount} 项`,
      tone: 'warn',
    }
  } else if (isFullAccess) {
    approvalStop = {
      id: 'approval-gate',
      label: '免审批自动放行',
      meta: '完全权限',
      tone: 'bad',
    }
  } else if (pendingCount > 0) {
    const expiry = sessionApprovals.value[0]?.expiresAt
    approvalStop = {
      id: 'approval-gate',
      label: '审批闸口挂起',
      meta: expiry ? remainingTime(expiry) : `${pendingCount} 项`,
      tone: 'warn',
    }
  } else {
    approvalStop = {
      id: 'approval-gate',
      label: '审批受控闸口',
      meta: '按工具逐项确认',
      tone: 'ok',
    }
  }

  return [ingressStop, targetStop, approvalStop]
})

const alertSummary = computed(() => {
  const components = props.status?.components ?? []
  const offlineChannels = components.filter(
    (c) => (c.kind === 'driver' || c.kind === 'platform') && !c.available
  ).length
  const recentErrors = props.status?.recentErrors.length ?? 0
  const count = offlineChannels + recentErrors
  let label: string | null = null
  if (offlineChannels > 0) label = `${offlineChannels} 项通道异常`
  else if (recentErrors > 0) label = `${recentErrors} 项运行告警`
  return { count, label }
})

const headerTitle = computed(() => {
  if (store.isDraftMode.value) return '新会话草稿'
  return store.selectedSession.value?.title ?? 'Agent 会话工作台'
})

const headerTarget = computed(() => {
  if (store.isDraftMode.value) return store.draftConfig.targetId
  return store.selectedSession.value?.targetId ?? ''
})

const headerStateLabel = computed(() => {
  if (store.isDraftMode.value) return '草稿未创建'
  const session = store.selectedSession.value
  if (!session) return ''
  return sessionStateName(session.status, session.activeRunId)
})

function syncUltrawide(): void {
  if (typeof window === 'undefined') return
  isUltrawide.value = window.innerWidth >= 1480
}

function resetUiOverlays(): void {
  mobileSidebarOpen.value = false
  moreMenuOpen.value = false
  searchOpen.value = false
  inspectorOpen.value = false
  fullAccessConfirmOpen.value = false
  highlightedRunId.value = null
  transcriptScrolled.value = false
  transcriptRef.value?.resetExpanded()
  queueStripRef.value?.resetEditing()
  inspectorRef.value?.clearDrafts()
}

function clearSensitiveState(): void {
  error.value = null
  notice.value = null
  resetUiOverlays()
  store.clearSensitiveState()
}

async function refresh(): Promise<void> {
  if (!props.active) return
  void store.loadExecutionTargets()
  if (!canWrite.value) return
  error.value = null
  await store.refresh()
  if (props.approvals === undefined) {
    await store.loadApprovals()
  } else {
    emit('approvals-changed')
  }
}

function openSearchModal(trigger: HTMLElement | null): void {
  if (!canWrite.value) return
  searchTriggerEl = trigger ?? (document.activeElement instanceof HTMLElement ? document.activeElement : null)
  mobileSidebarOpen.value = false
  searchOpen.value = true
}

async function closeSearchModal(): Promise<void> {
  searchOpen.value = false
  await nextTick()
  restoreFocus(searchTriggerEl, headerHeadingRef.value)
  searchTriggerEl = null
}

function openInspector(tab: InspectorTab, trigger?: Event | HTMLElement | null, runId?: string): void {
  if (!canWrite.value) return
  if (trigger instanceof HTMLElement) {
    inspectorTriggerEl = trigger
  } else if (trigger && 'currentTarget' in trigger && trigger.currentTarget instanceof HTMLElement) {
    inspectorTriggerEl = trigger.currentTarget
  } else {
    inspectorTriggerEl = document.activeElement instanceof HTMLElement ? document.activeElement : null
  }
  highlightedRunId.value = runId ?? null
  inspectorTab.value = tab
  moreMenuOpen.value = false
  if (isUltrawide.value) {
    companionCollapsed.value = false
  } else {
    inspectorOpen.value = true
  }
}

async function closeInspector(): Promise<void> {
  highlightedRunId.value = null
  if (isCompanionDocked.value) {
    companionCollapsed.value = true
    return
  }
  inspectorOpen.value = false
  await nextTick()
  restoreFocus(inspectorTriggerEl, headerHeadingRef.value)
  inspectorTriggerEl = null
}

function toggleCompanionDock(): void {
  if (!canWrite.value) return
  if (isUltrawide.value) {
    companionCollapsed.value = !companionCollapsed.value
  } else if (inspectorOpen.value) {
    void closeInspector()
  } else {
    openInspector(inspectorTab.value)
  }
}

function handleNewDraft(): void {
  error.value = null
  notice.value = null
  mobileSidebarOpen.value = false
  moreMenuOpen.value = false
  transcriptScrolled.value = false
  transcriptRef.value?.resetExpanded()
  store.enterDraftSession()
}

async function handleSelectSession(sessionId: string): Promise<void> {
  error.value = null
  notice.value = null
  mobileSidebarOpen.value = false
  moreMenuOpen.value = false
  transcriptScrolled.value = false
  transcriptRef.value?.resetExpanded()
  await store.selectSession(sessionId)
}

async function handleCreateEmptySession(): Promise<void> {
  error.value = null
  await store.createSession()
}

async function handleSubmitComposer(): Promise<void> {
  error.value = null
  await store.submitInput()
}

function handlePrefill(promptText: string): void {
  store.composerText.value = promptText
}

async function handleToggleArchived(value: boolean): Promise<void> {
  store.setIncludeArchived(value)
  await store.refresh()
}

async function handleSessionAction(
  action: 'continue' | 'stop' | 'compact' | 'fork' | 'archive' | 'restore',
  sessionId?: string
): Promise<void> {
  moreMenuOpen.value = false
  error.value = null
  await store.runAction(action, sessionId)
}

async function handleSelectSearchHit(hit: ZbaAgentSearchHitView): Promise<void> {
  store.clearSearch()
  await closeSearchModal()
  await handleSelectSession(hit.sessionId)
}

async function handleControlSubagent(childId: string, action: ZbaSubagentAction, text?: string): Promise<void> {
  error.value = null
  await store.controlSubagent(childId, action, text)
}

async function handleDecideApproval(approvalId: string, approve: boolean): Promise<void> {
  error.value = null
  const ok = await store.decideApproval(approvalId, approve)
  if (ok || props.approvals !== undefined) {
    emit('approvals-changed')
  }
}

async function handleToggleApprovalMode(): Promise<void> {
  error.value = null
  if (store.effectiveApprovalMode.value === 'full_access') {
    if (store.isDraftMode.value || !store.selectedSessionId.value) {
      store.draftConfig.approvalMode = 'tool_level'
      handleNotice('新建会话已恢复为审批受控模式。')
    } else {
      await store.setSessionApprovalMode('tool_level')
    }
    return
  }
  fullAccessTriggerEl = document.activeElement instanceof HTMLElement ? document.activeElement : null
  fullAccessConfirmOpen.value = true
}

async function closeFullAccessModal(): Promise<void> {
  fullAccessConfirmOpen.value = false
  await nextTick()
  restoreFocus(fullAccessTriggerEl, headerHeadingRef.value)
  fullAccessTriggerEl = null
}

async function handleConfirmFullAccess(): Promise<void> {
  error.value = null
  fullAccessConfirmOpen.value = false
  if (store.isDraftMode.value || !store.selectedSessionId.value) {
    store.draftConfig.approvalMode = 'full_access'
    handleNotice('新建会话已预置为完全权限免审批模式。')
  } else {
    await store.setSessionApprovalMode('full_access')
  }
  await nextTick()
  restoreFocus(fullAccessTriggerEl, headerHeadingRef.value)
  fullAccessTriggerEl = null
}

async function handleRevertControlled(): Promise<void> {
  error.value = null
  await store.setSessionApprovalMode('tool_level')
}

function handleOpenSettingsFromDrawer(section: SettingsSectionId): void {
  inspectorOpen.value = false
  emit('open-settings', section)
}

function syncEventSubscription(): void {
  disconnectEvents?.()
  disconnectEvents = null
  if (!props.active) return
  disconnectEvents = store.connectEvents(props.client)
}

function onGlobalKeydown(event: KeyboardEvent): void {
  if (!props.active || !canWrite.value) return
  if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
    event.preventDefault()
    if (searchOpen.value) {
      void closeSearchModal()
    } else {
      openSearchModal(document.activeElement instanceof HTMLElement ? document.activeElement : null)
    }
    return
  }
  if (event.key === 'Escape' && moreMenuOpen.value) {
    moreMenuOpen.value = false
  }
}

function onGlobalClick(event: MouseEvent): void {
  if (!moreMenuOpen.value || !moreWrapRef.value) return
  if (event.target instanceof Node && !moreWrapRef.value.contains(event.target)) {
    moreMenuOpen.value = false
  }
}

watch(
  () => props.approvals,
  (items) => {
    if (items !== undefined) {
      store.syncApprovals(items)
    }
  },
  { immediate: true }
)

watch(canWrite, (writable) => {
  if (!writable) {
    clearSensitiveState()
  } else if (props.active) {
    void refresh()
  }
})

watch(
  () => props.active,
  (isActive) => {
    syncEventSubscription()
    if (isActive) {
      void refresh()
    } else {
      moreMenuOpen.value = false
      mobileSidebarOpen.value = false
    }
  }
)

watch(
  () => props.client,
  () => {
    clearSensitiveState()
    syncEventSubscription()
    if (props.active) {
      void refresh()
    }
  }
)

watch(isUltrawide, (wide) => {
  if (wide && inspectorOpen.value) {
    inspectorOpen.value = false
    companionCollapsed.value = false
  }
})

onMounted(() => {
  syncUltrawide()
  window.addEventListener('resize', syncUltrawide)
  window.addEventListener('keydown', onGlobalKeydown)
  window.addEventListener('click', onGlobalClick)
  syncEventSubscription()
  if (props.active) {
    void refresh()
  }
})

onBeforeUnmount(() => {
  window.removeEventListener('resize', syncUltrawide)
  window.removeEventListener('keydown', onGlobalKeydown)
  window.removeEventListener('click', onGlobalClick)
  disconnectEvents?.()
  disconnectEvents = null
})

const hasDraft = computed(() => store.hasDraft.value)

defineExpose({
  refresh,
  clearSensitiveState,
  hasDraft,
  store,
})
</script>

<template>
  <div class="agw-shell" data-testid="agent-workspace-view">
    <AgentThreadSidebar
      :sessions="store.sessions.value"
      :selected-session-id="store.selectedSessionId.value"
      :is-draft-mode="store.isDraftMode.value"
      :include-archived="store.includeArchived.value"
      :can-write="canWrite"
      :mode="props.mode"
      :rail="props.rail"
      :mobile-open="mobileSidebarOpen"
      :busy="store.busy.value"
      :pending-approvals="effectiveApprovals"
      :subagent-parent-map="subagentParentMap"
      :settings-draft-count="props.totalSettingsDraftCount"
      :alert-count="alertSummary.count"
      :alert-label="alertSummary.label"
      :active="props.active"
      @new-draft="handleNewDraft"
      @select-session="handleSelectSession"
      @open-search="openSearchModal"
      @toggle-archived="handleToggleArchived"
      @fork-session="(id) => handleSessionAction('fork', id)"
      @archive-session="(id) => handleSessionAction('archive', id)"
      @restore-session="(id) => handleSessionAction('restore', id)"
      @open-settings="() => emit('open-settings', 'overview')"
      @toggle-admin="emit('toggle-admin')"
      @toggle-rail="emit('toggle-rail')"
      @lock="emit('lock')"
      @close-mobile="mobileSidebarOpen = false"
    />

    <main class="agw-main-stage">
      <header
        class="agw-topbar"
        :class="{ 'is-scrolled': transcriptScrolled }"
        data-testid="agent-session-header"
      >
        <div class="agw-topbar-left">
          <button
            type="button"
            class="agw-mobile-menu-btn"
            data-testid="agent-mobile-drawer-toggle"
            aria-label="打开线程栏"
            @click="mobileSidebarOpen = true"
          >
            <AppIcon name="sidebar" :size="16" />
          </button>

          <h1 ref="headerHeadingRef" tabindex="-1" class="agw-session-title">
            {{ canWrite ? headerTitle : 'BotAgent 工作台' }}
          </h1>

          <span v-if="canWrite && headerTarget" class="agw-session-meta">
            <span class="agw-mono">{{ headerTarget }}</span>
            <span v-if="headerStateLabel"> · {{ headerStateLabel }}</span>
            <span v-if="store.selectedSession.value" class="agw-mono">
              · 第 {{ store.selectedSession.value.headSeq }} 步
            </span>
          </span>
        </div>

        <div v-if="canWrite" class="agw-topbar-right">
          <button
            v-if="store.isRunning.value"
            type="button"
            class="danger agw-top-btn"
            :disabled="store.busy.value"
            data-testid="wc-stop"
            @click="handleSessionAction('stop')"
          >
            <span class="agw-desktop-label">停止运行</span>
            <span class="agw-mobile-label">停止</span>
          </button>

          <button
            type="button"
            class="agw-top-btn agw-ghost-btn agw-mobile-secondary"
            data-testid="wc-subagents-toggle"
            @click="(e) => openInspector('subagents', e)"
          >
            子代理 ({{ store.subagents.value.length }})
          </button>

          <button
            type="button"
            class="agw-top-btn"
            :class="[
              effectiveApprovals.length > 0 ? 'agw-top-btn--warn' : 'agw-ghost-btn',
              { 'agw-mobile-hide-when-zero': effectiveApprovals.length === 0 },
            ]"
            data-testid="agent-open-approvals"
            @click="(e) => openInspector('approvals', e)"
          >
            <span class="agw-desktop-label">待审批 ({{ effectiveApprovals.length }})</span>
            <span class="agw-mobile-label">审批 ({{ effectiveApprovals.length }})</span>
          </button>

          <button
            type="button"
            class="agw-top-btn agw-ghost-btn agw-mobile-secondary"
            data-testid="agent-open-attempts"
            @click="(e) => openInspector('attempts', e)"
          >
            调用诊断
          </button>

          <button
            type="button"
            class="agw-top-btn agw-ghost-btn"
            data-testid="agent-open-hub-status"
            @click="(e) => openInspector('hub', e)"
          >
            <span class="agw-desktop-label">中枢状态</span>
            <span class="agw-mobile-label">检视</span>
          </button>

          <button
            v-if="isUltrawide"
            type="button"
            class="agw-top-btn agw-ghost-btn agw-companion-toggle"
            :aria-expanded="!companionCollapsed"
            data-testid="agent-companion-toggle"
            @click="toggleCompanionDock"
          >
            {{ companionCollapsed ? '展开伴随栏' : '收起伴随栏' }}
          </button>

          <div ref="moreWrapRef" class="agw-more-wrap">
            <button
              type="button"
              class="agw-top-btn agw-ghost-btn"
              aria-haspopup="menu"
              :aria-expanded="moreMenuOpen"
              data-testid="agent-session-more"
              @click="moreMenuOpen = !moreMenuOpen"
            >
              <span class="agw-desktop-label">更多 ▾</span>
              <span class="agw-mobile-label">更多</span>
            </button>

            <div
              v-if="moreMenuOpen"
              class="agw-more-menu"
              role="menu"
              data-testid="agent-session-more-menu"
            >
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || store.isArchived.value || store.isRunning.value || !store.selectedSession.value"
                data-testid="wc-compact"
                @click="handleSessionAction('compact')"
              >
                压缩摘要
              </button>
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || store.isArchived.value || !store.selectedSession.value"
                data-testid="wc-fork"
                @click="handleSessionAction('fork')"
              >
                独立分叉
              </button>
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || store.isArchived.value || store.isRunning.value || !store.selectedSession.value"
                data-testid="wc-continue"
                @click="handleSessionAction('continue')"
              >
                继续
              </button>
              <button
                v-if="!store.isArchived.value"
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || !store.selectedSession.value"
                data-testid="wc-archive"
                @click="handleSessionAction('archive')"
              >
                归档会话
              </button>
              <button
                v-else
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || !store.selectedSession.value"
                data-testid="wc-restore"
                @click="handleSessionAction('restore')"
              >
                恢复会话
              </button>
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value"
                data-testid="wc-refresh"
                @click="() => { moreMenuOpen = false; void refresh() }"
              >
                刷新当前会话
              </button>
            </div>
          </div>
        </div>
      </header>

      <section
        v-if="!canWrite"
        class="agw-readonly-stage"
        data-testid="agent-readonly-gate"
      >
        <div class="agw-readonly-card">
          <h2>只读保护引导</h2>
          <p>
            当前处于安全只读模式，<code>workspace:owner</code> Agent 会话受管理员权限保护，不会拉取或显示私有历史记录。
          </p>
          <div class="agw-readonly-actions">
            <button
              type="button"
              class="btn primary"
              data-testid="agent-unlock-admin"
              @click="emit('toggle-admin')"
            >
              切换管理员模式以开启 Agent 会话
            </button>
            <button
              type="button"
              class="link-button"
              data-testid="agent-readonly-settings-link"
              @click="emit('open-settings', 'overview')"
            >
              前往设置中心查看系统状态与配置 →
            </button>
          </div>
        </div>
      </section>

      <div v-else class="agw-workspace-body" data-testid="wc-console">
        <div class="agw-center-col">
          <div v-if="error || notice || store.softLimitWarning.value" class="agw-notices-band">
            <div class="agw-reading-wrap" :class="{ 'is-expanded-reading': expandedReading }">
              <ErrorNotice :error="error" />
              <div v-if="notice" class="inline-notice ok" role="status" :data-testid="props.active ? 'ws-notice' : 'agent-ws-notice'">
                {{ notice }}
              </div>
              <div
                v-if="store.softLimitWarning.value"
                class="inline-notice warn"
                role="status"
                data-testid="wc-soft-limit-banner"
              >
                工作台历史总容量已达 {{ formatBytes(store.workspaceTotalBytes.value) }}（软上限 256 MiB），建议及时压缩或归档旧会话。
              </div>
            </div>
          </div>

          <AgentTranscriptFeed
            ref="transcriptRef"
            :blocks="store.transcriptBlocks.value"
            :attempts="store.attempts.value"
            :is-draft-mode="store.isDraftMode.value"
            :has-session="Boolean(store.selectedSession.value)"
            :next-before-seq="store.nextBeforeSeq.value"
            :busy="store.busy.value"
            :expanded-reading="expandedReading"
            @load-older="store.loadOlder()"
            @prefill="handlePrefill"
            @open-attempts="(runId) => openInspector('attempts', null, runId)"
            @scroll-change="(val) => { transcriptScrolled = val }"
          >
            <template #header>
              <SignalLineTrack
                v-if="agentSignalStops.length > 0"
                :stops="agentSignalStops"
                aria-label="会话运行拓扑轨线"
                data-testid="agent-signal-line"
              />
            </template>
          </AgentTranscriptFeed>

          <div class="agw-dock-wrap">
            <div class="agw-reading-wrap agw-dock-stack" :class="{ 'is-expanded-reading': expandedReading }">
              <AgentDraftBar
                v-if="store.isDraftMode.value || !store.selectedSessionId.value"
                :draft-config="store.draftConfig"
                :execution-targets="store.executionTargets.value"
                :busy="store.busy.value"
                :workspace-default-approval-mode="store.workspaceDefaultApprovalMode.value"
                @create-empty="handleCreateEmptySession"
              />

              <div class="agw-dock-capsule">
                <div v-if="hasAttachedTray" class="agw-attached-tray">
                  <AgentApprovalStrip
                    :approvals="sessionApprovals"
                    :busy="store.busy.value"
                    :full-access="store.effectiveApprovalMode.value === 'full_access'"
                    :show-full-access-banner="!store.isDraftMode.value && Boolean(store.selectedSession.value)"
                    @decide="handleDecideApproval"
                    @open-drawer="openInspector('approvals')"
                    @revert-controlled="handleRevertControlled"
                  />

                  <AgentQueueStrip
                    ref="queueStripRef"
                    :items="store.pendingInputs.value"
                    :can-write="canWrite && !store.isArchived.value"
                    :disabled="store.busy.value"
                    @edit="(id, text) => store.editQueueItem(id, text)"
                    @promote="(id) => store.promoteQueueItem(id)"
                    @reorder="(ids) => store.reorderQueue(ids)"
                    @delete="(id) => store.deleteQueueItem(id)"
                  />
                </div>

                <AgentComposerDock
                  :model-value="store.composerText.value"
                  :kind="store.composerKind.value"
                  :is-draft-mode="store.isDraftMode.value || !store.selectedSessionId.value"
                  :is-running="store.isRunning.value"
                  :disabled="store.busy.value"
                  :archived="store.isArchived.value"
                  :attached-top="hasAttachedTray"
                  :approval-mode="store.effectiveApprovalMode.value"
                  :can-toggle-approval-mode="canWrite"
                  @update:model-value="(val) => { store.composerText.value = val }"
                  @update:kind="(val) => { store.composerKind.value = val }"
                  @toggle-approval-mode="handleToggleApprovalMode"
                  @submit="handleSubmitComposer"
                />
              </div>
            </div>
          </div>
        </div>

        <AgentInspectorDrawer
          v-if="isCompanionDocked"
          ref="inspectorRef"
          :open="true"
          :docked="true"
          :session-approval-mode="store.effectiveApprovalMode.value"
          :active-tab="inspectorTab"
          :subagents="store.subagents.value"
          :include-archived-subagents="store.includeArchivedSubagents.value"
          :approvals="effectiveApprovals"
          :selected-session-id="store.selectedSessionId.value"
          :attempts="store.attempts.value"
          :highlighted-run-id="highlightedRunId"
          :status="props.status"
          :execution-targets="store.executionTargets.value"
          :can-write="canWrite"
          :disabled="store.busy.value"
          @close="closeInspector"
          @update:active-tab="(tab) => { inspectorTab = tab }"
          @update:include-archived-subagents="(val) => { store.setIncludeArchivedSubagents(val); void store.refreshSubagents() }"
          @refresh-subagents="store.refreshSubagents()"
          @control-subagent="handleControlSubagent"
          @decide-approval="handleDecideApproval"
          @refresh-attempts="store.loadAttempts()"
          @open-settings="handleOpenSettingsFromDrawer"
        />
      </div>
    </main>

    <AgentInspectorDrawer
      v-if="!isCompanionDocked"
      ref="inspectorRef"
      :open="inspectorOpen"
      :docked="false"
      :session-approval-mode="store.effectiveApprovalMode.value"
      :active-tab="inspectorTab"
      :subagents="store.subagents.value"
      :include-archived-subagents="store.includeArchivedSubagents.value"
      :approvals="effectiveApprovals"
      :selected-session-id="store.selectedSessionId.value"
      :attempts="store.attempts.value"
      :highlighted-run-id="highlightedRunId"
      :status="props.status"
      :execution-targets="store.executionTargets.value"
      :can-write="canWrite"
      :disabled="store.busy.value"
      @close="closeInspector"
      @update:active-tab="(tab) => { inspectorTab = tab }"
      @update:include-archived-subagents="(val) => { store.setIncludeArchivedSubagents(val); void store.refreshSubagents() }"
      @refresh-subagents="store.refreshSubagents()"
      @control-subagent="handleControlSubagent"
      @decide-approval="handleDecideApproval"
      @refresh-attempts="store.loadAttempts()"
      @open-settings="handleOpenSettingsFromDrawer"
    />

    <AgentFullAccessModal
      :open="fullAccessConfirmOpen"
      :has-pending-approvals="sessionApprovals.length > 0"
      :busy="store.busy.value"
      :is-draft-mode="store.isDraftMode.value || !store.selectedSessionId.value"
      @cancel="closeFullAccessModal"
      @confirm="handleConfirmFullAccess"
    />

    <AgentSearchModal
      :open="searchOpen"
      :query="store.searchState.query"
      :searched-query="store.searchState.searchedQuery"
      :hits="store.searchState.hits"
      :searching="store.searchState.searching"
      :disabled="store.busy.value"
      @close="closeSearchModal"
      @update:query="(val) => { store.searchState.query = val }"
      @search="store.searchRollout()"
      @clear="store.clearSearch()"
      @select-hit="handleSelectSearchHit"
    />
  </div>
</template>

<style scoped>
.agw-shell {
  display: flex;
  height: 100dvh;
  width: 100%;
  background: var(--bg);
  color: var(--text);
  overflow: hidden;
  min-width: 0;
}

.agw-main-stage {
  flex: 1 1 auto;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
  background: var(--bg);
}

.agw-topbar {
  flex: 0 0 auto;
  min-height: 46px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 4px 20px;
  border-bottom: 1px solid var(--border);
  background: var(--bg);
  min-width: 0;
  transition: border-color var(--duration-fast) var(--ease-out);
}

.agw-topbar.is-scrolled {
  border-bottom-color: var(--border-strong);
}

.agw-topbar-left {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 10px;
}

.agw-mobile-menu-btn {
  display: none;
  width: 34px;
  min-width: 34px;
  height: 34px;
  min-height: 34px;
  padding: 0;
  place-items: center;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-mobile-menu-btn:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
}

.agw-session-title {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
  letter-spacing: -0.02em;
  color: var(--text);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
}

.agw-session-meta {
  flex: none;
  font-size: var(--text-sm);
  color: var(--text-muted);
  white-space: nowrap;
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-topbar-right {
  flex: none;
  display: flex;
  align-items: center;
  gap: 6px;
}

.agw-top-btn {
  min-height: var(--control-sm);
  padding: 4px 10px;
  font-size: var(--text-sm);
  white-space: nowrap;
}

.agw-ghost-btn {
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text-muted);
  font-weight: 500;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-ghost-btn:hover:not(:disabled) {
    background: var(--surface-muted);
    color: var(--text);
  }
}

.agw-desktop-label {
  display: inline;
}

.agw-mobile-label {
  display: none;
}

.agw-top-btn--warn {
  border: 0;
  border-left: 2px solid var(--warn-text);
  border-radius: var(--radius-sm);
  background: var(--warn-bg);
  color: var(--warn-text);
  font-weight: 600;
}

.agw-more-wrap {
  position: relative;
}

.agw-more-menu {
  position: absolute;
  top: calc(100% + 6px);
  right: 0;
  z-index: 30;
  min-width: 156px;
  padding: 4px;
  border: 1px solid var(--border);
  border-radius: var(--radius-md);
  background: var(--surface);
  box-shadow: var(--shadow-2);
  display: flex;
  flex-direction: column;
  gap: 2px;
  transform-origin: top right;
  animation: popover-in var(--duration-fast) var(--ease-out);
}

.agw-menu-item {
  width: 100%;
  min-height: 32px;
  padding: 6px 10px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--text);
  font-size: var(--text-sm);
  text-align: left;
}

@media (hover: hover) and (pointer: fine) {
  .agw-menu-item:hover:not(:disabled) {
    background: var(--surface-muted);
  }
}

.agw-readonly-stage {
  flex: 1 1 auto;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 24px;
  background: var(--bg);
}

.agw-readonly-card {
  width: min(480px, 100%);
  padding: 28px;
  border: 1px solid var(--border);
  border-radius: var(--radius-xl);
  background: var(--surface);
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.agw-readonly-card h2 {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
}

.agw-readonly-card p {
  margin: 0;
  font-size: var(--text-body);
  line-height: 1.6;
  color: var(--text-muted);
}

.agw-readonly-actions {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 10px;
  margin-top: 6px;
}

.agw-readonly-actions .link-button {
  background: transparent;
  border: 0;
  padding: 4px 2px;
  min-height: 0;
  color: var(--accent-deep);
  font-size: var(--text-sm);
  font-weight: 500;
  text-decoration: none;
}

@media (hover: hover) and (pointer: fine) {
  .agw-readonly-actions .link-button:hover:not(:disabled) {
    background: transparent;
    text-decoration: underline;
  }
}

.agw-workspace-body {
  flex: 1 1 auto;
  min-height: 0;
  min-width: 0;
  display: flex;
  flex-direction: row;
}

.agw-center-col {
  flex: 1 1 auto;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
}

.agw-notices-band {
  flex: 0 0 auto;
  padding: 10px 28px 0;
}

.agw-reading-wrap {
  width: 100%;
  max-width: clamp(760px, 62vw, var(--reading-max));
  margin: 0 auto;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
  transition: max-width var(--duration) var(--ease-out);
}

.agw-reading-wrap.is-expanded-reading {
  max-width: var(--reading-expanded);
}

@media (max-width: 1479px) {
  .agw-reading-wrap {
    max-width: var(--reading-max);
  }
}

.agw-dock-wrap {
  flex: 0 0 auto;
  padding: 4px 28px 10px;
  background: linear-gradient(to bottom, transparent 0%, var(--bg) 14px, var(--bg) 100%);
}

.agw-dock-stack {
  gap: 6px;
}

.agw-dock-capsule {
  display: flex;
  flex-direction: column;
  min-width: 0;
}

.agw-attached-tray {
  display: flex;
  flex-direction: column;
  min-width: 0;
  border: 1px solid var(--border);
  border-bottom: 0;
  border-radius: var(--radius-md) var(--radius-md) 0 0;
  background: var(--surface-muted);
  overflow: hidden;
}

.agw-attached-tray > :deep(* + *) {
  border-top: 1px solid var(--border-subtle);
}

@media (max-width: 900px) {
  .agw-topbar {
    flex-wrap: nowrap;
    min-height: 44px;
    height: 44px;
    padding: 4px 12px;
    gap: 6px;
  }

  .agw-mobile-menu-btn {
    display: inline-grid;
  }

  .agw-session-title {
    font-size: var(--text-body);
  }

  .agw-session-meta,
  .agw-desktop-label,
  .agw-mobile-secondary,
  .agw-mobile-hide-when-zero {
    display: none;
  }

  .agw-mobile-label {
    display: inline;
  }

  .agw-topbar-right {
    width: auto;
    flex-wrap: nowrap;
    gap: 4px;
  }

  .agw-top-btn {
    padding: 4px 7px;
  }

  .agw-notices-band {
    padding: 8px 14px 0;
  }

  .agw-dock-wrap {
    padding: 6px 14px 10px;
  }
}

@media (max-width: 640px) {
  .agw-dock-wrap {
    max-height: 44dvh;
    overflow-y: auto;
    padding: 6px 12px 10px;
  }
}
</style>
