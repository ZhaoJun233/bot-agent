<script setup lang="ts">
import { computed } from 'vue'
import type { ZbaAgentSessionSummary, ZbaApprovalSummary } from '../../api/zba'
import { sessionStateName } from '../../shared/friendly'
import AppIcon from '../../shared/ui/AppIcon.vue'
import BrandMark from '../../shared/ui/BrandMark.vue'
import ThemeToggle from '../../shared/ui/ThemeToggle.vue'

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
}>(), {
  active: true,
  subagentParentMap: undefined,
})

const emit = defineEmits<{
  'new-draft': []
  'select-session': [sessionId: string]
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
    :class="{ 'is-rail': props.rail, 'is-mobile-open': props.mobileOpen }"
    aria-label="会话线程与导航"
    data-testid="agent-thread-sidebar"
  >
    <div class="agw-sidebar-head">
      <div class="agw-brand">
        <span class="agw-brand-badge" aria-hidden="true">
          <BrandMark :size="20" />
        </span>
        <strong class="agw-brand-name">BotAgent</strong>
      </div>

      <div class="agw-head-btns">
        <button
          type="button"
          class="agw-icon-btn agw-rail-toggle"
          data-testid="sidebar-rail-toggle"
          :aria-expanded="!props.rail"
          :aria-label="props.rail ? '展开侧栏' : '收起侧栏'"
          :title="props.rail ? '展开侧栏' : '收起侧栏'"
          @click="emit('toggle-rail')"
        >
          <AppIcon name="sidebar" :size="16" />
        </button>

        <button
          type="button"
          class="agw-icon-btn agw-mobile-close"
          data-testid="agent-mobile-drawer-close"
          aria-label="关闭线程栏"
          @click="emit('close-mobile')"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
    </div>

    <div class="agw-sidebar-actions">
      <button
        type="button"
        class="btn primary agw-action-primary"
        :disabled="props.busy || !props.canWrite"
        aria-label="新建会话"
        title="新建会话"
        data-testid="agent-new-session"
        @click="emit('new-draft')"
      >
        <AppIcon name="plus" :size="16" />
        <span class="agw-hide-on-rail">新建会话</span>
      </button>

      <button
        type="button"
        class="agw-action-search"
        :disabled="!props.canWrite"
        aria-label="检索历史"
        data-testid="agent-search-trigger"
        title="检索历史 (Ctrl+K)"
        @click="handleOpenSearch"
      >
        <AppIcon name="search" :size="15" />
        <span class="agw-hide-on-rail">检索</span>
        <kbd v-if="!props.rail" class="agw-kbd">Ctrl+K</kbd>
      </button>
    </div>

    <div v-if="props.canWrite" class="agw-thread-scroll agw-hide-on-rail">
      <div class="agw-thread-group-head">
        <span>活跃会话</span>
        <span class="agw-mono">{{ activeSessions.length }}</span>
      </div>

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
                免审批
              </span>
              <span v-else-if="session.softLimitWarning" class="agw-thread-warn">容量预警</span>
            </span>
          </button>

          <div class="agw-thread-actions">
            <button
              type="button"
              class="agw-thread-act"
              :disabled="props.busy"
              :data-testid="`agent-thread-fork-${session.sessionId}`"
              @click.stop="emit('fork-session', session.sessionId)"
            >
              分叉
            </button>
            <button
              type="button"
              class="agw-thread-act"
              :disabled="props.busy"
              :data-testid="`agent-thread-archive-${session.sessionId}`"
              @click.stop="emit('archive-session', session.sessionId)"
            >
              归档
            </button>
          </div>
        </li>
      </ul>

      <p v-else class="agw-thread-empty">暂无活跃会话，可点击上方「新建会话」开始。</p>

      <label class="agw-archived-toggle">
        <input
          type="checkbox"
          :checked="props.includeArchived"
          :disabled="props.busy"
          data-testid="wc-include-archived"
          @change="emit('toggle-archived', ($event.target as HTMLInputElement).checked)"
        />
        <span>显示已归档会话</span>
      </label>

      <ul v-if="props.includeArchived && archivedSessions.length > 0" class="agw-thread-list" data-testid="agent-archived-threads">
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
              <span
                v-if="session.approvalMode === 'full_access'"
                class="agw-thread-bypass"
              >
                免审批
              </span>
            </span>
          </button>

          <div class="agw-thread-actions">
            <button
              type="button"
              class="agw-thread-act"
              :disabled="props.busy"
              :data-testid="`agent-thread-restore-${session.sessionId}`"
              @click.stop="emit('restore-session', session.sessionId)"
            >
              恢复
            </button>
          </div>
        </li>
      </ul>
    </div>

    <div v-else class="agw-thread-scroll agw-hide-on-rail">
      <p class="agw-thread-empty" data-testid="agent-sidebar-readonly-note">
        只读模式下已隐藏私有会话列表。
      </p>
    </div>

    <div class="agw-sidebar-foot">
      <button
        type="button"
        class="agw-settings-btn"
        aria-label="设置中心"
        data-testid="open-settings-hub"
        title="设置中心"
        @click="emit('open-settings')"
      >
        <AppIcon name="settings" :size="16" />
        <span class="agw-settings-copy agw-hide-on-rail">
          <strong>设置中心</strong>
          <span v-if="settingsSubline" class="agw-settings-alert">{{ settingsSubline }}</span>
        </span>
      </button>

      <div class="agw-foot-controls">
        <button
          type="button"
          class="agw-mode-pill agw-hide-on-rail"
          :data-mode="props.mode"
          :data-testid="props.active ? 'global-admin-toggle' : 'agent-admin-toggle'"
          @click="emit('toggle-admin')"
        >
          {{ props.mode === 'admin' ? '管理员模式' : '只读模式' }}
        </button>

        <ThemeToggle :test-id="props.active ? 'theme-toggle' : 'agent-theme-toggle'" />

        <button
          type="button"
          class="agw-icon-btn"
          data-testid="lock-session"
          aria-label="锁定会话"
          title="锁定并清除内存令牌"
          @click="emit('lock')"
        >
          <AppIcon name="lock" :size="16" />
        </button>
      </div>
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
  gap: 12px;
  padding: 14px 12px;
  border-right: 1px solid var(--rail-border);
  background: var(--rail-bg);
  color: var(--rail-text);
  box-sizing: border-box;
  min-width: 0;
  transition: width var(--duration) var(--ease-out);
}

