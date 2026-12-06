<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import {
  WAKE_AUTH_MODES,
  WAKE_HMAC_REPLAY_WINDOW_SECONDS,
  WAKE_TRIGGER_HEADERS,
  type ZbaAgentSessionSummary,
  type ZbaClient,
  type ZbaWakeAuthMode,
  type ZbaWakeEndpointSummary,
} from '../../api/zba'
import { errorName, relativeTime } from '../../shared/friendly'
import { acquireScheduler, type SyncSubscriber } from '../../shared/sync/event-scheduler'
import { restoreFocus } from '../../shared/ui/focus-restore'
import { useModalIsolation } from '../../shared/ui/modal-isolation'
import { toUiError, type UiError } from '../../shared/ui/ui-error'

const props = withDefaults(defineProps<{
  client: ZbaClient
  canWrite: boolean
  active?: boolean
}>(), {
  active: true,
})

const emit = defineEmits<{
  'enable-admin': []
  'auth-expired': [error: UiError]
  notice: [message: string]
}>()

interface SecretModalState {
  endpointId: string
  displayName: string
  targetSessionId: string
  authMode: ZbaWakeAuthMode
  secret: string
  rotated: boolean
}

const endpoints = ref<ZbaWakeEndpointSummary[]>([])
const sessions = ref<ZbaAgentSessionSummary[]>([])
const loading = ref(false)
const mutating = ref(false)
const error = ref<UiError | null>(null)

const targetSessionId = ref('')
const manualTargetSessionId = ref('')
const displayName = ref('')
const authMode = ref<ZbaWakeAuthMode>('bearer')
const rateLimitPerMin = ref(20)
const coalesceWindowMs = ref(5000)
const maxBufferEvents = ref(32)

const editingId = ref<string | null>(null)
const editDisplayName = ref('')
const editAuthMode = ref<ZbaWakeAuthMode>('bearer')
const editRateLimitPerMin = ref(20)
const editCoalesceWindowMs = ref(5000)
const editMaxBufferEvents = ref(32)

const confirmRotateId = ref<string | null>(null)
const confirmDeleteId = ref<string | null>(null)

const oneTimeSecret = ref<SecretModalState | null>(null)
const secretCopied = ref(false)

const secretDialogRef = ref<HTMLElement | null>(null)
const secretCopyBtnRef = ref<HTMLElement | null>(null)
const sectionHeadingRef = ref<HTMLElement | null>(null)

let secretTriggerEl: HTMLElement | null = null
let loadSeq = 0
let unmounted = false
let detachScheduler: (() => void) | null = null

const hasSecretModal = computed(() => oneTimeSecret.value !== null)
useModalIsolation(secretDialogRef, () => hasSecretModal.value)

const resolvedTargetSessionId = computed(() =>
  manualTargetSessionId.value.trim() || targetSessionId.value.trim()
)

const draftCount = computed(() => {
  let count = 0
  if (displayName.value.trim() || manualTargetSessionId.value.trim()) count += 1
  if (editingId.value !== null) count += 1
  return count
})

function handleError(cause: unknown): void {
  const ui = toUiError(cause)
  const resolved = errorName(ui.code)
  error.value = resolved ? { ...ui, message: resolved } : ui
  if (ui.status === 401 || (ui.status === 403 && ui.code === 'forbidden')) {
    emit('auth-expired', ui)
  }
}

function wipeOneTimeSecret(): void {
  oneTimeSecret.value = null
  secretCopied.value = false
}

function clearSensitiveState(): void {
  endpoints.value = []
  sessions.value = []
  error.value = null
  targetSessionId.value = ''
  manualTargetSessionId.value = ''
  displayName.value = ''
  authMode.value = 'bearer'
  rateLimitPerMin.value = 20
  coalesceWindowMs.value = 5000
  maxBufferEvents.value = 32
  editingId.value = null
  editDisplayName.value = ''
  confirmRotateId.value = null
  confirmDeleteId.value = null
  wipeOneTimeSecret()
}

