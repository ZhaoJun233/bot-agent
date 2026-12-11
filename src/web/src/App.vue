<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { evaluateCompatibility } from './api/compat'
import {
  ZbaClient,
  ZbaRequestError,
  type ZbaApprovalSummary,
  type ZbaHealth,
  type ZbaMeta,
  type ZbaStatus,
} from './api/zba'
import AgentWorkspaceView from './features/agent-chat/AgentWorkspaceView.vue'
import AuthGate from './features/auth/AuthGate.vue'
import SettingsHub from './features/settings/SettingsHub.vue'
import { useHashRoute, type HashRouteState, type SettingsSectionId } from './shared/router/hash-route'
import { registerAppResources, resetAppResourceSignals } from './shared/sync/app-resources'
import { acquireScheduler, type SyncSubscriber } from './shared/sync/event-scheduler'
import ThemePresetMenu from './shared/ui/ThemePresetMenu.vue'
import ThemeToggle from './shared/ui/ThemeToggle.vue'
import { toUiError, type UiError } from './shared/ui/ui-error'

const token = ref('')
const mode = ref<'read' | 'admin'>('read')
const health = ref<ZbaHealth | null>(null)
const meta = ref<ZbaMeta | null>(null)
const status = ref<ZbaStatus | null>(null)
const approvals = ref<ZbaApprovalSummary[]>([])
const error = ref<UiError | null>(null)
const authError = ref<UiError | null>(null)
const adminError = ref<UiError | null>(null)
const loading = ref(false)
const connecting = ref(false)
const adminPending = ref(false)
const lastSuccessAt = ref<string | null>(null)
const sessionNotice = ref<string | null>(null)

const RAIL_KEY = 'botagent.sidebar.rail'
function readRail(): boolean {
  try { return globalThis.localStorage?.getItem(RAIL_KEY) === '1' } catch { return false }
}
const rail = ref(readRail())
function toggleRail(): void {
  try {
    const storage = globalThis.localStorage
    if (!storage) {
      rail.value = false
      return
    }
    const nextRail = !rail.value
    storage.setItem(RAIL_KEY, nextRail ? '1' : '0')
    rail.value = nextRail
  } catch {
    rail.value = false
  }
}

const agentWorkspaceRef = ref<InstanceType<typeof AgentWorkspaceView> | null>(null)
const settingsHubRef = ref<InstanceType<typeof SettingsHub> | null>(null)
const settingsMounted = ref(false)

let sessionGeneration = 0
let connectSequence = 0
let loadSequence = 0

const client = computed(() => new ZbaClient({ token: token.value }))
const compatibility = computed(() => evaluateCompatibility(meta.value, health.value))
const connected = computed(() => token.value.length > 0 && status.value !== null)
const stale = computed(() => error.value !== null && status.value !== null)
const totalDraftCount = computed(() => settingsHubRef.value?.totalDraftCount ?? 0)

async function handleRouteGuard(from: HashRouteState, _to: HashRouteState): Promise<boolean> {
  if (!connected.value || !settingsHubRef.value) return true
  if (from.view === 'settings') {
    const ok = await settingsHubRef.value.requestLeave('navigate')
    if (!ok) return false
    settingsHubRef.value.discardSecretsOnLeave()
  }
  return true
}

const hashRouter = useHashRoute({
  defaultSection: 'overview',
  guard: handleRouteGuard,
})

watch(
  [connected, () => hashRouter.route.value] as const,
  ([isConnected, next]) => {
    if (isConnected && next.view === 'settings') {
      settingsMounted.value = true
    }
  },
  { immediate: true }
)

function clearSession(noticeOverride?: string): void {
  const hadDrafts = totalDraftCount.value > 0
  if (noticeOverride) {
    sessionNotice.value = noticeOverride
  } else if (hadDrafts) {
    sessionNotice.value = '会话已结束，未保存的配置草稿与秘密输入已清除。'
  }
  settingsHubRef.value?.endSession()
  agentWorkspaceRef.value?.clearSensitiveState()
  settingsMounted.value = false
  sessionGeneration += 1
  token.value = ''
  mode.value = 'read'
  meta.value = null
  status.value = null
  approvals.value = []
  void hashRouter.navigateTo({ view: 'agent' }, () => true)
}

