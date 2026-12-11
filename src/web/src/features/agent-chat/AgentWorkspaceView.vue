<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import {
  ZbaRequestError,
  type ZbaAgentSearchHitView,
  type ZbaApprovalSummary,
  type ZbaClient,
  type ZbaMeta,
  type ZbaStatus,
  type ZbaSubagentAction,
} from '../../api/zba'
import { errorName, sessionStateName } from '../../shared/friendly'
import type { SettingsSectionId } from '../../shared/router/hash-route'
import AppIcon from '../../shared/ui/AppIcon.vue'
import ErrorNotice from '../../shared/ui/ErrorNotice.vue'
import ThemePresetMenu from '../../shared/ui/ThemePresetMenu.vue'
import { restoreFocus } from '../../shared/ui/focus-restore'
import { toUiError, type UiError } from '../../shared/ui/ui-error'
import AgentApprovalStrip from './AgentApprovalStrip.vue'
import AgentComposerDock from './AgentComposerDock.vue'
import AgentCwdPicker from './AgentCwdPicker.vue'
import AgentDraftBar from './AgentDraftBar.vue'
import AgentFullAccessModal from './AgentFullAccessModal.vue'
import AgentInspectorDrawer, { type InspectorTab } from './AgentInspectorDrawer.vue'
import AgentQueueStrip from './AgentQueueStrip.vue'
import AgentSearchModal from './AgentSearchModal.vue'
import AgentThreadSidebar from './AgentThreadSidebar.vue'
import AgentTranscriptFeed from './AgentTranscriptFeed.vue'
import PaneResizer from './PaneResizer.vue'
import { formatBytes } from './transcript-groups'
import { isApprovalForSession, useAgentSessionStore } from './use-agent-session-store'
import {
  LEFT_MAX_WIDTH,
  LEFT_MIN_WIDTH,
  LEFT_RESIZE_MIN_VIEWPORT,
  RIGHT_AUTO_DOCK_MIN_VIEWPORT,
  RIGHT_DOCK_MIN_VIEWPORT,
  RIGHT_MAX_WIDTH,
  RIGHT_MIN_WIDTH,
  usePaneResize,
} from './use-pane-resize'

const props = withDefaults(defineProps<{
  client: ZbaClient
  mode: 'read' | 'admin'
  writesEnabled: boolean
  active: boolean
  meta?: ZbaMeta | null
  status?: ZbaStatus | null
  approvals?: readonly ZbaApprovalSummary[]
  totalSettingsDraftCount?: number
  rail?: boolean
}>(), {
  meta: null,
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
const cwdPickerOpen = ref(false)
const inspectorOpen = ref(false)
const inspectorTab = ref<InspectorTab>('subagents')
const highlightedRunId = ref<string | null>(null)
const transcriptScrolled = ref(false)
const fullAccessConfirmOpen = ref(false)
const initialViewport = typeof window !== 'undefined' ? window.innerWidth : RIGHT_AUTO_DOCK_MIN_VIEWPORT
const companionCollapsed = ref(initialViewport < RIGHT_AUTO_DOCK_MIN_VIEWPORT)

const headerHeadingRef = ref<HTMLElement | null>(null)
const moreWrapRef = ref<HTMLElement | null>(null)
const transcriptRef = ref<InstanceType<typeof AgentTranscriptFeed> | null>(null)
const queueStripRef = ref<InstanceType<typeof AgentQueueStrip> | null>(null)
const inspectorRef = ref<InstanceType<typeof AgentInspectorDrawer> | null>(null)
const draftBarRef = ref<InstanceType<typeof AgentDraftBar> | null>(null)

let searchTriggerEl: HTMLElement | null = null
let cwdTriggerEl: HTMLElement | null = null
let inspectorTriggerEl: HTMLElement | null = null
let fullAccessTriggerEl: HTMLElement | null = null
let disconnectEvents: (() => void) | null = null

function handleError(cause: unknown): void {
  const ui = toUiError(cause)
  if (cause instanceof ZbaRequestError && cause.reason === 'target_lock') {
    error.value = { ...ui, message: cause.message }
  } else {
    const resolved = errorName(ui.code)
    error.value = resolved ? { ...ui, message: resolved } : ui
  }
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
  streamEnabled: () => props.active && (props.meta ? props.meta.features.includes('agent.sessions.stream') : true),
  onError: handleError,
  onNotice: handleNotice,
  onApprovalWaiting: () => {
    if (props.approvals !== undefined) {
      emit('approvals-changed')
    }
  },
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
  () => sessionApprovals.value.length > 0 || store.pendingInputs.value.length > 0
)

const canDockCompanion = computed(
  () => paneResize.viewportWidth.value >= RIGHT_DOCK_MIN_VIEWPORT
)

const isAutoDockViewport = computed(
  () => paneResize.viewportWidth.value >= RIGHT_AUTO_DOCK_MIN_VIEWPORT
)

const isCompanionDocked = computed(
  () => canWrite.value && canDockCompanion.value && !companionCollapsed.value
)

const expandedReading = computed(
  () => canWrite.value && canDockCompanion.value && companionCollapsed.value
)

const inspectorRendered = computed(() => isCompanionDocked.value || inspectorOpen.value)

const paneResize = usePaneResize({
  isLeftRail: () => props.rail,
  isRightDocked: () => isCompanionDocked.value,
})

const showLeftResizer = computed(
  () => paneResize.viewportWidth.value >= LEFT_RESIZE_MIN_VIEWPORT && !props.rail
)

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
  if (store.isDraftMode.value || !store.selectedSession.value) return store.draftConfig.targetId
  return store.selectedSession.value.targetId
})

