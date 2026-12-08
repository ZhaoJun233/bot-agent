<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { Compatibility } from '../../api/compat'
import type { ZbaClient, ZbaHealth, ZbaMeta, ZbaStatus } from '../../api/zba'
import type { SettingsSectionId } from '../../shared/router/hash-route'
import AppIcon from '../../shared/ui/AppIcon.vue'
import BrandMark from '../../shared/ui/BrandMark.vue'
import ThemePresetMenu from '../../shared/ui/ThemePresetMenu.vue'
import ThemeToggle from '../../shared/ui/ThemeToggle.vue'
import type { UiError } from '../../shared/ui/ui-error'
import SystemConfigurationPage from '../configuration/SystemConfigurationPage.vue'
import RuntimeLogsPage from '../logs/RuntimeLogsPage.vue'
import OverviewPage from '../overview/OverviewPage.vue'
import PlatformsPage from '../platforms/PlatformsPage.vue'
import PluginsPage from '../plugins/PluginsPage.vue'
import ProvidersPage from '../providers/ProvidersPage.vue'
import TasksPage from '../tasks/TasksPage.vue'
import TracesPage from '../traces/TracesPage.vue'
import AutomationAndPersonalPage from './AutomationAndPersonalPage.vue'
import ExecutionNodesPage from './ExecutionNodesPage.vue'
import {
  SETTINGS_GROUPS,
  SETTINGS_SECTION_MAP,
  normalizeSettingsTarget,
} from './settings-registry'

const props = withDefaults(defineProps<{
  client: ZbaClient
  mode: 'read' | 'admin'
  health: ZbaHealth | null
  meta: ZbaMeta | null
  status: ZbaStatus | null
  compatibility: Compatibility
  stale: boolean
  error: UiError | null
  adminError: UiError | null
  lastSuccessAt: string | null
  busy: boolean
  adminPending: boolean
  section: SettingsSectionId
  active: boolean
}>(), {
  health: null,
  meta: null,
  status: null,
  error: null,
  adminError: null,
  lastSuccessAt: null,
})

const emit = defineEmits<{
  'select-section': [section: SettingsSectionId]
  'back-to-agent': []
  refresh: []
  'enable-admin': []
  'disable-admin': [event?: MouseEvent]
  'toggle-admin': [event?: MouseEvent]
  'auth-expired': [error: UiError]
  lock: [event?: MouseEvent]
}>()

const mounted = ref<Record<SettingsSectionId, boolean>>({
  overview: true,
  platforms: false,
  providers: false,
  'execution-nodes': false,
  plugins: false,
  configuration: false,
  personal: false,
  tasks: false,
  traces: false,
  logs: false,
})

const subviewBusy = ref(false)
const helpDetails = ref<HTMLDetailsElement | null>(null)

const providersPage = ref<InstanceType<typeof ProvidersPage> | null>(null)
const platformsPage = ref<InstanceType<typeof PlatformsPage> | null>(null)
const executionNodesPage = ref<InstanceType<typeof ExecutionNodesPage> | null>(null)
const pluginsPage = ref<InstanceType<typeof PluginsPage> | null>(null)
const configurationPage = ref<InstanceType<typeof SystemConfigurationPage> | null>(null)
const personalPage = ref<InstanceType<typeof AutomationAndPersonalPage> | null>(null)
const tasksPage = ref<InstanceType<typeof TasksPage> | null>(null)
const tracesPage = ref<InstanceType<typeof TracesPage> | null>(null)
const logsPage = ref<InstanceType<typeof RuntimeLogsPage> | null>(null)

const currentGuide = computed(() => SETTINGS_SECTION_MAP[props.section])
const isRefreshing = computed(() => props.busy || subviewBusy.value)

const providersDraftCount = computed(() => providersPage.value?.draftCount ?? 0)
const platformsDraftCount = computed(() => platformsPage.value?.draftCount ?? 0)
const pluginsDraftCount = computed(() => pluginsPage.value?.draftCount ?? 0)
const configDraftCount = computed(() => configurationPage.value?.draftCount ?? 0)
const executionNodesDraftCount = computed(() => executionNodesPage.value?.draftCount ?? 0)
const personalDraftCount = computed(() => personalPage.value?.draftCount ?? 0)