function onAuthExpired(ui: UiError): void {
  if (token.value.length === 0) return
  if (ui.status === 403) {
    mode.value = 'read'
    settingsHubRef.value?.discardSecretsOnLeave()
    agentWorkspaceRef.value?.clearSensitiveState()
    adminError.value = ui
    return
  }
  const hadDrafts = totalDraftCount.value > 0
  clearSession(hadDrafts ? '会话已失效，未保存的配置草稿与秘密输入已清除。' : '管理会话已失效，请重新连接。')
  authError.value = ui
}

function beginSession(value: string): number {
  sessionGeneration += 1
  token.value = value
  mode.value = 'read'
  meta.value = null
  status.value = null
  approvals.value = []
  lastSuccessAt.value = null
  error.value = null
  adminError.value = null
  sessionNotice.value = null
  return sessionGeneration
}

async function reloadApprovals(): Promise<void> {
  const session = sessionGeneration
  const activeClient = client.value
  if (typeof activeClient.listApprovals !== 'function') return
  try {
    const nextApprovals = await activeClient.listApprovals()
    if (session !== sessionGeneration || activeClient !== client.value) return
    approvals.value = nextApprovals
  } catch {
    // 非阻塞宿主摘要读取：审批细分错误由对应子视图自行感知。
  }
}

async function load(): Promise<void> {
  const session = sessionGeneration
  const sequence = ++loadSequence
  const activeClient = client.value
  loading.value = true
  error.value = null

  const current = (): boolean => session === sessionGeneration && sequence === loadSequence

  try {
    const nextHealth = await activeClient.health()
    if (!current()) return
    health.value = nextHealth
    if (token.value.length === 0) return

    const nextMeta = await activeClient.meta()
    if (!current()) return
    const nextStatus = await activeClient.status()
    if (!current()) return
    meta.value = nextMeta
    status.value = nextStatus
    lastSuccessAt.value = new Date().toISOString()
    adminError.value = null
    if (mode.value === 'admin' && !compatibility.value.writesEnabled) mode.value = 'read'
    void reloadApprovals()
  } catch (cause) {
    if (!current()) return
    const ui = toUiError(cause)
    error.value = ui
    if (token.value.length === 0) {
      authError.value = ui
    } else if (cause instanceof ZbaRequestError && (cause.status === 401 || cause.code === 'zba_not_configured')) {
      clearSession()
      authError.value = ui
    }
  } finally {
    if (sequence === loadSequence) loading.value = false
  }
}

async function reloadStatus(): Promise<void> {
  const session = sessionGeneration
  const activeClient = client.value
  const current = (): boolean => session === sessionGeneration && activeClient === client.value
  try {
    const nextMeta = await activeClient.meta()
    if (!current()) return
    const nextStatus = await activeClient.status()
    if (!current()) return
    meta.value = nextMeta
    status.value = nextStatus
    lastSuccessAt.value = new Date().toISOString()
    error.value = null
    adminError.value = null
    if (mode.value === 'admin' && !compatibility.value.writesEnabled) mode.value = 'read'
  } catch (cause) {
    if (!current()) return
    const ui = toUiError(cause)
    error.value = ui
    if (cause instanceof ZbaRequestError && (cause.status === 401 || cause.code === 'zba_not_configured')) {
      onAuthExpired(ui)
    }
    throw cause
  }
}

async function connect(value: string): Promise<void> {
  const attempt = ++connectSequence
  const session = beginSession(value)
  authError.value = null
  connecting.value = true
  try {
    await load()
    if (session === sessionGeneration && status.value === null) authError.value = error.value
  } finally {
    if (attempt === connectSequence) connecting.value = false
  }
}

async function openAgentWorkspace(): Promise<void> {
  await hashRouter.navigateTo({ view: 'agent' })
}

