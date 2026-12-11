<script setup lang="ts">
import { computed, ref } from 'vue'
import type { ZbaAgentSessionSummary, ZbaApprovalSummary } from '../../api/zba'
import { sessionStateName } from '../../shared/friendly'
import AppIcon from '../../shared/ui/AppIcon.vue'
import BrandMark from '../../shared/ui/BrandMark.vue'
import ThemeToggle from '../../shared/ui/ThemeToggle.vue'
import type { ExecutionTargetOption } from './use-agent-session-store'

const props = withDefaults(defineProps<{
  sessions: readonly ZbaAgentSessionSummary[]
  selectedSessionId: string | null
  isDraftMode: boolean
  includeArchived: boolean
  canWrite: boolean
  mode: 'read' | 'admin'
  rail: boolean
  mobileOpen: boolean
  busy: boolean
  pendingApprovals: readonly ZbaApprovalSummary[]
  settingsDraftCount: number
  alertCount: number
  alertLabel: string | null
  active?: boolean
  subagentParentMap?: Readonly<Record<string, string>>
  executionTargets?: readonly ExecutionTargetOption[]
  activeTargetId?: string
  activeCwd?: string
  widthPx?: number
  hasAdjacentResizer?: boolean
  isRunning?: boolean
  fullAccess?: boolean
}>(), {
  active: true,
  subagentParentMap: undefined,
  executionTargets: () => [],
  activeTargetId: 'local.container',
  activeCwd: '',
  widthPx: undefined,
  hasAdjacentResizer: false,
  isRunning: false,
  fullAccess: false,
})

const emit = defineEmits<{
  'new-draft': []
  'select-session': [sessionId: string]
  'select-target': [targetId: string]
  'focus-cwd': []
  'open-quick-status': []
  'open-search': [trigger: HTMLElement | null]
  'toggle-archived': [value: boolean]
  'fork-session': [sessionId: string]
  'archive-session': [sessionId: string]
  'restore-session': [sessionId: string]
  'open-settings': []
  'toggle-admin': []
  'toggle-rail': []
  lock: []
  'close-mobile': []
}>()

const targetsOpen = ref(true)
const cwdOpen = ref(true)
const sessionsOpen = ref(true)

const activeSessions = computed(() =>
  props.sessions.filter((item) => item.status !== 'archived')
)

const archivedSessions = computed(() =>
  props.sessions.filter((item) => item.status === 'archived')
)

const approvalSessionIds = computed(() => {
  const ids = new Set<string>()
  const parentMap = props.subagentParentMap ?? {}
  for (const apr of props.pendingApprovals) {
    if (apr.parentSessionId) ids.add(apr.parentSessionId)
    if (apr.sessionId) {
      ids.add(apr.sessionId)
      const mapped = parentMap[apr.sessionId]
      if (mapped) ids.add(mapped)
    }
    if (apr.session) {
      ids.add(apr.session)
      if (apr.session.startsWith('session:')) {
        const stripped = apr.session.slice('session:'.length)
        ids.add(stripped)
        const mapped = parentMap[stripped]
        if (mapped) ids.add(mapped)
      } else {
        const mapped = parentMap[apr.session]
        if (mapped) ids.add(mapped)
      }
    }
  }
  return ids
})

const settingsSubline = computed(() => {
  const parts: string[] = []
  if (props.settingsDraftCount > 0) parts.push(`${props.settingsDraftCount} 项未保存`)
  if (props.alertLabel) parts.push(props.alertLabel)
  else if (props.alertCount > 0) parts.push(`${props.alertCount} 项告警`)
  return parts.join(' · ')
})

const sidebarStyle = computed(() => {
  if (props.rail || !props.widthPx) return undefined
  return {
    width: `${props.widthPx}px`,
    flexBasis: `${props.widthPx}px`,
  }
})

const hasBoltAlert = computed(() => props.fullAccess || props.pendingApprovals.length > 0)

function isActiveThread(sessionId: string): boolean {
  return !props.isDraftMode && props.selectedSessionId === sessionId
}

function handleOpenSearch(event: MouseEvent): void {
  const target = event.currentTarget instanceof HTMLElement ? event.currentTarget : null
  emit('open-search', target)
}
</script>