const totalDraftCount = computed(() =>
  providersDraftCount.value
  + platformsDraftCount.value
  + pluginsDraftCount.value
  + configDraftCount.value
  + executionNodesDraftCount.value
  + personalDraftCount.value
)

function draftCountFor(sectionId: SettingsSectionId): number {
  if (sectionId === 'providers') return providersDraftCount.value
  if (sectionId === 'platforms') return platformsDraftCount.value
  if (sectionId === 'plugins') return pluginsDraftCount.value
  if (sectionId === 'configuration') return configDraftCount.value
  if (sectionId === 'execution-nodes') return executionNodesDraftCount.value
  if (sectionId === 'personal') return personalDraftCount.value
  return 0
}

function draftTestIdFor(sectionId: SettingsSectionId): string | undefined {
  if (sectionId === 'configuration') return 'nav-config-draft'
  if (sectionId === 'providers') return 'nav-providers-draft'
  if (sectionId === 'platforms') return 'nav-platforms-draft'
  if (sectionId === 'plugins') return 'nav-plugins-draft'
  if (sectionId === 'execution-nodes') return 'nav-execution-nodes-draft'
  if (sectionId === 'personal') return 'nav-personal-draft'
  return undefined
}

function leaveablePages() {
  return [
    configurationPage.value,
    providersPage.value,
    platformsPage.value,
    executionNodesPage.value,
    pluginsPage.value,
    personalPage.value,
  ]
}

async function requestLeave(
  reason: 'lock' | 'downgrade' | 'navigate',
  trigger?: HTMLElement | null
): Promise<boolean> {
  if (reason === 'lock' || reason === 'downgrade') {
    for (const page of leaveablePages()) {
      if (page && !(await page.requestLeave(reason, trigger))) return false
    }
    discardSecretsOnLeave()
    return true
  }

  const activeSection = props.section
  const targetPage =
    activeSection === 'configuration' ? configurationPage.value
    : activeSection === 'providers' ? providersPage.value
    : activeSection === 'platforms' ? platformsPage.value
    : activeSection === 'execution-nodes' ? executionNodesPage.value
    : activeSection === 'plugins' ? pluginsPage.value
    : activeSection === 'personal' ? personalPage.value
    : null

  if (targetPage && !(await targetPage.requestLeave('navigate', trigger))) {
    return false
  }
  discardSecretsOnLeave()
  return true
}

function discardSecretsOnLeave(): void {
  for (const page of leaveablePages()) {
    page?.discardSecretsOnLeave()
  }
}

function endSession(): void {
  discardSecretsOnLeave()
  configurationPage.value?.endSession()
  mounted.value = {
    overview: true,
    platforms: false,
    providers: false,
    'execution-nodes': false,
    plugins: false,
    configuration: false,
    personal: false,
    tasks: false,
    traces: false,
    logs: false,
  }
  subviewBusy.value = false
}

function reloadCurrent(): Promise<void> {
  const s = props.section
  if (s === 'providers') return providersPage.value?.reload() ?? Promise.resolve()
  if (s === 'platforms') return platformsPage.value?.reload() ?? Promise.resolve()
  if (s === 'execution-nodes') return executionNodesPage.value?.reload() ?? Promise.resolve()
  if (s === 'plugins') return pluginsPage.value?.reload() ?? Promise.resolve()
  if (s === 'configuration') return configurationPage.value?.reload() ?? Promise.resolve()
  if (s === 'personal') return personalPage.value?.reload() ?? Promise.resolve()
  if (s === 'tasks') return tasksPage.value?.reload() ?? Promise.resolve()
  if (s === 'traces') return tracesPage.value?.reload() ?? Promise.resolve()
  if (s === 'logs') return logsPage.value?.reload() ?? Promise.resolve()
  emit('refresh')
  return Promise.resolve()
}