async function reload(reason: 'interactive' | 'background' = 'interactive'): Promise<void> {
  // ZbaScope.Admin：只读态严禁调用 GET /zba/v1/wakes 与 /agent/sessions，直接展示管理员解锁引导。
  if (!props.canWrite) {
    ++loadSeq
    clearSensitiveState()
    return
  }

  const seq = ++loadSeq
  const activeClient = props.client
  if (reason === 'interactive') {
    loading.value = true
    error.value = null
  }
  try {
    const sessionPromise = typeof activeClient.listAgentSessions === 'function'
      ? activeClient.listAgentSessions({ includeArchived: false }).catch(() => null)
      : Promise.resolve(null)

    const [wakeRes, sessRes] = await Promise.all([
      activeClient.listWakes(),
      sessionPromise,
    ])
    if (unmounted || activeClient !== props.client || seq !== loadSeq || !props.canWrite) return

    endpoints.value = wakeRes.items
    sessions.value = sessRes?.items ?? []
    if (!targetSessionId.value && sessions.value.length > 0) {
      targetSessionId.value = sessions.value[0]?.sessionId ?? ''
    }
  } catch (cause) {
    if (unmounted || activeClient !== props.client || seq !== loadSeq) return
    handleError(cause)
  } finally {
    if (!unmounted && seq === loadSeq && reason === 'interactive') {
      loading.value = false
    }
  }
}

