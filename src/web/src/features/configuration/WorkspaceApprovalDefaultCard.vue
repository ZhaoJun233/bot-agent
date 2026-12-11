<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import {
  ZbaClient,
  ZbaRequestError,
  type ZbaWorkspaceApprovalMode
} from '../../api/zba'
import { errorName } from '../../shared/friendly'
import AppIcon from '../../shared/ui/AppIcon.vue'
import ErrorNotice from '../../shared/ui/ErrorNotice.vue'
import StatusBadge from '../../shared/ui/StatusBadge.vue'
import { toUiError, type UiError } from '../../shared/ui/ui-error'

const props = withDefaults(defineProps<{
  client: ZbaClient
  mode: 'read' | 'admin'
  writesEnabled: boolean
  active?: boolean
}>(), { active: true })

const emit = defineEmits<{
  'enable-admin': []
  'auth-expired': [error: UiError]
}>()

const writable = computed(() => props.mode === 'admin' && props.writesEnabled)

const loading = ref(false)
const saving = ref(false)
const loaded = ref(false)
const error = ref<UiError | null>(null)
const notice = ref<string | null>(null)

const savedMode = ref<ZbaWorkspaceApprovalMode>('tool_level')
const draftMode = ref<ZbaWorkspaceApprovalMode>('tool_level')
const fullAccessAck = ref(false)

let loadSeq = 0
let saveSeq = 0
let saveVersion = 0
let sessionEpoch = 0
let unmounted = false

const isDirty = computed(() => loaded.value && draftMode.value !== savedMode.value)
const requiresFullAccessAck = computed(
  () => isDirty.value && draftMode.value === 'full_access' && savedMode.value !== 'full_access'
)
const canSave = computed(
  () => writable.value && isDirty.value && !saving.value && (!requiresFullAccessAck.value || fullAccessAck.value)
)

function normalizeWorkspaceMode(value: string | undefined): ZbaWorkspaceApprovalMode {
  return value === 'full_access' ? 'full_access' : 'tool_level'
}

function handleFailure(err: unknown): void {
  if (err instanceof ZbaRequestError && (err.status === 401 || (err.status === 403 && writable.value))) {
    emit('auth-expired', toUiError(err))
    return
  }
  const uiErr = toUiError(err)
  const friendly = err instanceof ZbaRequestError ? errorName(err.code) : null
  error.value = friendly ? { ...uiErr, message: friendly } : uiErr
}

function resetState(): void {
  loaded.value = false
  loading.value = false
  saving.value = false
  error.value = null
  notice.value = null
  savedMode.value = 'tool_level'
  draftMode.value = 'tool_level'
  fullAccessAck.value = false
}

function discardDraftsOnLeave(): void {
  draftMode.value = savedMode.value
  fullAccessAck.value = false
  notice.value = null
  error.value = null
}

function endSession(): void {
  ++sessionEpoch
  ++loadSeq
  ++saveSeq
  ++saveVersion
  resetState()
}

async function reload(): Promise<void> {
  if (!props.active || !writable.value || saving.value || typeof props.client.listAgentSessions !== 'function') {
    return
  }
  const myEpoch = sessionEpoch
  const myLoadSeq = ++loadSeq
  const startedSaveVersion = saveVersion
  const client = props.client
  loading.value = true
  error.value = null
  try {
    const page = await client.listAgentSessions({ includeArchived: false, limit: 1 })
    if (
      unmounted
      || myEpoch !== sessionEpoch
      || myLoadSeq !== loadSeq
      || saveVersion !== startedSaveVersion
      || saving.value
      || client !== props.client
      || !writable.value
    ) {
      return
    }
    const nextSaved = normalizeWorkspaceMode(page.defaultApprovalMode)
    const preserveDraft = loaded.value && draftMode.value !== savedMode.value
    savedMode.value = nextSaved
    if (!preserveDraft) {
      draftMode.value = nextSaved
      fullAccessAck.value = false
    }
    loaded.value = true
  } catch (err) {
    if (
      unmounted
      || myEpoch !== sessionEpoch
      || myLoadSeq !== loadSeq
      || saveVersion !== startedSaveVersion
      || saving.value
      || client !== props.client
      || !writable.value
    ) {
      return
    }
    handleFailure(err)
  } finally {
    if (!unmounted && myEpoch === sessionEpoch && myLoadSeq === loadSeq) {
      loading.value = false
    }
  }
}