async function openSection(
  target: string,
  ownerId?: string,
  trigger?: HTMLElement | null
): Promise<void> {
  const sectionId = normalizeSettingsTarget(target)
  const sameSection = props.section === sectionId
  if (!sameSection) {
    const ok = await requestLeave('navigate', trigger)
    if (!ok) return
  }

  if (helpDetails.value) helpDetails.value.open = false
  const wasMounted = mounted.value[sectionId]
  mounted.value[sectionId] = true
  if (!sameSection) {
    emit('select-section', sectionId)
  }

  await nextTick()
  if (wasMounted && !sameSection) {
    // ExecutionNodesPage 与 AutomationAndPersonalPage 在 props.active 切为 true 时已通过自身 watcher 刷新，避免双发请求。
    if (sectionId === 'providers') await providersPage.value?.reload()
    else if (sectionId === 'platforms') await platformsPage.value?.reload()
    else if (sectionId === 'plugins') await pluginsPage.value?.reload()
    else if (sectionId === 'configuration') await configurationPage.value?.refreshOnEnter()
    else if (sectionId === 'tasks') await tasksPage.value?.reload()
    else if (sectionId === 'traces') await tracesPage.value?.reload()
  }

  if (props.section !== sectionId && sameSection === false) {
    // Allow parent prop sync to complete one tick if needed.
    await nextTick()
  }

  if (ownerId) {
    if (sectionId === 'providers') {
      if (ownerId === 'models') providersPage.value?.openRoutingSettings()
      else if (ownerId === 'model-providers') providersPage.value?.openProviderByKey('primary')
    } else if (sectionId === 'platforms') {
      platformsPage.value?.openDriverSettingsById(ownerId, trigger)
    } else if (sectionId === 'plugins') {
      pluginsPage.value?.openSettingsById(ownerId, trigger)
    }
  }
}

function handleOverviewNavigate(target: string, event?: MouseEvent, ownerId?: string): void {
  const trigger = event?.currentTarget instanceof HTMLElement ? event.currentTarget : null
  void openSection(target, ownerId, trigger)
}

function handleConfigurationDomain(target: 'providers' | 'platforms' | 'plugins', ownerId?: string): void {
  void openSection(target, ownerId)
}

function handleMobileSelect(event: Event): void {
  const target = event.target as HTMLSelectElement
  const next = normalizeSettingsTarget(target.value)
  if (next === props.section) return
  void openSection(next, undefined, target)
  // 若被拦截，下个 tick 自动与 props.section 对齐。
  void nextTick(() => {
    if (target.value !== props.section) {
      target.value = props.section
    }
  })
}

watch(
  () => props.section,
  (sectionId) => {
    mounted.value[sectionId] = true
  },
  { immediate: true }
)

function closeHelpIfOutside(event: MouseEvent): void {
  const el = helpDetails.value
  if (!el || !el.open) return
  if (event.target instanceof Node && !el.contains(event.target)) el.open = false
}

function closeHelpOnEscape(event: KeyboardEvent): void {
  if (event.key === 'Escape' && helpDetails.value?.open) helpDetails.value.open = false
}

onMounted(() => {
  if (typeof document !== 'undefined') {
    document.addEventListener('click', closeHelpIfOutside)
    document.addEventListener('keydown', closeHelpOnEscape)
  }
})

onBeforeUnmount(() => {
  if (typeof document !== 'undefined') {
    document.removeEventListener('click', closeHelpIfOutside)
    document.removeEventListener('keydown', closeHelpOnEscape)
  }
})

defineExpose({
  openSection,
  requestLeave,
  discardSecretsOnLeave,
  reloadCurrent,
  endSession,
  totalDraftCount,
})
</script>