<template>
  <div
    v-if="props.mobileOpen"
    class="agw-sidebar-backdrop"
    aria-hidden="true"
    @click="emit('close-mobile')"
  />

  <aside
    class="agw-sidebar"
    :class="{ 'is-rail': props.rail, 'is-mobile-open': props.mobileOpen, 'has-adjacent-resizer': props.hasAdjacentResizer }"
    :style="sidebarStyle"
    aria-label="会话线程与导航"
    data-testid="agent-thread-sidebar"
  >
    <div class="agw-sidebar-head">
      <button
        type="button"
        class="agw-cell-btn agw-rail-toggle"
        data-testid="sidebar-rail-toggle"
        :aria-expanded="!props.rail"
        :aria-label="props.rail ? '展开侧栏' : '收起侧栏'"
        :title="props.rail ? '展开侧栏' : '收起侧栏'"
        @click="emit('toggle-rail')"
      >
        <AppIcon :name="props.rail ? 'chevron-right' : 'chevron-left'" :size="15" />
      </button>

      <div class="agw-brand">
        <BrandMark :size="18" class="agw-hide-on-rail" />
        <strong class="agw-brand-name">BotAgent</strong>
      </div>

      <button
        type="button"
        class="agw-cell-btn agw-quick-bolt agw-hide-on-rail"
        :class="{ 'is-bypass': props.fullAccess, 'is-warn': !props.fullAccess && props.pendingApprovals.length > 0 }"
        :disabled="!props.canWrite"
        aria-label="权限与中枢状态"
        :title="hasBoltAlert ? `检视中枢状态 · 待审批 ${props.pendingApprovals.length}` : '检视权限与中枢状态'"
        data-testid="agent-sidebar-status-shortcut"
        @click="emit('open-quick-status')"
      >
        <AppIcon name="bolt" :size="15" />
      </button>

      <button
        type="button"
        class="agw-cell-btn agw-mobile-close"
        data-testid="agent-mobile-drawer-close"
        aria-label="关闭线程栏"
        title="关闭线程栏"
        @click="emit('close-mobile')"
      >
        <AppIcon name="close" :size="15" />
      </button>
    </div>

    <div class="agw-sidebar-scroll">
      <!-- Desktop Rail quick stack (hidden when expanded or on mobile drawer) -->
      <div class="agw-rail-only-stack">
        <button
          type="button"
          class="agw-cell-btn"
          :disabled="props.busy || !props.canWrite"
          aria-label="新建会话（图标栏）"
          title="新建会话"
          @click="emit('new-draft')"
        >
          <AppIcon name="plus" :size="15" />
        </button>
        <button
          type="button"
          class="agw-cell-btn"
          :disabled="!props.canWrite"
          aria-label="检索历史（图标栏）"
          title="检索历史 (Ctrl+K)"
          @click="handleOpenSearch"
        >
          <AppIcon name="search" :size="15" />
        </button>
      </div>

      <template v-if="props.canWrite">
        <!-- 1. Execution Targets Accordion -->
        <section class="agw-acc-section agw-hide-on-rail" data-testid="agent-sidebar-targets">
          <div class="agw-acc-head">
            <button
              type="button"
              class="agw-acc-toggle"
              :aria-expanded="targetsOpen"
              @click="targetsOpen = !targetsOpen"
            >
              <AppIcon :name="targetsOpen ? 'chevron-down' : 'chevron-right'" :size="12" />
              <span>执行节点</span>
            </button>
            <span class="agw-acc-count agw-mono">{{ props.executionTargets.length }}</span>
          </div>

          <div v-if="targetsOpen && props.executionTargets.length > 0" class="agw-acc-body">
            <button
              v-for="target in props.executionTargets"
              :key="target.targetId"
              type="button"
              class="agw-nav-item"
              :class="{ 'is-selected': props.activeTargetId === target.targetId }"
              :disabled="props.busy || props.isRunning"
              :title="props.isRunning ? '会话运行中禁止切换节点/目录以防执行漂移' : target.label"
              :data-testid="`agent-sidebar-target-${target.targetId}`"
              @click="emit('select-target', target.targetId)"
            >
              <span class="agw-nav-item-main">
                <span class="agw-nav-item-title">{{ target.label }}</span>
                <span class="agw-nav-item-sub agw-mono">
                  <span class="agw-status-dot" :class="{ 'is-idle': !target.connected }" />
                  <span>{{ target.kind === 'local' ? '本地容器' : target.connected ? '在线' : '离线' }}</span>
                </span>
              </span>
            </button>
          </div>
        </section>

        <!-- 2. Working Directory Accordion -->
        <section class="agw-acc-section agw-hide-on-rail" data-testid="agent-sidebar-cwd">
          <div class="agw-acc-head">
            <button
              type="button"
              class="agw-acc-toggle"
              :aria-expanded="cwdOpen"
              @click="cwdOpen = !cwdOpen"
            >
              <AppIcon :name="cwdOpen ? 'chevron-down' : 'chevron-right'" :size="12" />
              <span>工作目录</span>
            </button>
            <button
              type="button"
              class="agw-acc-mini-btn"
              :disabled="props.busy || props.isRunning"
              aria-label="切换工作目录"
              :title="props.isRunning ? '会话运行中禁止切换节点/目录以防执行漂移' : '设置或浏览工作目录'"
              @click="emit('focus-cwd')"
            >
              <AppIcon name="folder-open" :size="13" />
            </button>
          </div>

          <div v-if="cwdOpen" class="agw-acc-body">
            <button
              type="button"
              class="agw-cwd-row"
              :disabled="props.busy || props.isRunning"
              :title="props.isRunning ? '会话运行中禁止切换节点/目录以防执行漂移' : (props.activeCwd || '默认受控工作区')"
              data-testid="agent-sidebar-cwd-trigger"
              @click="emit('focus-cwd')"
            >
              <AppIcon name="folder" :size="14" />
              <span class="agw-cwd-path agw-mono">{{ props.activeCwd || '默认受控工作区' }}</span>
            </button>
          </div>
        </section>

        <!-- 3. Sessions Accordion -->
        <section class="agw-acc-section agw-acc-section--grow agw-hide-on-rail" data-testid="agent-sidebar-sessions">
          <div class="agw-acc-head">
            <button
              type="button"
              class="agw-acc-toggle"
              :aria-expanded="sessionsOpen"
              @click="sessionsOpen = !sessionsOpen"
            >
              <AppIcon :name="sessionsOpen ? 'chevron-down' : 'chevron-right'" :size="12" />
              <span>会话列表</span>
            </button>

            <div class="agw-acc-head-tools">
              <label class="agw-acc-check" title="显示已归档会话">
                <input
                  type="checkbox"
                  :checked="props.includeArchived"
                  :disabled="props.busy"
                  aria-label="显示已归档会话"
                  data-testid="wc-include-archived"
                  @change="emit('toggle-archived', ($event.target as HTMLInputElement).checked)"
                />
                <span class="agw-mono">{{ activeSessions.length }}</span>
              </label>

              <button
                type="button"
                class="agw-acc-mini-btn"
                :disabled="!props.canWrite"
                aria-label="检索历史"
                data-testid="agent-search-trigger"
                title="检索历史 (Ctrl+K)"
                @click="handleOpenSearch"
              >
                <AppIcon name="search" :size="13" />
              </button>

              <button
                type="button"
                class="agw-acc-mini-btn agw-acc-new-btn"
                :disabled="props.busy || !props.canWrite"
                aria-label="新建会话"
                title="新建会话"
                data-testid="agent-new-session"
                @click="emit('new-draft')"
              >
                <AppIcon name="plus" :size="14" />
              </button>
            </div>
          </div>

          <div v-if="sessionsOpen" class="agw-acc-body">
            <ul v-if="activeSessions.length > 0" class="agw-thread-list" data-testid="agent-active-threads">
              <li
                v-for="session in activeSessions"
                :key="session.sessionId"
                class="agw-thread-row"
                :class="{ 'is-active': isActiveThread(session.sessionId) }"
                :data-testid="`agent-thread-item-${session.sessionId}`"
              >
                <button
                  type="button"
                  class="agw-thread-main"
                  :aria-current="isActiveThread(session.sessionId) ? 'true' : undefined"
                  @click="emit('select-session', session.sessionId)"
                >
                  <span class="agw-thread-title">{{ session.title }}</span>
                  <span class="agw-thread-meta">
                    <span>{{ sessionStateName(session.status, session.activeRunId) }}</span>
                    <span class="agw-mono">第 {{ session.headSeq }} 步</span>
                    <span
                      v-if="approvalSessionIds.has(session.sessionId) && session.approvalMode === 'full_access'"
                      class="agw-thread-warn"
                      data-testid="agent-thread-perm-badge"
                    >
                      待确认 · 免审批
                    </span>
                    <span v-else-if="approvalSessionIds.has(session.sessionId)" class="agw-thread-warn">待审批</span>
                    <span
                      v-else-if="session.approvalMode === 'full_access'"
                      class="agw-thread-bypass"
                      data-testid="agent-thread-bypass-badge"
                    >
                      <AppIcon name="bolt" :size="11" />免审批
                    </span>
                    <span v-else-if="session.softLimitWarning" class="agw-thread-warn">容量预警</span>
                  </span>
                </button>

                <div class="agw-thread-actions">
                  <button
                    type="button"
                    class="agw-thread-act"
                    :disabled="props.busy"
                    aria-label="独立分叉会话"
                    title="独立分叉"
                    :data-testid="`agent-thread-fork-${session.sessionId}`"
                    @click.stop="emit('fork-session', session.sessionId)"
                  >
                    <AppIcon name="fork" :size="14" />
                  </button>
                  <button
                    type="button"
                    class="agw-thread-act"
                    :disabled="props.busy"
                    aria-label="归档会话"
                    title="归档会话"
                    :data-testid="`agent-thread-archive-${session.sessionId}`"
                    @click.stop="emit('archive-session', session.sessionId)"
                  >
                    <AppIcon name="archive" :size="14" />
                  </button>
                </div>
              </li>
            </ul>

            <p v-else class="agw-thread-empty">暂无活跃会话，点击上方 + 新建。</p>

            <ul
              v-if="props.includeArchived && archivedSessions.length > 0"
              class="agw-thread-list agw-thread-list--archived"
              data-testid="agent-archived-threads"
            >
              <li
                v-for="session in archivedSessions"
                :key="session.sessionId"
                class="agw-thread-row is-archived"
                :class="{ 'is-active': isActiveThread(session.sessionId) }"
                :data-testid="`agent-thread-item-${session.sessionId}`"
              >
                <button
                  type="button"
                  class="agw-thread-main"
                  :aria-current="isActiveThread(session.sessionId) ? 'true' : undefined"
                  @click="emit('select-session', session.sessionId)"
                >
                  <span class="agw-thread-title">{{ session.title }}</span>
                  <span class="agw-thread-meta">
                    <span>已归档</span>
                    <span class="agw-mono">第 {{ session.headSeq }} 步</span>
                    <span v-if="session.approvalMode === 'full_access'" class="agw-thread-bypass">免审批</span>
                  </span>
                </button>

                <div class="agw-thread-actions">
                  <button
                    type="button"
                    class="agw-thread-act"
                    :disabled="props.busy"
                    aria-label="恢复会话"
                    title="恢复会话"
                    :data-testid="`agent-thread-restore-${session.sessionId}`"
                    @click.stop="emit('restore-session', session.sessionId)"
                  >
                    <AppIcon name="restore" :size="14" />
                  </button>
                </div>
              </li>
            </ul>
          </div>
        </section>
      </template>

      <div v-else class="agw-hide-on-rail agw-readonly-wrap">
        <p class="agw-thread-empty" data-testid="agent-sidebar-readonly-note">
          只读模式下已隐藏私有会话列表。
        </p>
      </div>
    </div>

    <!-- Bottom 36px Flush 4-Cell Icon Footer -->
    <div class="agw-sidebar-foot">
      <button
        type="button"
        class="agw-cell-btn agw-foot-btn"
        aria-label="设置中心"
        data-testid="open-settings-hub"
        :title="settingsSubline ? `设置中心 · ${settingsSubline}` : '设置中心'"
        @click="emit('open-settings')"
      >
        <AppIcon name="settings" :size="16" />
        <span v-if="settingsSubline" class="agw-dot-alert" aria-hidden="true" />
        <span v-if="settingsSubline" class="sr-only">{{ settingsSubline }}</span>
      </button>

      <button
        type="button"
        class="agw-cell-btn agw-foot-btn"
        :class="{ 'is-active': props.mode === 'admin' }"
        :data-mode="props.mode"
        :aria-label="props.mode === 'admin' ? '管理员模式（点击退回只读）' : '只读模式（点击切换管理员）'"
        :title="props.mode === 'admin' ? '管理员模式 · 点击退回只读' : '只读模式 · 点击切换管理员'"
        :data-testid="props.active ? 'global-admin-toggle' : 'agent-admin-toggle'"
        @click="emit('toggle-admin')"
      >
        <AppIcon :name="props.mode === 'admin' ? 'shield' : 'profile'" :size="16" />
      </button>

      <div class="agw-foot-theme-cell">
        <ThemeToggle :test-id="props.active ? 'theme-toggle' : 'agent-theme-toggle'" />
      </div>

      <button
        type="button"
        class="agw-cell-btn agw-foot-btn"
        data-testid="lock-session"
        aria-label="锁定会话"
        title="锁定并清除内存令牌"
        @click="emit('lock')"
      >
        <AppIcon name="lock" :size="16" />
      </button>
    </div>
  </aside>