@media (min-width: 901px) {
  .agw-sidebar.is-rail {
    width: var(--sidebar-rail);
    flex-basis: var(--sidebar-rail);
    padding: 12px 8px;
    align-items: center;
  }

  .agw-sidebar.is-rail .agw-hide-on-rail {
    display: none;
  }

  .agw-sidebar.is-rail .agw-sidebar-head {
    flex-direction: column;
    gap: 8px;
  }

  .agw-sidebar.is-rail .agw-brand-name {
    display: none;
  }

  .agw-sidebar.is-rail .agw-sidebar-actions,
  .agw-sidebar.is-rail .agw-foot-controls {
    flex-direction: column;
    width: 100%;
    align-items: center;
  }

  .agw-sidebar.is-rail .agw-action-primary,
  .agw-sidebar.is-rail .agw-action-search,
  .agw-sidebar.is-rail .agw-settings-btn {
    width: 36px;
    min-width: 36px;
    padding: 0;
    justify-content: center;
  }
}

.agw-sidebar-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding-bottom: 10px;
  border-bottom: 1px solid var(--rail-border);
  width: 100%;
}

.agw-brand {
  display: flex;
  align-items: center;
  gap: 9px;
  min-width: 0;
}

.agw-brand-badge {
  width: 30px;
  height: 30px;
  display: inline-grid;
  place-items: center;
  border-radius: var(--radius-sm);
  background: var(--primary);
  color: var(--on-primary);
  flex: none;
}

.agw-brand-name {
  font-size: var(--text-heading);
  font-weight: 700;
  letter-spacing: -0.02em;
  color: var(--rail-text);
}

.agw-head-btns {
  display: flex;
  align-items: center;
  gap: 4px;
}

.agw-icon-btn {
  width: 32px;
  min-width: 32px;
  height: 32px;
  min-height: 32px;
  padding: 0;
  display: inline-grid;
  place-items: center;
  border: 1px solid transparent;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--rail-muted);
}

.agw-sidebar-foot :deep(.theme-toggle) {
  color: var(--rail-muted);
  border-color: transparent;
  background: transparent;
}

@media (hover: hover) and (pointer: fine) {
  .agw-icon-btn:hover:not(:disabled),
  .agw-sidebar-foot :deep(.theme-toggle:hover:not(:disabled)) {
    background: var(--rail-surface);
    color: var(--rail-text);
    border-color: transparent;
  }
}

.agw-mobile-close {
  display: none;
}

.agw-sidebar-actions {
  display: flex;
  gap: 6px;
  width: 100%;
}

.agw-action-primary {
  flex: 1 1 auto;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  min-height: var(--control-h);
}

.agw-action-search {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: var(--control-h);
  padding-inline: 10px;
  border: 1px solid var(--rail-border);
  border-radius: var(--radius-sm);
  background: var(--rail-surface);
  color: var(--rail-muted);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out), border-color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-action-search:hover:not(:disabled) {
    color: var(--rail-text);
    background: var(--rail-hover);
    border-color: var(--rail-border);
  }
}

.agw-kbd {
  font-family: var(--font-mono);
  font-size: var(--text-sm);
  color: var(--rail-muted);
}

.agw-thread-scroll {
  flex: 1 1 auto;
  min-height: 0;
  width: 100%;
  overflow-y: auto;
  overscroll-behavior: contain;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.agw-thread-group-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 2px 4px;
  font-size: var(--text-sm);
  font-weight: 600;
  color: var(--rail-muted);
}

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
  gap: 3px;
}

.agw-thread-row {
  position: relative;
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 7px 8px;
  border-left: 2px solid transparent;
  border-radius: var(--radius-sm);
  transition: background-color var(--duration-fast) var(--ease-out), border-color var(--duration-fast) var(--ease-out);
  min-width: 0;
}