<template>
  <div class="settings-hub" data-testid="settings-hub">
    <aside class="settings-sidebar" aria-label="设置中心导航">
      <div class="settings-sidebar-brand">
        <span class="brand-badge"><BrandMark :size="22" /></span>
        <div class="settings-brand-copy">
          <strong>BotAgent</strong>
          <span>设置中心</span>
        </div>
      </div>

      <button
        type="button"
        class="settings-back-btn"
        data-testid="settings-back-to-agent"
        @click="emit('back-to-agent')"
      >
        ← 返回 Agent 会话
      </button>

      <nav class="settings-nav" aria-label="设置分组">
        <div v-for="group in SETTINGS_GROUPS" :key="group.id" class="settings-nav-group">
          <p class="settings-nav-group-label" aria-hidden="true">{{ group.label }}</p>
          <button
            v-for="item in group.sections"
            :key="item.id"
            type="button"
            class="settings-nav-item"
            :class="{ active: props.section === item.id }"
            :aria-current="props.section === item.id ? 'page' : undefined"
            :data-testid="`nav-${item.id}`"
            @click="openSection(item.id, undefined, $event.currentTarget as HTMLElement)"
          >
            <AppIcon :name="item.icon" :size="16" />
            <span class="settings-nav-label">{{ item.title }}</span>
            <span
              v-if="draftCountFor(item.id) > 0"
              class="nav-badge"
              :data-testid="draftTestIdFor(item.id)"
            >
              {{ draftCountFor(item.id) }}
            </span>
          </button>
        </div>
      </nav>

      <div class="settings-sidebar-footer">
        <span>控制中枢</span>
        <span class="mono">{{ props.meta?.contractVersion || 'zba-1.0' }}</span>
      </div>
    </aside>

    <div class="settings-frame">
      <!-- 移动端单行导航：返回 + optgroup 分组下拉 -->
      <div class="settings-mobile-bar">
        <button
          type="button"
          class="settings-mobile-back"
          data-testid="settings-back-to-agent-mobile"
          @click="emit('back-to-agent')"
        >
          ← 返回会话
        </button>
        <select
          class="settings-mobile-select"
          aria-label="选择设置子页"
          data-testid="settings-mobile-select"
          :value="props.section"
          @change="handleMobileSelect"
        >
          <optgroup v-for="group in SETTINGS_GROUPS" :key="group.id" :label="group.label">
            <option v-for="item in group.sections" :key="item.id" :value="item.id">
              {{ item.title }}
            </option>
          </optgroup>
        </select>
      </div>

      <header class="topbar settings-topbar">
        <div class="crumbs" aria-label="面包屑">
          <span>{{ currentGuide.groupLabel }}</span>
          <span class="crumb-sep" aria-hidden="true">/</span>
          <strong>{{ currentGuide.title }}</strong>
        </div>

        <div class="topbar-actions">
          <button
            type="button"
            class="admin-mode-btn"
            :data-mode="props.mode"
            :data-testid="props.active ? 'global-admin-toggle' : 'settings-admin-toggle'"
            :disabled="props.adminPending || (props.mode !== 'admin' && !props.compatibility.writesEnabled)"
            :title="props.mode === 'admin' ? '点击退出管理员模式，恢复标准只读' : '点击进入管理员模式以修改配置'"
            @click="emit('toggle-admin', $event)"
          >
            <AppIcon name="shield" :size="14" />
            {{ props.adminPending ? '校验权限…' : props.mode === 'admin' ? '管理员模式 · 退出' : '标准只读 · 切换管理' }}
          </button>

          <span class="connection-chip" :class="{ 'connection-chip--stale': props.stale }" data-testid="connection-state">
            <span class="dot" :class="{ 'dot--warn': props.stale }" aria-hidden="true" />
            {{ props.stale ? '同步过期' : '已连接' }}
          </span>

          <button
            type="button"
            class="tonal"
            data-testid="header-refresh"
            :disabled="isRefreshing"
            @click="reloadCurrent()"
          >
            <AppIcon name="refresh" :size="15" />
            {{ isRefreshing ? '刷新中…' : '刷新' }}
          </button>

          <details ref="helpDetails" :key="props.section" class="page-help" data-testid="page-guide">
            <summary aria-label="本页说明" title="本页说明"><AppIcon name="help" :size="18" /></summary>
            <div class="page-help-content">
              <strong>{{ currentGuide.title }}</strong>
              <p>{{ currentGuide.summary }}</p>
              <ul>
                <li v-for="tip in currentGuide.tips" :key="tip">{{ tip }}</li>
              </ul>
            </div>
          </details>

          <div class="settings-theme-pair">
            <ThemePresetMenu compact />
            <ThemeToggle :test-id="props.active ? 'theme-toggle' : 'settings-theme-toggle'" />
          </div>

          <button type="button" class="tonal" data-testid="lock" @click="emit('lock', $event)">
            <AppIcon name="lock" :size="15" />
            锁定
          </button>
        </div>
      </header>

      <main class="app-main settings-main">
        <p
          v-if="props.adminError && props.section !== 'overview'"
          class="inline-notice bad top-admin-err"
          role="alert"
          data-testid="global-admin-error"
        >
          {{ props.adminError.message }}
        </p>

        <OverviewPage
          v-if="props.section === 'overview' && props.health && props.meta && props.status"
          :client="props.client"
          :health="props.health"
          :meta="props.meta"
          :status="props.status"
          :compatibility="props.compatibility"
          :stale="props.stale"
          :error="props.error"
          :last-success-at="props.lastSuccessAt"
          :mode="props.mode"
          :admin-error="props.adminError"
          :busy="props.busy"
          @refresh="emit('refresh')"
          @enable-admin="emit('enable-admin')"
          @disable-admin="emit('disable-admin')"
          @navigate="handleOverviewNavigate"
          @auth-expired="(err) => emit('auth-expired', err)"
        />

        <PlatformsPage
          v-if="mounted.platforms"
          v-show="props.section === 'platforms'"
          ref="platformsPage"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          :features="props.meta?.features ?? []"
          :active="props.active && props.section === 'platforms'"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
          @busy="(value) => { if (props.section === 'platforms') subviewBusy = value }"
        />

        <ProvidersPage
          v-if="mounted.providers"
          v-show="props.section === 'providers'"
          ref="providersPage"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          :features="props.meta?.features ?? []"
          :active="props.active && props.section === 'providers'"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
          @busy="(value) => { if (props.section === 'providers') subviewBusy = value }"
        />

        <ExecutionNodesPage
          v-if="mounted['execution-nodes']"
          v-show="props.section === 'execution-nodes'"
          ref="executionNodesPage"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          :active="props.active && props.section === 'execution-nodes'"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
          @busy="(value) => { if (props.section === 'execution-nodes') subviewBusy = value }"
        />

        <PluginsPage
          v-if="mounted.plugins"
          v-show="props.section === 'plugins'"
          ref="pluginsPage"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          :features="props.meta?.features ?? []"
          :active="props.active && props.section === 'plugins'"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
          @busy="(value) => { if (props.section === 'plugins') subviewBusy = value }"
        />

        <SystemConfigurationPage
          v-if="mounted.configuration"
          v-show="props.section === 'configuration'"
          ref="configurationPage"
          :active="props.active && props.section === 'configuration'"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          @open-domain="handleConfigurationDomain"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
        />

        <AutomationAndPersonalPage
          v-if="mounted.personal"
          v-show="props.section === 'personal'"
          ref="personalPage"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          :active="props.active && props.section === 'personal'"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
          @busy="(value) => { if (props.section === 'personal') subviewBusy = value }"
        />

        <TasksPage
          v-if="mounted.tasks"
          v-show="props.section === 'tasks'"
          ref="tasksPage"
          :client="props.client"
          :mode="props.mode"
          :writes-enabled="props.compatibility.writesEnabled"
          :active="props.active && props.section === 'tasks'"
          @enable-admin="emit('enable-admin')"
          @auth-expired="(err) => emit('auth-expired', err)"
        />

        <TracesPage
          v-if="mounted.traces"
          v-show="props.section === 'traces'"
          ref="tracesPage"
          :client="props.client"
          :active="props.active && props.section === 'traces'"
          @auth-expired="(err) => emit('auth-expired', err)"
        />

        <RuntimeLogsPage
          v-if="mounted.logs"
          v-show="props.section === 'logs'"
          ref="logsPage"
          :client="props.client"
          :active="props.active && props.section === 'logs'"
          @auth-expired="(err) => emit('auth-expired', err)"
        />
      </main>
    </div>
  </div>