</template>

<style scoped>
.agw-sidebar-backdrop {
  display: none;
}

.agw-sidebar {
  width: var(--sidebar-w);
  flex: 0 0 var(--sidebar-w);
  height: 100dvh;
  display: flex;
  flex-direction: column;
  background: var(--rail-bg);
  color: var(--rail-text);
  border-right: 1px solid var(--border);
  box-sizing: border-box;
  min-width: 0;
  transition: width var(--duration) var(--ease-out), flex-basis var(--duration) var(--ease-out);
}

.agw-sidebar.has-adjacent-resizer {
  border-right: 0;
}

.agw-cell-btn {
  position: relative;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 36px;
  min-height: 36px;
  height: 100%;
  padding: 0;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--rail-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-cell-btn.is-active {
  background: var(--accent-wash);
  color: var(--primary);
}

.agw-quick-bolt.is-bypass {
  background: var(--signal-red-bg);
  color: var(--signal-red-text);
}

.agw-quick-bolt.is-warn {
  background: var(--warn-bg);
  color: var(--warn-text);
}

.agw-sidebar-head {
  height: 40px;
  flex: 0 0 40px;
  display: flex;
  align-items: stretch;
  border-bottom: 1px solid var(--border);
  background: var(--rail-bg);
}

.agw-rail-toggle {
  width: 40px;
  flex: 0 0 40px;
  border-right: 1px solid var(--border);
}

.agw-brand {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 0 12px;
  overflow: hidden;
  white-space: nowrap;
}

.agw-brand-name {
  font-size: 13px;
  font-weight: 700;
  letter-spacing: 0.04em;
  color: var(--rail-text);
}

.agw-quick-bolt {
  width: 40px;
  flex: 0 0 40px;
  border-left: 1px solid var(--border);
}

.agw-mobile-close {
  display: none;
  width: 40px;
  flex: 0 0 40px;
  border-left: 1px solid var(--border);
}

.agw-sidebar-scroll {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  overscroll-behavior: contain;
  display: flex;
  flex-direction: column;
}

.agw-rail-only-stack {
  display: none;
  flex-direction: column;
  align-items: stretch;
}

.agw-rail-only-stack .agw-cell-btn {
  width: 100%;
  height: 40px;
  border-bottom: 1px solid var(--border);
}

/* Accordion Sections */
.agw-acc-section {
  border-bottom: 1px solid var(--border);
}

.agw-acc-section--grow {
  flex: 1 1 auto;
  border-bottom: 0;
}

.agw-acc-head {
  height: 32px;
  display: flex;
  align-items: stretch;
  justify-content: space-between;
  background: var(--surface);
  border-bottom: 1px solid var(--border-subtle);
  color: var(--rail-muted);
  font-size: 11px;
  font-weight: 700;
  letter-spacing: 0.04em;
}

.agw-acc-toggle {
  flex: 1 1 auto;
  min-width: 0;
  min-height: 31px;
  padding: 0 8px 0 10px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: inherit;
  font-size: inherit;
  font-weight: inherit;
  letter-spacing: inherit;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  text-align: left;
}

.agw-acc-count {
  display: inline-flex;
  align-items: center;
  padding: 0 10px;
  font-size: 11px;
  color: var(--rail-muted);
}

.agw-acc-head-tools {
  display: inline-flex;
  align-items: stretch;
  flex: none;
}

.agw-acc-check {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 0 8px;
  border-left: 1px solid var(--border-subtle);
  color: var(--rail-muted);
  font-size: 11px;
  cursor: pointer;
}

.agw-acc-check input[type="checkbox"] {
  width: 13px;
  height: 13px;
  min-width: 13px;
  min-height: 13px;
  margin: 0;
  accent-color: var(--primary);
}

.agw-acc-mini-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 32px;
  min-height: 31px;
  padding: 0;
  border: 0;
  border-left: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--rail-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-acc-new-btn {
  color: var(--primary);
}

.agw-acc-body {
  display: flex;
  flex-direction: column;
}

/* Execution Targets & CWD rows */
.agw-nav-item,
.agw-cwd-row {
  width: 100%;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 10px 8px 11px;
  border: 0;
  border-left: 3px solid transparent;
  border-bottom: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--rail-text);
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), border-color var(--duration-fast) var(--ease-out);
}