async function save(): Promise<void> {
  if (!canSave.value || typeof props.client.updateWorkspaceDefaultApprovalMode !== 'function') return
  const targetMode = draftMode.value
  const myEpoch = sessionEpoch
  const mySaveSeq = ++saveSeq
  ++saveVersion
  const client = props.client
  saving.value = true
  error.value = null
  notice.value = null
  try {
    const res = await client.updateWorkspaceDefaultApprovalMode(targetMode)
    if (unmounted || myEpoch !== sessionEpoch || mySaveSeq !== saveSeq || client !== props.client || !writable.value) return
    ++saveVersion
    const persisted = normalizeWorkspaceMode(res.defaultApprovalMode)
    savedMode.value = persisted
    draftMode.value = persisted
    fullAccessAck.value = false
    loaded.value = true
    notice.value = persisted === 'full_access'
      ? '已保存：返回 Agent 工作台点击「+ 新建会话」时将默认选中「完全权限 · 免审批」。'
      : '已保存：返回 Agent 工作台点击「+ 新建会话」时将默认选中「审批受控」。'
  } catch (err) {
    if (unmounted || myEpoch !== sessionEpoch || mySaveSeq !== saveSeq || client !== props.client || !writable.value) return
    handleFailure(err)
  } finally {
    if (!unmounted && myEpoch === sessionEpoch && mySaveSeq === saveSeq) {
      saving.value = false
    }
  }
}

watch(draftMode, (next) => {
  if (next !== 'full_access') {
    fullAccessAck.value = false
  }
  if (next !== savedMode.value) {
    notice.value = null
  }
})

watch([writable, () => props.active, () => props.client], ([canWrite, isActive]) => {
  if (!canWrite) {
    ++sessionEpoch
    ++loadSeq
    ++saveSeq
    ++saveVersion
    resetState()
    return
  }
  if (isActive) {
    void reload()
  }
})

onMounted(() => {
  if (props.active && writable.value) {
    void reload()
  }
})

onBeforeUnmount(() => {
  unmounted = true
  ++sessionEpoch
  ++loadSeq
  ++saveSeq
  ++saveVersion
})

defineExpose({
  reload,
  hasUnsavedChanges: () => isDirty.value,
  discardDraftsOnLeave,
  endSession
})
</script>

<template>
  <section class="panel wad-card" data-testid="workspace-approval-default-card" aria-labelledby="wad-title">
    <div class="panel-heading">
      <div class="wad-head-copy">
        <h3 id="wad-title">新建工作台会话默认审批模式</h3>
        <p class="wad-sub">
          仅决定工作台（<code>workspace:owner</code>）点击「+ 新建会话」时的初始默认值，创建前仍可在草稿条单独改选。既有会话、群聊外部通道风控与远端节点全局急停均不受影响。
        </p>
      </div>
      <div class="wad-actions">
        <StatusBadge
          v-if="writable && loaded"
          :tone="savedMode === 'full_access' ? 'bad' : 'accent'"
          :label="savedMode === 'full_access' ? '默认：完全权限 · 免审批' : '默认：审批受控'"
          dot
          data-testid="wad-status-badge"
        />
        <button
          v-if="writable"
          type="button"
          class="tonal small"
          :disabled="loading || saving"
          data-testid="wad-reload"
          @click="reload"
        >
          <AppIcon name="refresh" :size="14" />
          {{ loading ? '读取中…' : '刷新' }}
        </button>
      </div>
    </div>

    <div v-if="!writable" class="inline-notice wad-readonly" data-testid="wad-readonly">
      <div>
        <strong>出厂默认：审批受控</strong>
        <p>为保障隐私与隔离边界，仅管理员模式可读改当前工作台新建会话的默认审批策略。</p>
      </div>
      <button
        type="button"
        class="tonal"
        data-testid="wad-enable-admin"
        :disabled="!props.writesEnabled"
        @click="emit('enable-admin')"
      >
        进入管理员模式
      </button>
    </div>

    <template v-else>
      <ErrorNotice :error="error" title="读取或保存默认审批模式失败" />
      <p v-if="notice" class="inline-notice ok" role="status" data-testid="wad-notice">{{ notice }}</p>

      <div class="wad-grid" role="radiogroup" aria-label="新建工作台会话默认审批模式">
        <label
          class="wad-option"
          :class="{ 'is-selected': draftMode === 'tool_level' }"
          data-testid="wad-option-tool-level"
        >
          <input
            v-model="draftMode"
            type="radio"
            name="workspace-default-approval-mode"
            value="tool_level"
            :disabled="loading || saving"
          />
          <span class="wad-option-body">
            <span class="wad-option-head">
              <AppIcon name="shield" :size="15" />
              <strong>审批受控（推荐）</strong>
            </span>
            <small>每次风险工具调用均暂停等待人工确认，安全性最高。</small>
          </span>
        </label>

        <label
          class="wad-option wad-option--danger"
          :class="{ 'is-selected': draftMode === 'full_access' }"
          data-testid="wad-option-full-access"
        >
          <input
            v-model="draftMode"
            type="radio"
            name="workspace-default-approval-mode"
            value="full_access"
            :disabled="loading || saving"
          />
          <span class="wad-option-body">
            <span class="wad-option-head">
              <AppIcon name="bolt" :size="15" />
              <strong>完全权限 · 免审批（高风险）</strong>
            </span>
            <small>新建工作台会话及其派生子代理默认自动放行工具调用，并完整记录审计轨迹。</small>
          </span>
        </label>
      </div>

      <label v-if="requiresFullAccessAck" class="wad-ack" data-testid="wad-full-access-ack-box">
        <input
          v-model="fullAccessAck"
          type="checkbox"
          data-testid="wad-full-access-ack"
          :disabled="saving"
        />
        <span>我已了解风险：此后新建的工作台会话及其子代理将默认免审批自动执行工具</span>
      </label>

      <div class="wad-foot">
        <button
          type="button"
          class="primary"
          data-testid="wad-save"
          :disabled="!canSave"
          @click="save"
        >
          {{ saving ? '保存中…' : '保存默认策略' }}
        </button>
        <button
          v-if="isDirty"
          type="button"
          class="tonal"
          data-testid="wad-reset"
          :disabled="saving"
          @click="discardDraftsOnLeave"
        >
          重置更改
        </button>
      </div>
    </template>
  </section>