</template>

<style scoped>
.top-admin-err {
  margin-bottom: 16px;
}

.settings-hub {
  display: flex;
  min-height: 100dvh;
  width: 100%;
  background: var(--bg);
}

.settings-sidebar {
  position: fixed;
  top: 0;
  left: 0;
  bottom: 0;
  z-index: 24;
  width: var(--settings-sidebar-w, var(--sidebar-w));
  display: flex;
  flex-direction: column;
  gap: 0;
  padding: 0;
  border-right: 1px solid var(--border);
  background: var(--rail-bg);
  color: var(--rail-text);
  overflow-y: auto;
  overscroll-behavior: contain;
}

.settings-sidebar-brand {
  height: 40px;
  flex: 0 0 40px;
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 0 12px;
  border-bottom: 1px solid var(--border);
}

.settings-brand-copy strong {
  display: inline;
  font: 700 13px/1.25 var(--font-sans);
  letter-spacing: 0.03em;
  color: var(--rail-text);
}

.settings-brand-copy span {
  display: inline;
  margin-left: 6px;
  font-size: var(--text-xs);
  color: var(--rail-muted);
}

.settings-back-btn {
  width: 100%;
  justify-content: flex-start;
  min-height: 36px;
  padding: 6px 12px;
  border: 0;
  border-bottom: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  color: var(--rail-text);
  font-size: var(--text-sm);
  font-weight: 500;
}