async function openSettingsSection(section: SettingsSectionId = 'overview', ownerId?: string): Promise<void> {
  const ok = await hashRouter.navigateTo({ view: 'settings', section })
  if (!ok) return
  settingsMounted.value = true
  await nextTick()
  if (ownerId) {
    await settingsHubRef.value?.openSection(section, ownerId)
  }
}

function handleSettingsSectionSelect(section: SettingsSectionId): void {
  void hashRouter.navigateTo({ view: 'settings', section }, () => true)
}

function navTrigger(event?: MouseEvent): HTMLElement | null {
  const target = event?.currentTarget
  return target instanceof HTMLElement ? target : null
}

async function lock(event?: MouseEvent): Promise<void> {
  const trigger = navTrigger(event)
  if (settingsHubRef.value && !(await settingsHubRef.value.requestLeave('lock', trigger))) return
  const hadDrafts = totalDraftCount.value > 0
  connectSequence += 1
  loadSequence += 1
  loading.value = false
  connecting.value = false
  authError.value = null
  adminError.value = null
  error.value = null
  lastSuccessAt.value = null
  clearSession(hadDrafts ? '会话已锁定，未保存的配置草稿与秘密输入已清除。' : undefined)
}

async function enableAdmin(): Promise<void> {
  if (adminPending.value) return
  adminError.value = null
  if (!compatibility.value.writesEnabled) {
    adminError.value = { code: 'incompatible_contract', message: '契约不兼容，管理员入口已禁用。' }
    return
  }
  const session = sessionGeneration
  const expectedToken = token.value
  const activeClient = client.value
  if (expectedToken.length === 0) return
  const current = (): boolean => session === sessionGeneration && token.value === expectedToken

  adminPending.value = true
  try {
    const isAdmin = await activeClient.checkAdmin(meta.value?.features.includes('operations.find') === true)
    if (!current()) return
    if (!compatibility.value.writesEnabled) {
      mode.value = 'read'
      adminError.value = { code: 'incompatible_contract', message: '契约已变化，管理员入口已禁用。' }
      return
    }
    if (!isAdmin) {
      mode.value = 'read'
      adminError.value = { code: 'forbidden', message: '当前令牌不能进入管理员模式。', status: 403 }
      return
    }
    mode.value = 'admin'
  } catch (cause) {
    if (!current()) return
    const ui = toUiError(cause)
    adminError.value = ui
    if (cause instanceof ZbaRequestError && cause.status === 401) onAuthExpired(ui)
  } finally {
    if (current()) adminPending.value = false
  }
}

async function disableAdmin(event?: MouseEvent): Promise<void> {
  const trigger = navTrigger(event)
  if (settingsHubRef.value && !(await settingsHubRef.value.requestLeave('downgrade', trigger))) return
  mode.value = 'read'
  adminError.value = null
  settingsHubRef.value?.discardSecretsOnLeave()
  agentWorkspaceRef.value?.clearSensitiveState()
}

function toggleAdminMode(event?: MouseEvent): void {
  if (mode.value === 'admin') void disableAdmin(event)
  else void enableAdmin()
}

const sessionScheduler = ref<ReturnType<typeof acquireScheduler> | null>(null)
let detachSessionAuth: (() => void) | null = null
let detachHostApprovals: (() => void) | null = null

function attachSessionSync(activeClient: ZbaClient, enabled: boolean): void {
  detachHostApprovals?.()
  detachHostApprovals = null
  detachSessionAuth?.()
  detachSessionAuth = null
  sessionScheduler.value?.release()
  sessionScheduler.value = null
  if (!enabled) return
  const shared = acquireScheduler(activeClient)
  detachSessionAuth = shared.scheduler.onAuthFailure((cause) => {
    if (activeClient !== client.value || token.value.length === 0) return
    const ui = toUiError(cause)
    if (cause.status === 401) onAuthExpired(ui)
    else {
      mode.value = 'read'
      settingsHubRef.value?.discardSecretsOnLeave()
      agentWorkspaceRef.value?.clearSensitiveState()
      error.value = ui
      adminError.value = ui
    }
  })
  registerAppResources(shared.scheduler, activeClient, { status: reloadStatus })
  if (typeof activeClient.listApprovals === 'function') {
    const sub: SyncSubscriber = {
      name: 'host-approvals',
      matches: (event) => event.type.startsWith('approval.') || event.type === 'agent.tool.approval.waiting',
      reload: reloadApprovals,
    }
    detachHostApprovals = shared.scheduler.subscribe(sub)
  }
  sessionScheduler.value = shared
}