async function createEndpoint(event?: Event): Promise<void> {
  if (!props.canWrite || mutating.value) return
  const target = resolvedTargetSessionId.value
  const name = displayName.value.trim()
  if (!target) {
    error.value = { code: 'wake_target_required', message: '请先选择或填写要唤醒的目标 Agent 会话 ID。' }
    return
  }
  if (!name) {
    error.value = { code: 'wake_name_required', message: '请填写唤醒端点显示名称。' }
    return
  }

  secretTriggerEl = event?.currentTarget instanceof HTMLElement
    ? event.currentTarget
    : (document.activeElement instanceof HTMLElement ? document.activeElement : null)

  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.createWake({
      targetSessionId: target,
      displayName: name,
      authMode: authMode.value,
      rateLimitPerMin: rateLimitPerMin.value,
      coalesceWindowMs: coalesceWindowMs.value,
      maxBufferEvents: maxBufferEvents.value,
    })
    if (unmounted || activeClient !== props.client || !props.canWrite) return
    endpoints.value = [res.endpoint, ...endpoints.value.filter((x) => x.endpointId !== res.endpoint.endpointId)]
    displayName.value = ''
    manualTargetSessionId.value = ''
    oneTimeSecret.value = {
      endpointId: res.endpoint.endpointId,
      displayName: res.endpoint.displayName,
      targetSessionId: res.endpoint.targetSessionId,
      authMode: res.endpoint.authMode,
      secret: res.secret,
      rotated: false,
    }
    secretCopied.value = false
    emit('notice', `已创建 Wake 唤醒端点 ${res.endpoint.displayName}。`)
    await nextTick()
    secretCopyBtnRef.value?.focus()
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

function beginEdit(ep: ZbaWakeEndpointSummary): void {
  editingId.value = ep.endpointId
  editDisplayName.value = ep.displayName
  editAuthMode.value = ep.authMode
  editRateLimitPerMin.value = ep.rateLimitPerMin
  editCoalesceWindowMs.value = ep.coalesceWindowMs
  editMaxBufferEvents.value = ep.maxBufferEvents
  confirmRotateId.value = null
  confirmDeleteId.value = null
}

async function saveEdit(endpointId: string): Promise<void> {
  if (!props.canWrite || mutating.value || !editDisplayName.value.trim()) return
  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const updated = await activeClient.updateWake(endpointId, {
      displayName: editDisplayName.value.trim(),
      authMode: editAuthMode.value,
      rateLimitPerMin: editRateLimitPerMin.value,
      coalesceWindowMs: editCoalesceWindowMs.value,
      maxBufferEvents: editMaxBufferEvents.value,
    })
    if (unmounted || activeClient !== props.client || !props.canWrite) return
    endpoints.value = endpoints.value.map((item) => (item.endpointId === updated.endpointId ? updated : item))
    editingId.value = null
    emit('notice', `已更新 Wake 端点 ${updated.displayName}。`)
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function toggleEnabled(ep: ZbaWakeEndpointSummary): Promise<void> {
  if (!props.canWrite || mutating.value) return
  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const updated = await activeClient.updateWake(ep.endpointId, { enabled: !ep.enabled })
    if (unmounted || activeClient !== props.client || !props.canWrite) return
    endpoints.value = endpoints.value.map((item) => (item.endpointId === updated.endpointId ? updated : item))
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function rotateSecret(ep: ZbaWakeEndpointSummary, event?: MouseEvent): Promise<void> {
  if (!props.canWrite || mutating.value) return
  secretTriggerEl = event?.currentTarget instanceof HTMLElement
    ? event.currentTarget
    : (document.activeElement instanceof HTMLElement ? document.activeElement : null)

  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.rotateWakeSecret(ep.endpointId)
    if (unmounted || activeClient !== props.client || !props.canWrite) return
    confirmRotateId.value = null
    endpoints.value = endpoints.value.map((item) => (item.endpointId === res.endpoint.endpointId ? res.endpoint : item))
    oneTimeSecret.value = {
      endpointId: res.endpoint.endpointId,
      displayName: res.endpoint.displayName,
      targetSessionId: res.endpoint.targetSessionId,
      authMode: res.endpoint.authMode,
      secret: res.secret,
      rotated: true,
    }
    secretCopied.value = false
    emit('notice', `已轮换端点 ${res.endpoint.displayName} 的一次性密钥。`)
    await nextTick()
    secretCopyBtnRef.value?.focus()
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function deleteEndpoint(endpointId: string): Promise<void> {
  if (!props.canWrite || mutating.value) return
  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.deleteWake(endpointId)
    if (unmounted || activeClient !== props.client || !props.canWrite) return
    confirmDeleteId.value = null
    if (res.deleted) {
      endpoints.value = endpoints.value.filter((item) => item.endpointId !== endpointId)
      if (editingId.value === endpointId) editingId.value = null
      emit('notice', `已删除 Wake 端点 ${endpointId}。`)
    }
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function closeSecretModal(): Promise<void> {
  wipeOneTimeSecret()
  await nextTick()
  restoreFocus(secretTriggerEl, sectionHeadingRef.value)
  secretTriggerEl = null
}

async function copyWakeSecret(): Promise<void> {
  if (!oneTimeSecret.value?.secret) return
  try {
    await navigator.clipboard?.writeText(oneTimeSecret.value.secret)
    secretCopied.value = true
  } catch {
    emit('notice', '当前浏览器限制自动剪贴板写入，请手动选中复制。')
  }
}

function authModeLabel(mode: ZbaWakeAuthMode): string {
  return mode === 'hmac_sha256' ? 'HMAC-SHA256 签名' : 'Bearer / X-Wake-Secret'
}

function onKeydown(event: KeyboardEvent): void {
  if (hasSecretModal.value && event.key === 'Escape') {
    event.preventDefault()
    void closeSecretModal()
  }
}

function attachSync(client: ZbaClient): void {
  detachScheduler?.()
  const shared = acquireScheduler(client)
  const subscriber: SyncSubscriber = {
    name: 'wake-endpoints',
    matches: (event) => props.active && props.canWrite && event.type === 'agent.wake.accepted',
    reload: async () => {
      if (props.active && props.canWrite) await reload('background')
    },
  }
  const off = shared.scheduler.subscribe(subscriber)
  detachScheduler = () => {
    off()
    shared.release()
  }
}

watch(() => props.canWrite, (writable) => {
  if (!writable) {
    ++loadSeq
    clearSensitiveState()
  } else if (props.active) {
    void reload('interactive')
  }
})

watch(() => props.active, (active) => {
  if (!active) {
    wipeOneTimeSecret()
    confirmRotateId.value = null
    confirmDeleteId.value = null
  } else if (props.canWrite) {
    void reload('interactive')
  }
})

watch(() => props.client, (client) => {
  clearSensitiveState()
  attachSync(client)
  if (props.active && props.canWrite) void reload('interactive')
})

onMounted(() => {
  attachSync(props.client)
  if (props.canWrite) void reload('interactive')
  window.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  unmounted = true
  ++loadSeq
  detachScheduler?.()
  detachScheduler = null
  clearSensitiveState()
  window.removeEventListener('keydown', onKeydown)
})

defineExpose({
  reload: () => reload('interactive'),
  draftCount,
  clearSensitiveState,
})
</script>

<template>
  <section class="wake-section" data-testid="wake-endpoints-section">
    <div class="wake-head">
      <div>
        <h3 ref="sectionHeadingRef" tabindex="-1">Wake 外部受控唤醒</h3>
        <p class="wake-hint">
          绑定目标 <code>workspace:owner</code> Agent 会话以接收 Webhook/Cron 触发；外部触发仅使用独立 Endpoint Secret，禁止使用管理员 ZBA Bearer 令牌。
        </p>
      </div>
      <span class="wake-count">共 {{ endpoints.length }} 个端点</span>
    </div>

    <p v-if="error" class="inline-notice bad" role="alert" data-testid="wake-error">
      {{ error.message }}
    </p>

    <div v-if="!props.canWrite" class="wake-readonly" data-testid="wake-readonly-gate">
      <p>Wake 端点列表与一次性 Secret 轮换受管理员权限保护；只读模式下不请求 <code>/zba/v1/wakes</code>。</p>
      <button type="button" class="primary" data-testid="wake-unlock-admin" @click="emit('enable-admin')">
        切换管理员模式
      </button>
    </div>

    <template v-else>
      <form class="wake-form" data-testid="wake-create-form" @submit.prevent="createEndpoint($event)">
        <div class="wake-form-grid">
          <label class="wake-field">
            <span>绑定现有 Agent 会话</span>
            <select v-model="targetSessionId" data-testid="wake-target-session" :disabled="mutating">
              <option value="">手动输入会话 ID…</option>
              <option v-for="s in sessions" :key="s.sessionId" :value="s.sessionId">
                {{ s.title || s.sessionId }} ({{ s.sessionId }})
              </option>
            </select>
          </label>

          <label class="wake-field">
            <span>或直接指定目标 Session ID</span>
            <input
              v-model="manualTargetSessionId"
              type="text"
              placeholder="手动输入 sessionId（可选）"
              data-testid="wake-target-session-input"
              :disabled="mutating"
            />
          </label>

          <label class="wake-field">
            <span>端点名称</span>
            <input
              v-model="displayName"
              type="text"
              placeholder="例如 CI 告警唤醒"
              data-testid="wake-display-name"
              :disabled="mutating"
            />
          </label>

          <label class="wake-field">
            <span>鉴权模式</span>
            <select v-model="authMode" data-testid="wake-auth-mode" :disabled="mutating">
              <option v-for="modeOpt in WAKE_AUTH_MODES" :key="modeOpt" :value="modeOpt">
                {{ authModeLabel(modeOpt) }}
              </option>
            </select>
          </label>

          <label class="wake-field wake-field--num">
            <span>限流（次/分）</span>
            <input v-model.number="rateLimitPerMin" type="number" min="1" max="1000" data-testid="wake-rate-limit" :disabled="mutating" />
          </label>

          <label class="wake-field wake-field--num">
            <span>合并窗口（ms）</span>
            <input v-model.number="coalesceWindowMs" type="number" min="0" max="600000" data-testid="wake-coalesce-ms" :disabled="mutating" />
          </label>

          <label class="wake-field wake-field--num">
            <span>最大缓冲事件数</span>
            <input v-model.number="maxBufferEvents" type="number" min="1" max="500" data-testid="wake-max-buffer" :disabled="mutating" />
          </label>
        </div>

        <div class="wake-form-actions">
          <button
            type="submit"
            class="primary"
            data-testid="wake-create-submit"
            :disabled="mutating || !resolvedTargetSessionId || !displayName.trim()"
          >
            {{ mutating ? '创建中…' : '创建 Wake 端点' }}
          </button>
        </div>
      </form>

      <div v-if="loading && endpoints.length === 0" class="wake-empty">正在读取 Wake 端点列表…</div>
      <div v-else-if="endpoints.length === 0" class="wake-empty" data-testid="wake-empty">
        暂无已配置的外部唤醒端点。
      </div>

      <ul v-else class="wake-list" data-testid="wake-list">
        <li
          v-for="ep in endpoints"
          :key="ep.endpointId"
          class="wake-row"
          :data-testid="`wake-item-${ep.endpointId}`"
        >
          <div v-if="editingId === ep.endpointId" class="wake-edit-box">
            <div class="wake-form-grid">
              <label class="wake-field">
                <span>端点名称</span>
                <input v-model="editDisplayName" type="text" :data-testid="`wake-edit-name-${ep.endpointId}`" />
              </label>
              <label class="wake-field">
                <span>鉴权模式</span>
                <select v-model="editAuthMode" :data-testid="`wake-edit-auth-${ep.endpointId}`">
                  <option v-for="modeOpt in WAKE_AUTH_MODES" :key="modeOpt" :value="modeOpt">
                    {{ authModeLabel(modeOpt) }}
                  </option>
                </select>
              </label>
              <label class="wake-field wake-field--num">
                <span>限流（次/分）</span>
                <input v-model.number="editRateLimitPerMin" type="number" min="1" max="1000" />
              </label>
              <label class="wake-field wake-field--num">
                <span>合并窗口（ms）</span>
                <input v-model.number="editCoalesceWindowMs" type="number" min="0" max="600000" />
              </label>
              <label class="wake-field wake-field--num">
                <span>最大缓冲</span>
                <input v-model.number="editMaxBufferEvents" type="number" min="1" max="500" />
              </label>
            </div>
            <div class="wake-item-actions">
              <button
                type="button"
                class="primary"
                :data-testid="`wake-edit-save-${ep.endpointId}`"
                :disabled="mutating || !editDisplayName.trim()"
                @click="saveEdit(ep.endpointId)"
              >
                保存改动
              </button>
              <button type="button" class="tonal" :disabled="mutating" @click="editingId = null">
                取消
              </button>
            </div>
          </div>

          <template v-else>
            <div class="wake-row-main">
              <div class="wake-row-title">
                <strong>{{ ep.displayName }}</strong>
                <span class="wake-state" :class="{ 'is-enabled': ep.enabled }">{{ ep.enabled ? '启用' : '停用' }}</span>
                <span class="wake-mode-tag">{{ authModeLabel(ep.authMode) }}</span>
              </div>
              <div class="wake-row-meta">
                <span>端点 <code>{{ ep.endpointId }}</code></span>
                <span>目标会话 <code>{{ ep.targetSessionId }}</code></span>
                <span>掩码密钥 <code>{{ ep.secretMasked }}</code></span>
                <span>限流 {{ ep.rateLimitPerMin }}/分 · 合并 {{ ep.coalesceWindowMs }}ms · 缓冲 {{ ep.maxBufferEvents }}</span>
                <span v-if="ep.droppedEventsTotal > 0">丢弃事件 {{ ep.droppedEventsTotal }}</span>
                <span v-if="ep.lastTriggeredAt">最近唤醒 {{ relativeTime(ep.lastTriggeredAt) }}</span>
              </div>
            </div>

            <div class="wake-item-actions">
              <button
                type="button"
                class="tonal"
                :data-testid="`wake-toggle-${ep.endpointId}`"
                :disabled="mutating"
                @click="toggleEnabled(ep)"
              >
                {{ ep.enabled ? '停用' : '启用' }}
              </button>
              <button
                type="button"
                class="tonal"
                :data-testid="`wake-edit-${ep.endpointId}`"
                :disabled="mutating"
                @click="beginEdit(ep)"
              >
                编辑
              </button>

              <template v-if="confirmRotateId === ep.endpointId">
                <button
                  type="button"
                  class="primary"
                  :data-testid="`wake-rotate-confirm-${ep.endpointId}`"
                  :disabled="mutating"
                  @click="rotateSecret(ep, $event)"
                >
                  确认轮换
                </button>
                <button type="button" class="tonal" :disabled="mutating" @click="confirmRotateId = null">
                  取消
                </button>
              </template>
              <button
                v-else
                type="button"
                class="tonal"
                :data-testid="`wake-rotate-${ep.endpointId}`"
                :disabled="mutating"
                @click="confirmRotateId = ep.endpointId"
              >
                轮换密钥
              </button>

              <template v-if="confirmDeleteId === ep.endpointId">
                <button
                  type="button"
                  class="danger"
                  :data-testid="`wake-delete-confirm-${ep.endpointId}`"
                  :disabled="mutating"
                  @click="deleteEndpoint(ep.endpointId)"
                >
                  确认删除
                </button>
                <button type="button" class="tonal" :disabled="mutating" @click="confirmDeleteId = null">
                  取消
                </button>
              </template>
              <button
                v-else
                type="button"
                class="danger"
                :data-testid="`wake-delete-${ep.endpointId}`"
                :disabled="mutating"
                @click="confirmDeleteId = ep.endpointId"
              >
                删除
              </button>
            </div>
          </template>
        </li>
      </ul>
    </template>

    <!-- 一次性 Wake 明文密钥弹窗：关闭/离页/降级/锁屏立即清零 -->
    <div
      v-if="oneTimeSecret"
      class="dialog-backdrop"
      data-testid="wake-secret-backdrop"
      @click.self="closeSecretModal()"
    >
      <div
        ref="secretDialogRef"
        class="dialog wake-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby="wake-secret-modal-title"
        data-testid="wake-secret-modal"
      >
        <div class="wake-modal-head">
          <h2 id="wake-secret-modal-title">
            {{ oneTimeSecret.rotated ? '新轮换的一次性 Wake Secret' : '一次性 Wake Secret' }}
          </h2>
          <button type="button" class="tonal" data-testid="wake-secret-close" @click="closeSecretModal()">
            关闭并清除
          </button>
        </div>

        <p class="wake-modal-warn">
          此明文 Secret 仅显示一次；关闭弹窗、切换设置分页、降级只读或锁定时会立即清除浏览器内存。
        </p>

        <div class="wake-secret-field">
          <span class="wake-secret-label">端点与目标会话</span>
          <code>{{ oneTimeSecret.displayName }} ({{ oneTimeSecret.endpointId }}) → {{ oneTimeSecret.targetSessionId }}</code>
        </div>

        <div class="wake-secret-field">
          <span class="wake-secret-label">明文密钥（Endpoint Secret）</span>
          <div class="wake-secret-row">
            <code class="wake-secret-code" data-testid="wake-secret-value">{{ oneTimeSecret.secret }}</code>
            <button
              ref="secretCopyBtnRef"
              type="button"
              class="primary"
              data-testid="wake-secret-copy"
              @click="copyWakeSecret()"
            >
              {{ secretCopied ? '已复制' : '复制密钥' }}
            </button>
          </div>
        </div>

        <div class="wake-secret-field">
          <span class="wake-secret-label">外部调用契约</span>
          <p class="wake-hint">
            POST <code>/zba/v1/wakes/{{ oneTimeSecret.endpointId }}/trigger</code> ·
            <template v-if="oneTimeSecret.authMode === 'hmac_sha256'">
              请求头：<code>{{ WAKE_TRIGGER_HEADERS.eventId }}</code>、<code>{{ WAKE_TRIGGER_HEADERS.timestamp }}</code>（重放窗口 {{ WAKE_HMAC_REPLAY_WINDOW_SECONDS }}s）、<code>{{ WAKE_TRIGGER_HEADERS.signature }}</code>（<code>sha256=hex</code>）
            </template>
            <template v-else>
              请求头：<code>Authorization: Bearer &lt;secret&gt;</code> 或 <code>{{ WAKE_TRIGGER_HEADERS.secret }}</code>（禁止传管理员 ZBA Bearer 令牌）
            </template>
          </p>
        </div>
      </div>
    </div>
  </section>
</template>

<style scoped>
.wake-section {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding-top: 18px;
  border-top: 1px solid var(--border);
}

.wake-head {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 10px;
}

.wake-head h3,
.wake-modal h2 {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
  letter-spacing: -0.02em;
}

.wake-hint {
  margin: 4px 0 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
  line-height: 1.55;
}

.wake-count {
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.wake-readonly {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
  padding: 14px 16px;
  border-radius: var(--radius-md);
  border: 1px solid var(--border);
  background: var(--surface-muted);
}

.wake-readonly p {
  margin: 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.wake-form {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 14px 0;
  border-bottom: 1px solid var(--border);
}

.wake-form-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
  gap: 10px 12px;
}

@media (min-width: 960px) {
  .wake-form-grid {
    grid-template-columns: repeat(4, minmax(0, 1fr));
  }
}

.wake-field {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 0;
}

.wake-field span {
  font-size: var(--text-sm);
  color: var(--text-muted);
  font-weight: 500;
}

.wake-form-actions {
  display: flex;
  justify-content: flex-end;
}

.wake-empty {
  padding: 12px 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.wake-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.wake-row {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 12px;
  padding: 12px 0;
  border-bottom: 1px solid var(--border);
}

.wake-row-main {
  flex: 1 1 280px;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wake-row-title {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

.wake-state,
.wake-mode-tag {
  font-size: var(--text-sm);
  padding: 1px 8px;
  border-radius: var(--radius);
  border: 1px solid var(--border);
  color: var(--text-muted);
  background: var(--surface-muted);
}

.wake-state.is-enabled {
  background: var(--ok-bg);
  color: var(--ok-text);
  border-color: var(--border);
}

.wake-row-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 6px 14px;
  font-size: var(--text-sm);
  color: var(--text-muted);
  overflow-wrap: anywhere;
}

.wake-item-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
}

.wake-edit-box {
  width: 100%;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.wake-modal {
  display: flex;
  flex-direction: column;
  gap: 14px;
  max-width: 580px;
}

.wake-modal-head {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
}

.wake-modal-warn {
  margin: 0;
  padding: 10px 12px;
  border-radius: var(--radius);
  border: 1px solid var(--border);
  background: var(--warn-bg);
  color: var(--warn-text);
  font-size: var(--text-sm);
  line-height: 1.55;
}

.wake-secret-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wake-secret-label {
  font-size: var(--text-sm);
  font-weight: 600;
  color: var(--text-muted);
}

.wake-secret-row {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}

.wake-secret-code {
  flex: 1 1 240px;
  padding: 8px 10px;
  border-radius: var(--radius);
  border: 1px solid var(--border);
  background: var(--surface-muted);
  font-family: var(--font-mono);
  font-size: var(--text-sm);
  overflow-wrap: anywhere;
}
</style>
