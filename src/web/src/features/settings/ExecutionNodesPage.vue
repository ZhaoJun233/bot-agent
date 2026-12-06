<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type {
  ZbaClient,
  ZbaExecutionNodePairingResponse,
  ZbaExecutionNodeSummary,
} from '../../api/zba'
import { errorName, relativeTime } from '../../shared/friendly'
import { acquireScheduler, type SyncSubscriber } from '../../shared/sync/event-scheduler'
import AppIcon from '../../shared/ui/AppIcon.vue'
import BreakableId from '../../shared/ui/BreakableId.vue'
import ErrorNotice from '../../shared/ui/ErrorNotice.vue'
import PageHeader from '../../shared/ui/PageHeader.vue'
import StatusBadge from '../../shared/ui/StatusBadge.vue'
import { restoreFocus } from '../../shared/ui/focus-restore'
import { useModalIsolation } from '../../shared/ui/modal-isolation'
import { toUiError, type UiError } from '../../shared/ui/ui-error'

const props = withDefaults(defineProps<{
  client: ZbaClient
  mode: 'read' | 'admin'
  writesEnabled: boolean
  active?: boolean
}>(), {
  active: true,
})

const emit = defineEmits<{
  'enable-admin': []
  'auth-expired': [error: UiError]
  busy: [value: boolean]
}>()

const canWrite = computed(() => props.mode === 'admin' && props.writesEnabled)

const enabled = ref(true)
const serverPinSha256 = ref('')
const nodes = ref<ZbaExecutionNodeSummary[]>([])
const loading = ref(false)
const mutating = ref(false)
const error = ref<UiError | null>(null)
const notice = ref<string | null>(null)

const pairNodeId = ref('')
const pairTtlSeconds = ref(600)
const pairingSecret = ref<ZbaExecutionNodePairingResponse | null>(null)
const pairingCopied = ref(false)
const pinCopied = ref(false)

const confirmKillNodeId = ref<string | null>(null)
const killAllModalOpen = ref(false)
const killAllAcknowledged = ref(false)

const headerRef = ref<{ heading: HTMLElement | null } | null>(null)
const pairingDialogRef = ref<HTMLElement | null>(null)
const pairingCopyBtnRef = ref<HTMLElement | null>(null)
const killAllDialogRef = ref<HTMLElement | null>(null)
const killAllAckInputRef = ref<HTMLInputElement | null>(null)

let pairingTriggerEl: HTMLElement | null = null
let killAllTriggerEl: HTMLElement | null = null
let loadSeq = 0
let unmounted = false
let detachScheduler: (() => void) | null = null

const hasPairingModal = computed(() => pairingSecret.value !== null)
useModalIsolation(pairingDialogRef, () => hasPairingModal.value)
useModalIsolation(killAllDialogRef, () => killAllModalOpen.value)

const onlineCount = computed(() => nodes.value.filter((item) => item.connected).length)
const draftCount = computed(() => (pairNodeId.value.trim().length > 0 ? 1 : 0))

function handleError(cause: unknown): void {
  const ui = toUiError(cause)
  const resolved = errorName(ui.code)
  error.value = resolved ? { ...ui, message: resolved } : ui
  if (ui.status === 401 || (ui.status === 403 && ui.code === 'forbidden')) {
    emit('auth-expired', ui)
  }
}

function wipeOneTimeSecrets(): void {
  pairingSecret.value = null
  pairingCopied.value = false
  pinCopied.value = false
}

function resetConfirmations(): void {
  confirmKillNodeId.value = null
  killAllModalOpen.value = false
  killAllAcknowledged.value = false
}

function discardSecretsOnLeave(): void {
  wipeOneTimeSecrets()
  resetConfirmations()
}