@media (hover: hover) and (pointer: fine) {
  .agw-thread-row:hover {
    background: var(--rail-hover);
  }
}

.agw-thread-row.is-active {
  border-left-color: var(--rail-active-bar);
  background: var(--rail-surface);
}

.agw-thread-main {
  flex: 1 1 auto;
  min-width: 0;
  padding: 0;
  border: 0;
  background: transparent;
  color: var(--rail-text);
  text-align: left;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.agw-thread-main:active:not(:disabled) {
  background: transparent;
  border-color: transparent;
  transform: none;
}

@media (hover: hover) and (pointer: fine) {
  .agw-thread-main:hover:not(:disabled) {
    background: transparent;
    border-color: transparent;
    transform: none;
  }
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
  color: var(--rail-text);
}

.agw-thread-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  font-size: var(--text-sm);
  color: var(--rail-muted);
}

.agw-thread-warn {
  color: var(--rail-warn);
  font-weight: 600;
}

.agw-thread-bypass {
  color: var(--rail-danger);
  font-weight: 600;
}

.agw-thread-actions {
  flex: none;
  display: flex;
  align-items: center;
  gap: 4px;
  opacity: 0;
  transition: opacity var(--duration-fast) var(--ease-out);
}

.agw-thread-row:focus-within .agw-thread-actions {
  opacity: 1;
}

@media (hover: hover) and (pointer: fine) {
  .agw-thread-row:hover .agw-thread-actions {
    opacity: 1;
  }
}

@media (hover: none), (pointer: coarse) {
  .agw-thread-actions {
    opacity: 1;
  }
}

.agw-thread-act {
  min-height: 24px;
  padding: 2px 6px;
  border: 0;
  border-radius: var(--radius-sm);
  background: transparent;
  color: var(--rail-muted);
  font-size: var(--text-sm);
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-thread-act:hover:not(:disabled) {
    background: var(--rail-surface);
    color: var(--rail-text);
  }
}

.agw-thread-empty {
  margin: 4px;
  font-size: var(--text-sm);
  line-height: 1.55;
  color: var(--rail-muted);
}

.agw-archived-toggle {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 6px;
  padding: 4px;
  font-size: var(--text-sm);
  color: var(--rail-muted);
  cursor: pointer;
}

.agw-archived-toggle input[type="checkbox"] {
  width: 16px;
  height: 16px;
  min-width: 16px;
  min-height: 16px;
  margin: 0;
  accent-color: var(--rail-active-bar);
  flex: none;
}

.agw-sidebar-foot {
  margin-top: auto;
  width: 100%;
  padding-top: 10px;
  border-top: 1px solid var(--rail-border);
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.agw-settings-btn {
  width: 100%;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 10px;
  min-height: var(--control-h);
  border: 1px solid var(--rail-border);
  border-radius: var(--radius-sm);
  background: var(--rail-surface);
  color: var(--rail-text);
  text-align: left;
  transition: background-color var(--duration-fast) var(--ease-out), border-color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-settings-btn:hover:not(:disabled) {
    background: var(--rail-hover);
    border-color: var(--rail-active-bar);
  }
}

.agw-settings-copy {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.agw-settings-copy strong {
  font-size: var(--text-sm);
  font-weight: 600;
  color: var(--rail-text);
}

.agw-settings-alert {
  font-size: var(--text-sm);
  color: var(--rail-warn);
  overflow-wrap: anywhere;
}

.agw-foot-controls {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}

.agw-mode-pill {
  flex: 1 1 auto;
  min-height: 32px;
  padding: 4px 8px;
  border: 1px solid var(--rail-border);
  border-radius: var(--radius-sm);
  background: var(--rail-surface);
  color: var(--rail-muted);
  font-size: var(--text-sm);
  font-weight: 500;
  text-align: center;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out), border-color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .agw-mode-pill:hover:not(:disabled) {
    background: var(--rail-hover);
    color: var(--rail-text);
  }
}

.agw-mode-pill[data-mode="admin"] {
  background: var(--rail-surface);
  border-color: var(--rail-active-bar);
  color: var(--rail-text);
  font-weight: 600;
}

@media (max-width: 900px) {
  .agw-sidebar-backdrop {
    display: block;
    position: fixed;
    inset: 0;
    z-index: 44;
    background: var(--bg);
    opacity: 0.72;
  }

  .agw-sidebar {
    position: fixed;
    top: 0;
    left: 0;
    bottom: 0;
    z-index: 45;
    width: min(296px, 88vw);
    visibility: hidden;
    transform: translateX(-100%);
    transition: transform var(--duration) var(--ease), visibility 0s linear var(--duration);
    box-shadow: var(--shadow-2);
  }

  .agw-sidebar.is-rail {
    width: min(296px, 88vw);
    padding: 12px;
    align-items: stretch;
  }

  .agw-sidebar.is-mobile-open {
    visibility: visible;
    transform: translateX(0);
    transition: transform var(--duration) var(--ease), visibility 0s;
  }

  .agw-rail-toggle {
    display: none;
  }

  .agw-mobile-close {
    display: inline-grid;
  }

  .agw-thread-actions {
    opacity: 1;
  }
}
</style>