watch(() => token.value, () => {
  resetAppResourceSignals()
  attachSessionSync(client.value, token.value.length > 0)
}, { immediate: true })

onMounted(() => { void load() })

onBeforeUnmount(() => {
  detachHostApprovals?.()
  detachHostApprovals = null
  detachSessionAuth?.()
  detachSessionAuth = null
  sessionScheduler.value?.release()
  sessionScheduler.value = null
  hashRouter.dispose()
})

const showOverview = () => openSettingsSection('overview')
const openPersonal = () => openSettingsSection('personal')
const openWorkspace = () => openSettingsSection('personal')
const openProviders = () => openSettingsSection('providers')
const openPlatforms = () => openSettingsSection('platforms')
const openPlugins = (_event?: MouseEvent, owner?: string) => openSettingsSection('plugins', owner)
const openExecutionNodes = () => openSettingsSection('execution-nodes')
const openConfiguration = () => openSettingsSection('configuration')
const openTasks = () => openSettingsSection('tasks')
const openTraces = () => openSettingsSection('traces')
const openLogs = () => openSettingsSection('logs')

defineExpose({
  showOverview,
  openAgentWorkspace,
  openPersonal,
  openWorkspace,
  openProviders,
  openPlatforms,
  openPlugins,
  openExecutionNodes,
  openConfiguration,
  openTasks,
  openTraces,
  openLogs,
  lock,
})
</script>

<template>
  <div class="app-shell" :class="[connected ? 'app-shell--console' : 'app-shell--auth', { 'app-shell--rail': connected && rail }]">
    <template v-if="connected">
      <AgentWorkspaceView
        v-show="hashRouter.route.value.view === 'agent'"
        ref="agentWorkspaceRef"
        :client="client"
        :mode="mode"
        :writes-enabled="compatibility.writesEnabled"
        :active="hashRouter.route.value.view === 'agent'"
        :meta="meta"
        :status="status"
        :approvals="approvals"
        :total-settings-draft-count="totalDraftCount"
        :rail="rail"
        @open-settings="(sec) => openSettingsSection(sec ?? 'overview')"
        @toggle-admin="toggleAdminMode()"
        @toggle-rail="toggleRail()"
        @lock="lock()"
        @approvals-changed="reloadApprovals()"
        @auth-expired="onAuthExpired"
      />

      <SettingsHub
        v-if="settingsMounted"
        v-show="hashRouter.route.value.view === 'settings'"
        ref="settingsHubRef"
        :client="client"
        :mode="mode"
        :health="health"
        :meta="meta"
        :status="status"
        :compatibility="compatibility"
        :stale="stale"
        :error="error"
        :admin-error="adminError"
        :last-success-at="lastSuccessAt"
        :busy="loading"
        :admin-pending="adminPending"
        :section="hashRouter.route.value.section"
        :active="hashRouter.route.value.view === 'settings'"
        @select-section="handleSettingsSectionSelect"
        @back-to-agent="openAgentWorkspace()"
        @refresh="load()"
        @enable-admin="enableAdmin()"
        @disable-admin="disableAdmin($event)"
        @toggle-admin="toggleAdminMode($event)"
        @auth-expired="onAuthExpired"
        @lock="lock($event)"
      />
    </template>

    <template v-else>
      <div class="auth-appearance">
        <ThemePresetMenu />
        <ThemeToggle />
      </div>
      <main class="app-main auth-main">
        <AuthGate
          :configured="health?.configured ?? null"
          :contract-version="health?.contractVersion ?? null"
          :error="authError"
          :notice="sessionNotice"
          :busy="connecting"
          :probing="loading && token.length === 0 && !connecting"
          @connect="connect"
        />
      </main>
    </template>
  </div>
</template>