.agw-nav-item:last-child,
.agw-cwd-row:last-child {
  border-bottom: 0;
}

.agw-nav-item.is-selected {
  background: var(--accent-wash);
  border-left-color: var(--primary);
}

.agw-nav-item-main {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.agw-nav-item-title {
  font-size: var(--text-sm);
  font-weight: 600;
  color: var(--rail-text);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.agw-nav-item-sub {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 11px;
  color: var(--rail-muted);
}

.agw-status-dot {
  width: 7px;
  height: 7px;
  flex: none;
  background: var(--signal-teal);
}

.agw-status-dot.is-idle {
  background: var(--text-soft);
}

.agw-cwd-row {
  min-height: 36px;
  border-left-color: var(--signal-teal);
  color: var(--rail-muted);
}

.agw-cwd-path {
  flex: 1 1 auto;
  min-width: 0;
  font-size: 12px;
  color: var(--rail-text);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

/* Threads */
.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

.agw-thread-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.agw-thread-list--archived {
  border-top: 1px solid var(--border);
}

.agw-thread-row {
  position: relative;
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 8px 8px 8px 11px;
  border-left: 3px solid transparent;
  border-bottom: 1px solid var(--border-subtle);
  min-width: 0;
  transition: background-color var(--duration-fast) var(--ease-out), border-color var(--duration-fast) var(--ease-out);
}

.agw-thread-row:last-child {
  border-bottom: 0;
}

.agw-thread-row.is-active {
  background: var(--accent-wash);
  border-left-color: var(--primary);
}

.agw-thread-main {
  flex: 1 1 auto;
  min-width: 0;
  min-height: 0;
  padding: 0;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--rail-text);
  text-align: left;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.agw-thread-main:active:not(:disabled) {
  background: transparent;
  transform: none;
}

.agw-thread-title {
  display: block;
  width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: var(--text-sm);
  font-weight: 500;
  color: var(--rail-text);
}

.agw-thread-row.is-active .agw-thread-title {
  font-weight: 600;
}

.agw-thread-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  font-size: 11.5px;
  color: var(--rail-muted);
}

.agw-thread-warn {
  color: var(--warn-text);
  font-weight: 600;
}

.agw-thread-bypass {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  color: var(--signal-red-text);
  font-weight: 600;
}

.agw-thread-actions {
  flex: none;
  display: flex;
  align-items: center;
  gap: 2px;
  opacity: 0;
  transition: opacity var(--duration-fast) var(--ease-out);
}

.agw-thread-row:focus-within .agw-thread-actions {
  opacity: 1;
}

@media (hover: none), (pointer: coarse) {
  .agw-thread-actions {
    opacity: 1;
  }
}

.agw-thread-act {
  width: 30px;
  min-width: 30px;
  height: 30px;
  min-height: 30px;
  padding: 0;
  border: 0;
  border-radius: 0;
  display: inline-grid;
  place-items: center;
  background: transparent;
  color: var(--rail-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-thread-empty {
  margin: 10px 12px;
  font-size: var(--text-sm);
  line-height: 1.55;
  color: var(--rail-muted);
}

.agw-readonly-wrap {
  padding: 4px 0;
}

/* Bottom 36px 4-Cell Icon Footer */
.agw-sidebar-foot {
  margin-top: auto;
  height: 36px;
  flex: 0 0 36px;
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  border-top: 1px solid var(--border);
  background: var(--surface);
}

.agw-foot-btn,
.agw-foot-theme-cell {
  min-width: 0;
  height: 100%;
  border-right: 1px solid var(--border);
}

.agw-foot-btn:last-child {
  border-right: 0;
}

.agw-foot-theme-cell {
  display: flex;
  align-items: stretch;
  justify-content: stretch;
}

.agw-foot-theme-cell :deep(.theme-toggle) {
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 35px;
  border: 0;
  border-radius: 0;
  color: var(--rail-muted);
}

.agw-dot-alert {
  position: absolute;
  top: 7px;
  right: 7px;
  width: 6px;
  height: 6px;
  background: var(--signal-red);
}

@media (hover: hover) and (pointer: fine) {
  .agw-cell-btn:hover:not(:disabled),
  .agw-acc-mini-btn:hover:not(:disabled),
  .agw-nav-item:hover:not(:disabled),
  .agw-cwd-row:hover:not(:disabled),
  .agw-foot-theme-cell :deep(.theme-toggle:hover:not(:disabled)) {
    background: var(--surface-hover);
    color: var(--rail-text);
  }

  .agw-quick-bolt.is-bypass:hover:not(:disabled) {
    background: var(--signal-red);
    color: var(--on-signal-red);
  }

  .agw-thread-row:hover {
    background: var(--surface-hover);
  }

  .agw-thread-row:hover .agw-thread-actions {
    opacity: 1;
  }

  .agw-thread-act:hover:not(:disabled) {
    background: var(--bg);
    color: var(--rail-text);
  }

  .agw-thread-main:hover:not(:disabled) {
    background: transparent;
  }
}

/* Desktop Rail Mode (44px compact icon rail) */
@media (min-width: 901px) {
  .agw-sidebar.is-rail {
    width: var(--sidebar-rail);
    flex-basis: var(--sidebar-rail);
  }

  .agw-sidebar.is-rail .agw-hide-on-rail,
  .agw-sidebar.is-rail .agw-brand,
  .agw-sidebar.is-rail .agw-brand-name {
    display: none;
  }

  .agw-sidebar.is-rail .agw-rail-toggle {
    width: 100%;
    flex: 1 1 auto;
    border-right: 0;
  }

  .agw-sidebar.is-rail .agw-rail-only-stack {
    display: flex;
  }

  .agw-sidebar.is-rail .agw-sidebar-foot {
    height: auto;
    flex-basis: auto;
    grid-template-columns: minmax(0, 1fr);
    grid-auto-rows: 36px;
  }

  .agw-sidebar.is-rail .agw-foot-btn,
  .agw-sidebar.is-rail .agw-foot-theme-cell {
    border-right: 0;
    border-bottom: 1px solid var(--border);
  }

  .agw-sidebar.is-rail .agw-foot-btn:last-child {
    border-bottom: 0;
  }
}

@media (max-width: 900px) {
  .agw-sidebar-backdrop {
    display: block;
    position: fixed;
    inset: 0;
    z-index: 44;
    background: var(--bg);
    opacity: 0.4;
  }

  .agw-sidebar {
    position: fixed;
    top: 0;
    left: 0;
    bottom: 0;
    z-index: 45;
    width: min(296px, 88vw) !important;
    flex-basis: auto !important;
    transform: translateX(-100%);
    transition: transform var(--duration) var(--ease-drawer);
  }

  .agw-sidebar.is-mobile-open {
    transform: translateX(0);
  }

  .agw-rail-toggle {
    display: none;
  }

  .agw-mobile-close {
    display: inline-flex;
  }

  .agw-thread-act {
    width: 36px;
    min-width: 36px;
    height: 36px;
    min-height: 36px;
  }
}
</style>