</template>

<style scoped>
.wad-card {
  margin-top: var(--space-4, 1rem);
  display: flex;
  flex-direction: column;
  gap: 14px;
}
.wad-card .panel-heading {
  margin-bottom: 0;
  align-items: flex-start;
}
.wad-head-copy {
  min-width: 0;
  flex: 1 1 320px;
}
.wad-head-copy h3 {
  margin: 0;
  font-size: var(--text-lg);
  font-weight: 600;
}
.wad-sub {
  margin: 4px 0 0;
  color: var(--text-muted);
  font-size: var(--text-sm);
  line-height: 1.6;
}
.wad-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
.wad-readonly {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}
.wad-readonly p {
  margin: 4px 0 0;
  color: var(--text-muted);
}
.wad-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(260px, 100%), 1fr));
  gap: 12px;
}
.wad-option {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 14px 16px;
  border: 1px solid var(--border-input);
  border-radius: var(--radius-md);
  background: var(--surface);
  color: var(--text);
  cursor: pointer;
  transition: border-color var(--duration-fast) var(--ease-out), background-color var(--duration-fast) var(--ease-out);
}
.wad-option input[type="radio"] {
  flex: none;
  margin: 2px 0 0;
}
.wad-option.is-selected {
  border-color: var(--primary);
  background: var(--accent-tint);
}
.wad-option--danger.is-selected {
  border-color: var(--signal-red);
  background: var(--signal-red-bg);
}
.wad-option-body {
  display: grid;
  gap: 4px;
  min-width: 0;
}
.wad-option-head {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: var(--text-base);
}
.wad-option--danger.is-selected .wad-option-head {
  color: var(--signal-red-text);
}
.wad-option-body small {
  font-size: var(--text-sm);
  color: var(--text-muted);
  line-height: 1.55;
}
.wad-ack {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 12px 14px;
  border: 1px solid var(--signal-red);
  border-radius: var(--radius-md);
  background: var(--signal-red-bg);
  color: var(--signal-red-text);
  font-size: var(--text-sm);
  font-weight: 500;
  cursor: pointer;
}
.wad-ack input[type="checkbox"] {
  flex: none;
  accent-color: var(--signal-red);
}
.wad-foot {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
@media (hover: hover) and (pointer: fine) {
  .wad-option:hover {
    border-color: var(--accent-deep);
  }
  .wad-option--danger:hover {
    border-color: var(--signal-red);
  }
}
</style>