const activeCwd = computed(() => {
  if (store.isDraftMode.value || !store.selectedSession.value) return store.draftConfig.cwd
  return store.selectedSession.value.cwd ?? ''
})

const headerStateLabel = computed(() => {
  if (store.isDraftMode.value) return '草稿未创建'
  const session = store.selectedSession.value
  if (!session) return ''
  return sessionStateName(session.status, session.activeRunId)
})

const composerModelLabel = computed(() => {
  if (store.isDraftMode.value || !store.selectedSession.value) {
    return store.draftConfig.modelProfileId.trim() || '默认模型'
  }
  const latestModel = store.attempts.value[0]?.modelId?.trim()
  return latestModel || '默认模型'
})

const composerTelemetryText = computed(() => {
  if (store.isDraftMode.value || !store.selectedSession.value) return ''
  const s = store.selectedSession.value
  const target = s.targetId === 'local.container' ? '本地容器' : s.targetId
  const parts: string[] = []
  const latestAttempt = store.attempts.value[0]
  if (latestAttempt) {
    parts.push(`↑ ${latestAttempt.promptTokens} · ↓ ${latestAttempt.completionTokens}`)
  }
  parts.push(`第 ${s.headSeq} 步`)
  parts.push(formatBytes(s.rolloutBytes))
  if (store.streamState.value === 'open') {
    parts.push('流式同步')
  } else if (store.streamState.value === 'reconnecting') {
    parts.push('流式重连')
  }
  parts.push(target)
  if (s.cwd) {
    parts.push(s.cwd)
  }
  return parts.join(' · ')
})

function syncViewport(): void {
  const prevWide = paneResize.viewportWidth.value >= RIGHT_AUTO_DOCK_MIN_VIEWPORT
  paneResize.syncViewport()
  const nextWidth = paneResize.viewportWidth.value
  const nowWide = nextWidth >= RIGHT_AUTO_DOCK_MIN_VIEWPORT
  if (!prevWide && nowWide) {
    companionCollapsed.value = false
    inspectorOpen.value = false
  } else if (prevWide && !nowWide && nextWidth < RIGHT_DOCK_MIN_VIEWPORT) {
    companionCollapsed.value = true
  }
}