.settings-nav {
  display: flex;
  flex-direction: column;
  gap: 0;
  flex: 1;
}

.settings-nav-group {
  display: flex;
  flex-direction: column;
  gap: 0;
  border-bottom: 1px solid var(--border);
}

.settings-nav-group-label {
  margin: 0;
  padding: 6px 12px;
  background: var(--surface);
  border-bottom: 1px solid var(--border-subtle);
  font-size: 11px;
  letter-spacing: 0.05em;
  color: var(--rail-muted);
  font-weight: 700;
}

.settings-nav-item {
  position: relative;
  display: flex;
  align-items: center;
  gap: 9px;
  min-height: 36px;
  padding: 7px 12px;
  border: 0;
  border-left: 3px solid transparent;
  border-bottom: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--rail-muted);
  font-size: var(--text-sm);
  font-weight: 500;
  text-align: left;
  width: 100%;
}

.settings-nav-item:last-child {
  border-bottom: 0;
}

.settings-nav-item.active {
  background: var(--accent-wash);
  border-left-color: var(--primary);
  color: var(--rail-text);
  font-weight: 600;
}

.settings-nav-item.active .app-icon {
  color: var(--rail-active-bar);
}

.settings-nav-label {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.settings-sidebar-footer {
  display: flex;
  justify-content: space-between;
  padding: 8px 12px;
  border-top: 1px solid var(--border);
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
  font-size: var(--text-xs);
  color: var(--rail-muted);
}

.settings-theme-pair {
  display: inline-flex;
  align-items: stretch;
  border: 1px solid var(--border);
  background: var(--surface);
  min-height: 32px;
}

.settings-theme-pair > * + * {
  border-left: 1px solid var(--border);
}

.settings-frame {
  flex: 1;
  min-width: 0;
  margin-left: var(--settings-sidebar-w, var(--sidebar-w));
  display: flex;
  flex-direction: column;
  background: var(--bg);
}

.settings-mobile-bar {
  display: none;
  align-items: center;
  gap: 8px;
  padding: 10px 14px;
  border-bottom: 1px solid var(--rail-border);
  background: var(--rail-bg);
  color: var(--rail-text);
  min-width: 0;
}

.settings-mobile-back {
  flex: none;
  min-height: 36px;
  padding-inline: 10px;
  border: 1px solid var(--rail-border);
  border-radius: var(--radius-sm);
  background: var(--rail-surface);
  color: var(--rail-text);
  white-space: nowrap;
}

.settings-mobile-select {
  flex: 1;
  width: 100%;
  max-width: 100%;
  min-width: 0;
  min-height: 36px;
  border-color: var(--rail-muted);
  background: var(--rail-surface);
  color: var(--rail-text);
}

.settings-mobile-select option,
.settings-mobile-select optgroup {
  background: var(--surface);
  color: var(--text);
}

@media (hover: hover) and (pointer: fine) {
  .settings-back-btn:hover:not(:disabled),
  .settings-mobile-back:hover:not(:disabled) {
    background: var(--rail-hover);
    border-color: var(--rail-border);
    color: var(--rail-text);
  }
  .settings-nav-item:hover:not(:disabled):not(.active) {
    background: var(--rail-hover);
    border-color: transparent;
    color: var(--rail-text);
  }
}

@media (max-width: 1200px) {
  .settings-hub {
    --settings-sidebar-w: 216px;
  }
}

@media (max-width: 900px) {
  .settings-hub {
    flex-direction: column;
  }
  .settings-sidebar {
    display: none;
  }
  .settings-frame {
    margin-left: 0;
  }
  .settings-mobile-bar {
    display: flex;
  }
}

@media (max-width: 640px) {
  .settings-mobile-back,
  .settings-mobile-select {
    min-height: 44px;
    font-size: var(--text-sm);
  }
}
</style>