async function reload(reason: 'interactive' | 'background' = 'interactive'): Promise<void> {
  const seq = ++loadSeq
  const activeClient = props.client
  if (reason === 'interactive') {
    loading.value = true
    error.value = null
    emit('busy', true)
  }
  try {
    const res = await activeClient.listExecutionNodes()
    if (unmounted || activeClient !== props.client || seq !== loadSeq) return
    enabled.value = res.enabled
    serverPinSha256.value = res.serverPinSha256
    nodes.value = res.items
  } catch (cause) {
    if (unmounted || activeClient !== props.client || seq !== loadSeq) return
    handleError(cause)
  } finally {
    if (!unmounted && seq === loadSeq && reason === 'interactive') {
      loading.value = false
      emit('busy', false)
    }
  }
}

async function createPairing(event?: MouseEvent): Promise<void> {
  if (!canWrite.value || !enabled.value || mutating.value) return
  const nodeId = pairNodeId.value.trim()
  if (!nodeId) {
    error.value = { code: 'invalid_node_id', message: '请输入目标执行节点 ID（如 edge-mac-1）。' }
    return
  }
  const ttl = Number.isFinite(pairTtlSeconds.value)
    ? Math.max(60, Math.min(3600, Math.trunc(pairTtlSeconds.value)))
    : 600

  pairingTriggerEl = event?.currentTarget instanceof HTMLElement
    ? event.currentTarget
    : (document.activeElement instanceof HTMLElement ? document.activeElement : null)

  mutating.value = true
  error.value = null
  notice.value = null
  const activeClient = props.client
  try {
    const created = await activeClient.createExecutionNodePairing({ nodeId, ttlSeconds: ttl })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    pairingSecret.value = created
    pairingCopied.value = false
    pinCopied.value = false
    pairNodeId.value = ''
    await nextTick()
    pairingCopyBtnRef.value?.focus()
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function closePairingModal(): Promise<void> {
  wipeOneTimeSecrets()
  await nextTick()
  restoreFocus(pairingTriggerEl, headerRef.value?.heading)
  pairingTriggerEl = null
}

async function copySecretText(value: string, target: 'token' | 'pin'): Promise<void> {
  if (!value) return
  try {
    await navigator.clipboard?.writeText(value)
    if (target === 'token') pairingCopied.value = true
    else pinCopied.value = true
  } catch {
    notice.value = '当前浏览器限制自动剪贴板写入，请手动选中复制。'
  }
}

async function toggleNodeApi(node: ZbaExecutionNodeSummary): Promise<void> {
  if (!canWrite.value || !enabled.value || mutating.value) return
  mutating.value = true
  error.value = null
  notice.value = null
  const activeClient = props.client
  try {
    const updated = await activeClient.updateExecutionNode(node.nodeId, { apiEnabled: !node.apiEnabled })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    nodes.value = nodes.value.map((item) => (item.nodeId === updated.nodeId ? updated : item))
    notice.value = updated.apiEnabled
      ? `已允许执行节点 ${updated.nodeId} 接收 API 调用。`
      : `已暂停执行节点 ${updated.nodeId} 的 API 调用。`
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function executeKillNode(nodeId: string): Promise<void> {
  if (!canWrite.value || !enabled.value || mutating.value) return
  mutating.value = true
  error.value = null
  notice.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.killExecutionNode(nodeId, 'panel_operator_kill')
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    confirmKillNodeId.value = null
    notice.value = `已下线节点 ${nodeId}（终止 ${res.killedCount} 个连接，吊销 ${res.revokedGrants} 项授权）。`
    await reload('background')
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

async function openKillAllModal(event?: MouseEvent): Promise<void> {
  if (!canWrite.value || !enabled.value || mutating.value) return
  killAllTriggerEl = event?.currentTarget instanceof HTMLElement
    ? event.currentTarget
    : (document.activeElement instanceof HTMLElement ? document.activeElement : null)
  killAllAcknowledged.value = false
  killAllModalOpen.value = true
  await nextTick()
  killAllAckInputRef.value?.focus()
}

async function closeKillAllModal(): Promise<void> {
  killAllModalOpen.value = false
  killAllAcknowledged.value = false
  await nextTick()
  restoreFocus(killAllTriggerEl, headerRef.value?.heading)
  killAllTriggerEl = null
}

async function executeKillAll(): Promise<void> {
  if (!canWrite.value || !enabled.value || !killAllAcknowledged.value || mutating.value) return
  mutating.value = true
  error.value = null
  notice.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.killAllExecutionNodes('panel_operator_kill_all')
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    await closeKillAllModal()
    notice.value = `已触发全局紧急急停（断开 ${res.killedCount} 个节点，吊销 ${res.revokedGrants} 项授权）。`
    await reload('background')
  } catch (cause) {
    if (!unmounted && activeClient === props.client) handleError(cause)
  } finally {
    if (!unmounted) mutating.value = false
  }
}

function onKeydown(event: KeyboardEvent): void {
  if (event.key !== 'Escape') return
  if (hasPairingModal.value) {
    event.preventDefault()
    void closePairingModal()
    return
  }
  if (killAllModalOpen.value) {
    event.preventDefault()
    void closeKillAllModal()
  }
}

function attachSync(client: ZbaClient): void {
  detachScheduler?.()
  const shared = acquireScheduler(client)
  const subscriber: SyncSubscriber = {
    name: 'execution-nodes',
    matches: (event) => props.active && event.type.startsWith('execution.node.'),
    reload: async () => {
      if (props.active) await reload('background')
    },
  }
  const off = shared.scheduler.subscribe(subscriber)
  detachScheduler = () => {
    off()
    shared.release()
  }
}

async function requestLeave(
  reason: 'lock' | 'downgrade' | 'navigate',
  _trigger?: HTMLElement | null
): Promise<boolean> {
  if (reason === 'lock' || reason === 'downgrade' || reason === 'navigate') {
    discardSecretsOnLeave()
  }
  return true
}

watch(canWrite, (writable) => {
  if (!writable) {
    discardSecretsOnLeave()
    pairNodeId.value = ''
  }
})

watch(() => props.active, (active) => {
  if (!active) {
    discardSecretsOnLeave()
  } else {
    void reload('interactive')
  }
})

watch(() => props.client, (client) => {
  discardSecretsOnLeave()
  pairNodeId.value = ''
  attachSync(client)
  void reload('interactive')
})

onMounted(() => {
  attachSync(props.client)
  void reload('interactive')
  window.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  unmounted = true
  ++loadSeq
  detachScheduler?.()
  detachScheduler = null
  discardSecretsOnLeave()
  window.removeEventListener('keydown', onKeydown)
})

defineExpose({
  reload: () => reload('interactive'),
  draftCount,
  requestLeave,
  discardSecretsOnLeave,
})
</script>

<template>
  <section class="domain-page en-page" data-testid="execution-nodes-page">
    <PageHeader
      ref="headerRef"
      title="执行节点"
      title-id="execution-nodes-title"
      description="统一管理远端 ExecutionNode 节点在线态、一次性配对签发、API 调用放行与紧急断连。"
    >
      <template #metadata>
        <span v-if="enabled">
          在线 <strong>{{ onlineCount }}</strong> / {{ nodes.length }}
          <template v-if="serverPinSha256"> · 指纹 <code>{{ serverPinSha256.slice(0, 12) }}…</code></template>
        </span>
        <span v-else>后端执行节点能力：未启用</span>
      </template>

      <template #actions>
        <button
          v-if="!canWrite"
          type="button"
          class="tonal"
          data-testid="en-unlock-admin"
          @click="emit('enable-admin')"
        >
          <AppIcon name="shield" :size="15" />
          切换管理员以操作
        </button>

        <button
          v-if="enabled"
          type="button"
          class="danger"
          data-testid="en-kill-all"
          :disabled="!canWrite || mutating"
          @click="openKillAllModal($event)"
        >
          <AppIcon name="stop" :size="15" />
          全局急停 KillAll
        </button>
      </template>
    </PageHeader>

    <ErrorNotice v-if="error" :error="error" data-testid="en-error" />

    <p v-if="notice" class="inline-notice ok" role="status" data-testid="en-notice">
      {{ notice }}
    </p>

    <section v-if="!enabled" class="panel en-disabled-card" data-testid="en-disabled-guide">
      <h2>执行节点特性未在后端开启</h2>
      <p class="en-copy">
        当前服务实例的 <code>ExecutionNode</code> 开关处于关闭状态，仅开放本地内置容器执行目标（<code>local.container</code>）。
      </p>
      <p class="en-hint">
        如需接入远端受控节点，请在服务端安全配置中启用 ExecutionNode 监听与证书指纹校验后刷新本页；只读态与会话主舞台不受影响。
      </p>
    </section>

    <template v-else>
      <section class="en-section">
        <div class="en-section-head">
          <div>
            <h2>生成一次性配对凭据</h2>
            <p class="en-hint">配对码仅在本次弹窗中展示一次；关闭弹窗、离开本页或锁定会话时立即清除内存。</p>
          </div>
          <span v-if="!canWrite" class="en-lock-note" data-testid="en-readonly-note">只读模式 · 写操作已锁定</span>
        </div>

        <form class="en-pair-form" @submit.prevent="createPairing()">
          <label class="en-field">
            <span>节点标识（Node ID）</span>
            <input
              v-model="pairNodeId"
              type="text"
              placeholder="例如 edge-node-01"
              data-testid="en-pair-node-id"
              :disabled="!canWrite || mutating"
            />
          </label>
          <label class="en-field en-field--narrow">
            <span>有效期（秒）</span>
            <input
              v-model.number="pairTtlSeconds"
              type="number"
              min="60"
              max="3600"
              data-testid="en-pair-ttl"
              :disabled="!canWrite || mutating"
            />
          </label>
          <button
            type="submit"
            class="primary"
            data-testid="en-pair-submit"
            :disabled="!canWrite || mutating || pairNodeId.trim().length === 0"
          >
            {{ mutating ? '签发中…' : '签发配对码' }}
          </button>
        </form>
      </section>

      <section class="en-section">
        <div class="en-section-head">
          <h2>已登记执行节点</h2>
          <span class="en-hint">共 {{ nodes.length }} 个节点</span>
        </div>

        <div v-if="loading && nodes.length === 0" class="en-empty">正在读取执行节点状态…</div>
        <div v-else-if="nodes.length === 0" class="en-empty" data-testid="en-empty">
          暂无已连接或登记的远端执行节点。请先使用上方表单签发一次性配对码并完成节点握手。
        </div>

        <ul v-else class="en-list" data-testid="en-node-list">
          <li
            v-for="node in nodes"
            :key="node.nodeId"
            class="en-row"
            :data-testid="`en-node-${node.nodeId}`"
          >
            <div class="en-row-main">
              <div class="en-row-title">
                <strong>{{ node.nodeId }}</strong>
                <StatusBadge
                  :tone="node.connected ? 'ok' : 'neutral'"
                  :label="node.connected ? '在线' : '离线'"
                  dot
                />
                <StatusBadge
                  :tone="node.apiEnabled ? 'ok' : 'warn'"
                  :label="node.apiEnabled ? 'API 已放行' : 'API 已停用'"
                />
              </div>

              <div class="en-row-meta">
                <span>目标 <code>{{ node.targetId }}</code></span>
                <span>Epoch <code class="tabular-nums">{{ node.targetEpoch }}</code></span>
                <span>授权 <strong class="tabular-nums">{{ node.activeGrants }}</strong></span>
                <span>环境 <code>{{ node.os }}/{{ node.arch }} ({{ node.shell }})</code></span>
                <span v-if="node.agentHome">工作目录 <BreakableId :value="node.agentHome" /></span>
                <span v-if="node.lastActivity">最近活跃 {{ relativeTime(node.lastActivity) }}</span>
              </div>
            </div>

            <div class="en-row-actions">
              <button
                type="button"
                class="tonal"
                :data-testid="`en-toggle-api-${node.nodeId}`"
                :disabled="!canWrite || mutating"
                @click="toggleNodeApi(node)"
              >
                {{ node.apiEnabled ? '停用 API' : '启用 API' }}
              </button>

              <template v-if="confirmKillNodeId === node.nodeId">
                <button
                  type="button"
                  class="danger"
                  :data-testid="`en-kill-confirm-${node.nodeId}`"
                  :disabled="!canWrite || mutating"
                  @click="executeKillNode(node.nodeId)"
                >
                  确认断连
                </button>
                <button
                  type="button"
                  class="tonal"
                  :disabled="mutating"
                  @click="confirmKillNodeId = null"
                >
                  取消
                </button>
              </template>
              <button
                v-else
                type="button"
                class="danger"
                :data-testid="`en-kill-${node.nodeId}`"
                :disabled="!canWrite || mutating"
                @click="confirmKillNodeId = node.nodeId"
              >
                Kill 节点
              </button>
            </div>
          </li>
        </ul>
      </section>
    </template>

    <!-- 一次性配对码弹窗：关闭/离页/降级/锁屏立即清零 -->
    <div
      v-if="pairingSecret"
      class="dialog-backdrop"
      data-testid="en-pairing-backdrop"
      @click.self="closePairingModal()"
    >
      <div
        ref="pairingDialogRef"
        class="dialog en-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby="en-pairing-modal-title"
        data-testid="en-pairing-modal"
      >
        <div class="en-modal-head">
          <h2 id="en-pairing-modal-title">一次性节点配对凭据</h2>
          <button type="button" class="tonal" data-testid="en-pairing-close" @click="closePairingModal()">
            关闭并清除
          </button>
        </div>

        <p class="en-modal-warn">
          请立即复制配对码并完成节点绑定。关闭此弹窗或离开页面后，系统将立即清除该一次性明文凭据。
        </p>

        <div class="en-secret-field">
          <span class="en-secret-label">Node ID / Pairing ID</span>
          <code>{{ pairingSecret.nodeId }} · {{ pairingSecret.pairingId }}</code>
        </div>

        <div class="en-secret-field">
          <span class="en-secret-label">一次性配对码（PairingToken）</span>
          <div class="en-secret-row">
            <code class="en-secret-code" data-testid="en-pairing-token">{{ pairingSecret.pairingToken }}</code>
            <button
              ref="pairingCopyBtnRef"
              type="button"
              class="primary"
              data-testid="en-pairing-copy"
              @click="copySecretText(pairingSecret.pairingToken, 'token')"
            >
              {{ pairingCopied ? '已复制' : '复制配对码' }}
            </button>
          </div>
        </div>

        <div class="en-secret-field">
          <span class="en-secret-label">服务端证书指纹（ServerPinSha256）</span>
          <div class="en-secret-row">
            <code class="en-secret-code" data-testid="en-pairing-pin">{{ pairingSecret.serverPinSha256 }}</code>
            <button
              type="button"
              class="tonal"
              data-testid="en-pin-copy"
              @click="copySecretText(pairingSecret.serverPinSha256, 'pin')"
            >
              {{ pinCopied ? '已复制' : '复制指纹' }}
            </button>
          </div>
        </div>

        <p class="en-hint">过期时间：<code>{{ pairingSecret.expiresAt }}</code></p>
      </div>
    </div>

    <!-- 全局 KillAll 二次确认弹窗 -->
    <div
      v-if="killAllModalOpen"
      class="dialog-backdrop"
      data-testid="en-kill-all-backdrop"
      @click.self="closeKillAllModal()"
    >
      <div
        ref="killAllDialogRef"
        class="dialog en-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby="en-kill-all-title"
        data-testid="en-kill-all-modal"
      >
        <h2 id="en-kill-all-title">确认执行全局紧急急停（KillAll）</h2>
        <p class="en-modal-warn">
          此操作将立即断开所有已连接的远端 ExecutionNode 并吊销全部活跃授权，依赖远端节点的会话工具调用会即时中断。
        </p>

        <label class="en-ack-check">
          <input
            ref="killAllAckInputRef"
            v-model="killAllAcknowledged"
            type="checkbox"
            data-testid="en-kill-all-ack"
          />
          <span>我已确认断开全部远端执行节点与授权</span>
        </label>

        <div class="dialog-actions">
          <button type="button" class="tonal" :disabled="mutating" @click="closeKillAllModal()">
            取消
          </button>
          <button
            type="button"
            class="danger"
            data-testid="en-kill-all-confirm"
            :disabled="!killAllAcknowledged || mutating"
            @click="executeKillAll()"
          >
            {{ mutating ? '急停执行中…' : '确认全局 KillAll' }}
          </button>
        </div>
      </div>
    </div>
  </section>
</template>

<style scoped>
.en-page {
  display: flex;
  flex-direction: column;
  gap: 24px;
}

.en-disabled-card {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.en-disabled-card h2,
.en-section-head h2,
.en-modal h2 {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
  letter-spacing: -0.02em;
}

.en-copy {
  margin: 0;
  font-size: var(--text-body);
  color: var(--text);
  line-height: 1.6;
}

.en-hint {
  margin: 4px 0 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
  line-height: 1.55;
}

.en-section {
  padding-top: 20px;
  border-top: 1px solid var(--border);
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.en-section-head {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 10px;
}

.en-lock-note {
  font-size: var(--text-sm);
  color: var(--text-muted);
  padding: 4px 10px;
  border-radius: var(--radius);
  border: 1px solid var(--border);
  background: var(--surface-muted);
}

.en-pair-form {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  gap: 12px;
}

.en-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  flex: 1 1 220px;
  min-width: 0;
}

.en-field--narrow {
  flex: 0 1 140px;
}

.en-field span {
  font-size: var(--text-sm);
  color: var(--text-muted);
  font-weight: 500;
}

.en-empty {
  padding: 20px 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.en-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.en-row {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 12px;
  padding: 14px 0;
  border-bottom: 1px solid var(--border);
}

.en-row-main {
  flex: 1 1 320px;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.en-row-title {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.en-row-title strong {
  font-size: var(--text-body);
  font-weight: 600;
}

.en-row-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 8px 16px;
  font-size: var(--text-sm);
  color: var(--text-muted);
  overflow-wrap: anywhere;
}

.en-row-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}

.en-modal {
  display: flex;
  flex-direction: column;
  gap: 14px;
  max-width: 560px;
}

.en-modal-head {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
}

.en-modal-warn {
  margin: 0;
  padding: 10px 12px;
  border-radius: var(--radius);
  border: 1px solid var(--border);
  background: var(--warn-bg);
  color: var(--warn-text);
  font-size: var(--text-sm);
  line-height: 1.55;
}

.en-secret-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.en-secret-label {
  font-size: var(--text-sm);
  font-weight: 600;
  color: var(--text-muted);
}

.en-secret-row {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}

.en-secret-code {
  flex: 1 1 240px;
  padding: 8px 10px;
  border-radius: var(--radius);
  border: 1px solid var(--border);
  background: var(--surface-muted);
  font-family: var(--font-mono);
  font-size: var(--text-sm);
  overflow-wrap: anywhere;
}

.en-ack-check {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: var(--text-sm);
  color: var(--text);
  cursor: pointer;
}

.tabular-nums {
  font-variant-numeric: tabular-nums;
}
</style>