function resetUiOverlays(): void {
  mobileSidebarOpen.value = false
  moreMenuOpen.value = false
  searchOpen.value = false
  cwdPickerOpen.value = false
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
  if (isAutoDockViewport.value || isCompanionDocked.value) {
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
  if (canDockCompanion.value) {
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

async function handleSelectSidebarTarget(targetId: string): Promise<void> {
  if (store.isRunning.value && !store.isDraftMode.value) {
    handleNotice('会话运行中禁止切换节点/目录以防执行漂移')
    return
  }
  if (store.isDraftMode.value || !store.selectedSession.value) {
    store.draftConfig.targetId = targetId
    return
  }
  await store.updateSelectedSessionTarget(targetId, activeCwd.value)
}

function handleFocusCwd(trigger?: HTMLElement | null): void {
  if (!canWrite.value) return
  if (store.isRunning.value && !store.isDraftMode.value) {
    handleNotice('会话运行中禁止切换节点/目录以防执行漂移')
    return
  }
  mobileSidebarOpen.value = false
  cwdTriggerEl = trigger ?? (document.activeElement instanceof HTMLElement ? document.activeElement : null)
  cwdPickerOpen.value = true
}

async function closeCwdPicker(): Promise<void> {
  cwdPickerOpen.value = false
  await nextTick()
  restoreFocus(cwdTriggerEl, headerHeadingRef.value)
  cwdTriggerEl = null
}

async function handleApplyCwd(payload: { targetId: string; cwd: string }): Promise<void> {
  error.value = null
  const ok = await store.updateSelectedSessionTarget(payload.targetId, payload.cwd)
  if (ok) {
    await closeCwdPicker()
  }
}

async function handleSelectSession(sessionId: string): Promise<void> {
  error.value = null
  notice.value = null
  mobileSidebarOpen.value = false
  moreMenuOpen.value = false
  if (store.isDraftMode.value || store.selectedSessionId.value !== sessionId) {
    transcriptScrolled.value = false
    transcriptRef.value?.resetExpanded()
  }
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

watch(
  [
    () => props.active,
    canWrite,
    () => props.client,
    () => props.meta,
    () => store.selectedSessionId.value,
    () => store.isDraftMode.value,
  ],
  ([isActive, writable, _client, _meta, sid, draft]) => {
    const streamSupported = props.meta ? props.meta.features.includes('agent.sessions.stream') : true
    if (isActive && writable && streamSupported && sid && !draft) {
      store.connectLiveStream(sid)
    } else {
      store.disconnectLiveStream()
    }
  },
  { immediate: true }
)

watch(canDockCompanion, (dockable) => {
  if (dockable && inspectorOpen.value) {
    inspectorOpen.value = false
    companionCollapsed.value = false
  }
})

onMounted(() => {
  syncViewport()
  window.addEventListener('resize', syncViewport)
  window.addEventListener('keydown', onGlobalKeydown)
  window.addEventListener('click', onGlobalClick)
  syncEventSubscription()
  if (props.active) {
    void refresh()
  }
})

onBeforeUnmount(() => {
  window.removeEventListener('resize', syncViewport)
  window.removeEventListener('keydown', onGlobalKeydown)
  window.removeEventListener('click', onGlobalClick)
  paneResize.dispose()
  store.disconnectLiveStream()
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
  <div
    class="agw-shell"
    :class="{ 'is-resizing': paneResize.activeSide.value !== null }"
    data-testid="agent-workspace-view"
  >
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
      :execution-targets="store.executionTargets.value"
      :active-target-id="headerTarget || 'local.container'"
      :active-cwd="activeCwd"
      :width-px="paneResize.leftWidth.value"
      :has-adjacent-resizer="showLeftResizer"
      :is-running="store.isRunning.value"
      :full-access="canWrite && store.effectiveApprovalMode.value === 'full_access'"
      @new-draft="handleNewDraft"
      @select-session="handleSelectSession"
      @select-target="handleSelectSidebarTarget"
      @focus-cwd="handleFocusCwd"
      @open-quick-status="() => openInspector('hub')"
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

    <PaneResizer
      v-if="showLeftResizer"
      side="left"
      :value="paneResize.leftWidth.value"
      :min="LEFT_MIN_WIDTH"
      :max="LEFT_MAX_WIDTH"
      :dragging="paneResize.activeSide.value === 'left'"
      test-id="agent-left-resizer"
      label="调整左侧会话栏宽度"
      @drag-start="(e) => paneResize.startResize('left', e)"
      @step="(dx) => paneResize.stepResize('left', dx)"
      @reset="paneResize.resetWidth('left')"
      @bound="(b) => paneResize.setBound('left', b)"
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
            title="打开线程栏"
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
            class="agw-top-btn agw-top-btn--danger"
            :disabled="store.busy.value"
            aria-label="停止运行"
            title="停止当前运行"
            data-testid="wc-stop"
            @click="handleSessionAction('stop')"
          >
            <AppIcon name="stop" :size="14" />
            <span class="agw-top-count">停止</span>
          </button>

          <button
            type="button"
            class="agw-top-btn agw-mobile-secondary"
            :aria-label="`子代理 (${store.subagents.value.length})`"
            :title="`子代理 (${store.subagents.value.length})`"
            data-testid="wc-subagents-toggle"
            @click="(e) => openInspector('subagents', e)"
          >
            <AppIcon name="subagent" :size="15" />
            <span v-if="store.subagents.value.length > 0" class="agw-top-badge agw-mono">
              {{ store.subagents.value.length }}
            </span>
          </button>

          <button
            type="button"
            class="agw-top-btn"
            :class="[
              effectiveApprovals.length > 0 ? 'agw-top-btn--warn' : '',
              { 'agw-mobile-hide-when-zero': effectiveApprovals.length === 0 },
            ]"
            :aria-label="`待审批 (${effectiveApprovals.length})`"
            :title="`待审批 (${effectiveApprovals.length})`"
            data-testid="agent-open-approvals"
            @click="(e) => openInspector('approvals', e)"
          >
            <AppIcon name="shield" :size="15" />
            <span
              v-if="effectiveApprovals.length > 0"
              class="agw-top-badge agw-top-badge--warn agw-mono"
            >
              {{ effectiveApprovals.length }}
            </span>
          </button>

          <button
            type="button"
            class="agw-top-btn agw-mobile-secondary"
            aria-label="调用诊断"
            title="调用诊断"
            data-testid="agent-open-attempts"
            @click="(e) => openInspector('attempts', e)"
          >
            <AppIcon name="traces" :size="15" />
          </button>

          <button
            type="button"
            class="agw-top-btn"
            aria-label="中枢状态"
            title="中枢状态"
            data-testid="agent-open-hub-status"
            @click="(e) => openInspector('hub', e)"
          >
            <AppIcon name="hub" :size="15" />
          </button>

          <div class="agw-top-preset-cell">
            <ThemePresetMenu compact />
          </div>

          <button
            v-if="canDockCompanion"
            type="button"
            class="agw-top-btn agw-companion-toggle"
            :class="{ 'is-active': !companionCollapsed }"
            :aria-expanded="!companionCollapsed"
            :aria-label="companionCollapsed ? '展开伴随栏' : '收起伴随栏'"
            :title="companionCollapsed ? '展开右侧伴随检视栏' : '收起右侧伴随检视栏'"
            data-testid="agent-companion-toggle"
            @click="toggleCompanionDock"
          >
            <AppIcon name="panel-right" :size="15" />
          </button>

          <div ref="moreWrapRef" class="agw-more-wrap">
            <button
              type="button"
              class="agw-top-btn"
              aria-haspopup="menu"
              :aria-expanded="moreMenuOpen"
              aria-label="更多会话操作"
              title="更多会话操作"
              data-testid="agent-session-more"
              @click="moreMenuOpen = !moreMenuOpen"
            >
              <AppIcon name="more" :size="15" />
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
                <AppIcon name="compact" :size="14" />
                <span>压缩摘要</span>
              </button>
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || store.isArchived.value || !store.selectedSession.value"
                data-testid="wc-fork"
                @click="handleSessionAction('fork')"
              >
                <AppIcon name="fork" :size="14" />
                <span>独立分叉</span>
              </button>
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value || store.isArchived.value || store.isRunning.value || !store.selectedSession.value"
                data-testid="wc-continue"
                @click="handleSessionAction('continue')"
              >
                <AppIcon name="play" :size="14" />
                <span>继续</span>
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
                <AppIcon name="archive" :size="14" />
                <span>归档会话</span>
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
                <AppIcon name="restore" :size="14" />
                <span>恢复会话</span>
              </button>
              <button
                type="button"
                role="menuitem"
                class="agw-menu-item"
                :disabled="store.busy.value"
                data-testid="wc-refresh"
                @click="() => { moreMenuOpen = false; void refresh() }"
              >
                <AppIcon name="refresh" :size="14" />
                <span>刷新会话</span>
              </button>
            </div>
          </div>
        </div>
      </header>

      <!-- Mobile <= 768px 2nd-row flush tab strip -->
      <nav
        v-if="canWrite"
        class="agw-mobile-tabs"
        aria-label="移动端视图切换"
        data-testid="agent-mobile-tabs"
      >
        <button
          type="button"
          class="agw-mobile-tab"
          :class="{ 'is-active': mobileSidebarOpen }"
          @click="mobileSidebarOpen = true"
        >
          会话
        </button>
        <button
          type="button"
          class="agw-mobile-tab"
          :class="{ 'is-active': !mobileSidebarOpen && !inspectorRendered }"
          @click="() => { mobileSidebarOpen = false; void closeInspector() }"
        >
          对话
        </button>
        <button
          type="button"
          class="agw-mobile-tab"
          :class="{ 'is-active': inspectorRendered && inspectorTab === 'approvals' }"
          @click="(e) => openInspector('approvals', e)"
        >
          审批({{ effectiveApprovals.length }})
        </button>
        <button
          type="button"
          class="agw-mobile-tab"
          :class="{ 'is-active': inspectorRendered && inspectorTab !== 'approvals' }"
          @click="(e) => openInspector('hub', e)"
        >
          检视
        </button>
      </nav>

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
            :live-run="store.liveRun.value"
            :is-draft-mode="store.isDraftMode.value"
            :has-session="Boolean(store.selectedSession.value)"
            :next-before-seq="store.nextBeforeSeq.value"
            :busy="store.busy.value"
            :expanded-reading="expandedReading"
            @load-older="store.loadOlder()"
            @prefill="handlePrefill"
            @open-attempts="(runId) => openInspector('attempts', null, runId)"
            @scroll-change="(val) => { transcriptScrolled = val }"
          />

          <div class="agw-dock-wrap">
            <div class="agw-reading-wrap agw-dock-stack" :class="{ 'is-expanded-reading': expandedReading }">
              <AgentDraftBar
                v-if="store.isDraftMode.value || !store.selectedSessionId.value"
                ref="draftBarRef"
                :draft-config="store.draftConfig"
                :execution-targets="store.executionTargets.value"
                :busy="store.busy.value"
                :workspace-default-approval-mode="store.workspaceDefaultApprovalMode.value"
                @create-empty="handleCreateEmptySession"
                @open-cwd-picker="handleFocusCwd()"
              />

              <div class="agw-dock-capsule">
                <div v-if="hasAttachedTray" class="agw-attached-tray">
                  <AgentApprovalStrip
                    :approvals="sessionApprovals"
                    :busy="store.busy.value"
                    :full-access="store.effectiveApprovalMode.value === 'full_access'"
                    @decide="handleDecideApproval"
                    @open-drawer="openInspector('approvals')"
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
                  :model-label="composerModelLabel"
                  :cwd-label="activeCwd"
                  :telemetry-text="composerTelemetryText"
                  @update:model-value="(val) => { store.composerText.value = val }"
                  @update:kind="(val) => { store.composerKind.value = val }"
                  @toggle-approval-mode="handleToggleApprovalMode"
                  @focus-cwd="handleFocusCwd"
                  @submit="handleSubmitComposer"
                  @stop="handleSessionAction('stop')"
                />
              </div>
            </div>
          </div>
        </div>

        <PaneResizer
          v-if="isCompanionDocked"
          side="right"
          :value="paneResize.rightWidth.value"
          :min="RIGHT_MIN_WIDTH"
          :max="RIGHT_MAX_WIDTH"
          :dragging="paneResize.activeSide.value === 'right'"
          test-id="agent-right-resizer"
          label="调整右侧检视栏宽度"
          @drag-start="(e) => paneResize.startResize('right', e)"
          @step="(dx) => paneResize.stepResize('right', dx)"
          @reset="paneResize.resetWidth('right')"
          @bound="(b) => paneResize.setBound('right', b)"
        />

        <AgentInspectorDrawer
          v-if="isCompanionDocked"
          ref="inspectorRef"
          :open="true"
          :docked="true"
          :width-px="paneResize.rightWidth.value"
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

    <AgentCwdPicker
      :open="cwdPickerOpen"
      :client="props.client"
      :execution-targets="store.executionTargets.value"
      :target-id="headerTarget || 'local.container'"
      :cwd="activeCwd"
      :is-draft-mode="store.isDraftMode.value || !store.selectedSessionId.value"
      :is-running="store.isRunning.value"
      :busy="store.busy.value"
      @close="closeCwdPicker"
      @apply="handleApplyCwd"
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
  width: 100vw;
  background: var(--bg);
  color: var(--text);
  overflow: hidden;
  min-width: 0;
}

.agw-shell.is-resizing {
  cursor: col-resize;
  user-select: none;
}

.agw-shell.is-resizing :deep(.agw-sidebar),
.agw-shell.is-resizing :deep(.agw-inspector-drawer.is-docked) {
  transition: none !important;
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
  flex: 0 0 40px;
  height: 40px;
  display: flex;
  align-items: stretch;
  justify-content: space-between;
  padding: 0;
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
  gap: 8px;
  padding: 0 12px;
}

.agw-mobile-menu-btn {
  display: none;
  width: 36px;
  min-width: 36px;
  height: 39px;
  min-height: 36px;
  padding: 0;
  place-items: center;
  border: 0;
  border-right: 1px solid var(--border);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-session-title {
  margin: 0;
  font-size: 13px;
  font-weight: 600;
  letter-spacing: -0.01em;
  color: var(--text);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  min-width: 0;
}

.agw-session-meta {
  flex: none;
  font-size: 12px;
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
  align-items: stretch;
}

.agw-top-btn {
  min-width: 36px;
  min-height: 39px;
  height: 100%;
  padding: 0 9px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
  border: 0;
  border-left: 1px solid var(--border);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: 12px;
  font-weight: 500;
  white-space: nowrap;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-top-btn.is-active {
  background: var(--accent-wash);
  color: var(--primary);
}

.agw-top-btn--warn {
  background: var(--warn-bg);
  color: var(--warn-text);
  font-weight: 600;
}

.agw-top-btn--danger {
  background: var(--signal-red-bg);
  color: var(--signal-red-text);
  font-weight: 600;
}

.agw-top-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 17px;
  height: 17px;
  padding: 0 4px;
  font-size: 11px;
  font-weight: 600;
  background: var(--signal-teal-bg);
  color: var(--signal-teal);
}

.agw-top-badge--warn {
  background: var(--warn-bg);
  color: var(--warn-text);
}

.agw-top-count {
  font-size: 11.5px;
}

.agw-top-preset-cell {
  display: inline-flex;
  align-items: stretch;
  border-left: 1px solid var(--border);
}

.agw-more-wrap {
  position: relative;
  display: inline-flex;
  align-items: stretch;
}

.agw-more-menu {
  position: absolute;
  top: calc(100% + 1px);
  right: 0;
  z-index: 30;
  min-width: 152px;
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  display: flex;
  flex-direction: column;
  transform-origin: top right;
  animation: popover-in var(--duration-fast) var(--ease-out);
}

.agw-menu-item {
  width: 100%;
  min-height: 34px;
  padding: 6px 10px;
  display: flex;
  align-items: center;
  gap: 8px;
  border: 0;
  border-bottom: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-size: var(--text-sm);
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out);
}

.agw-menu-item:last-child {
  border-bottom: 0;
}

.agw-mobile-tabs {
  display: none;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  border-bottom: 1px solid var(--border);
  background: var(--surface);
  flex: 0 0 40px;
  height: 40px;
}

.agw-mobile-tab {
  min-height: 39px;
  height: 100%;
  padding: 0 4px;
  border: 0;
  border-right: 1px solid var(--border);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: 12px;
  font-weight: 500;
  white-space: nowrap;
}

.agw-mobile-tab:last-child {
  border-right: 0;
}

.agw-mobile-tab.is-active {
  background: var(--accent-wash);
  color: var(--accent-deep);
  font-weight: 600;
  box-shadow: inset 0 -2px 0 var(--primary);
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
  border-radius: 0;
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

.agw-workspace-body {
  flex: 1 1 auto;
  min-height: 0;
  min-width: 0;
  display: flex;
  flex-direction: row;
}

.agw-center-col {
  flex: 1 1 auto;
  min-width: 420px;
  min-height: 0;
  display: flex;
  flex-direction: column;
  background: var(--bg);
}

.agw-notices-band {
  flex: 0 0 auto;
  border-bottom: 1px solid var(--border);
  padding: 8px 14px;
  background: var(--surface);
}

.agw-reading-wrap {
  width: 100%;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.agw-dock-wrap {
  flex: 0 0 auto;
  padding: 0;
  border-top: 1px solid var(--border);
  background: var(--bg);
}

.agw-dock-stack {
  gap: 0;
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
  border: 0;
  border-bottom: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  overflow: hidden;
}

.agw-attached-tray > :deep(* + *) {
  border-top: 1px solid var(--border-subtle);
}

@media (hover: hover) and (pointer: fine) {
  .agw-mobile-menu-btn:hover:not(:disabled),
  .agw-top-btn:hover:not(:disabled),
  .agw-menu-item:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text);
  }

  .agw-top-btn--danger:hover:not(:disabled) {
    background: var(--signal-red);
    color: var(--on-signal-red);
  }

  .agw-readonly-actions .link-button:hover:not(:disabled) {
    background: transparent;
    text-decoration: underline;
  }
}

@media (max-width: 900px) {
  .agw-center-col {
    min-width: 0;
  }

  .agw-topbar {
    height: 44px;
    flex-basis: 44px;
  }

  .agw-topbar-left {
    padding: 0 8px 0 0;
  }

  .agw-mobile-menu-btn {
    display: inline-grid;
    height: 43px;
    width: 40px;
    min-width: 40px;
  }

  .agw-session-title {
    font-size: 13px;
  }

  .agw-session-meta,
  .agw-mobile-secondary,
  .agw-mobile-hide-when-zero {
    display: none;
  }

  .agw-top-btn {
    min-width: 36px;
    min-height: 43px;
    padding: 0 8px;
  }

  .agw-notices-band {
    padding: 8px 12px;
  }
}

@media (max-width: 768px) {
  .agw-mobile-tabs {
    display: grid;
  }
}

@media (max-width: 640px) {
  .agw-dock-wrap {
    max-height: 44dvh;
    overflow-y: auto;
  }
}
</style>
