<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ZbaRequestError, type ZbaClient } from '../../api/zba'
import { isSafePluginUiEntryUrl, type ZbaPluginUiSession } from '../../api/plugin-ui'
import ManagementDialog from '../../shared/ui/ManagementDialog.vue'
import ErrorNotice from '../../shared/ui/ErrorNotice.vue'
import { resolveColorScheme, useTheme } from '../../shared/ui/theme'
import { acquireScheduler } from '../../shared/sync/event-scheduler'
import { toUiError, type UiError } from '../../shared/ui/ui-error'
import {
  PLUGIN_UI_HANDSHAKE_TIMEOUT_MS,
  clampPluginUiFrameHeight,
  createIframeBridgeController,
} from './plugin-ui-iframe-bridge'

const props = withDefaults(defineProps<{
  client: ZbaClient
  pluginId: string
  mode: 'read' | 'admin'
  writesEnabled: boolean
  active?: boolean
  theme?: 'light' | 'dark'
  currentGenerationId?: string
  trigger?: HTMLElement | null
  fallback?: HTMLElement | null
}>(), { active: true, theme: undefined, trigger: null, fallback: null })

const emit = defineEmits<{
  close: []
  saved: []
  'auth-expired': [error: UiError]
}>()

const { theme: appTheme } = useTheme()
const effectiveTheme = computed<'light' | 'dark'>(() => props.theme ?? resolveColorScheme(appTheme.value))

const loading = ref(true)
const error = ref<UiError | null>(null)
const session = ref<ZbaPluginUiSession | null>(null)
const staleByEvent = ref(false)
const iframeEl = ref<HTMLIFrameElement | null>(null)
const bridgeReady = ref(false)
const handshakeTimedOut = ref(false)
const reportedHeight = ref<number | null>(null)
const viewportWidth = ref(typeof window !== 'undefined' ? window.innerWidth : 1440)
const viewportHeight = ref(typeof window !== 'undefined' ? window.innerHeight : 900)
let handshakeTimer: ReturnType<typeof setTimeout> | null = null
let port1: MessagePort | null = null
let controller: ReturnType<typeof createIframeBridgeController> | null = null
let sessionClient: ZbaClient | null = null
let bridgeAttachedForSessionId: string | null = null
let openEpoch = 0
let unmounted = false
let syncHandle: ReturnType<typeof acquireScheduler> | null = null
let unsubSync: (() => void) | null = null

const effectiveGeneration = computed(() =>
  staleByEvent.value ? '__stale__' : (props.currentGenerationId || session.value?.generationId || '')
)
const generationStale = computed(() => Boolean(session.value && effectiveGeneration.value && effectiveGeneration.value !== session.value.generationId))
const iframeVisible = computed(() => bridgeReady.value || handshakeTimedOut.value)
const resolvedFrameHeight = computed<string | undefined>(() =>
  reportedHeight.value === null
    ? undefined
    : `${clampPluginUiFrameHeight(reportedHeight.value, viewportWidth.value, viewportHeight.value)}px`
)
const iframeStyle = computed(() => ({
  colorScheme: effectiveTheme.value,
  ...(resolvedFrameHeight.value ? { height: resolvedFrameHeight.value } : {}),
}))

function clearHandshakeTimer(): void {
  if (handshakeTimer !== null) {
    clearTimeout(handshakeTimer)
    handshakeTimer = null
  }
}

function resetFrameViewState(): void {
  clearHandshakeTimer()
  bridgeReady.value = false
  handshakeTimedOut.value = false
  reportedHeight.value = null
}

function scheduleHandshakeTimeout(): void {
  clearHandshakeTimer()
  handshakeTimer = setTimeout(() => {
    handshakeTimer = null
    if (!unmounted && !bridgeReady.value && session.value) {
      handshakeTimedOut.value = true
    }
  }, PLUGIN_UI_HANDSHAKE_TIMEOUT_MS)
}

function onViewportResize(): void {
  viewportWidth.value = window.innerWidth
  viewportHeight.value = window.innerHeight
}

function teardownChannel() {
  resetFrameViewState()
  controller?.dispose()
  controller = null
  if (port1) {
    port1.onmessage = null
    port1.close()
    port1 = null
  }
}

async function closeServerSession(target?: ZbaPluginUiSession | null, client?: ZbaClient | null) {
  const current = target ?? session.value
  const owner = client ?? sessionClient ?? props.client
  if (!current) return
  if (current === session.value) {
    session.value = null
    sessionClient = null
    bridgeAttachedForSessionId = null
  }
  try { await owner.closePluginUiSession(current.pluginId, current.sessionId) } catch { /* best-effort lease release */ }
}

async function openSession() {
  const epoch = ++openEpoch
  const client = props.client
  const pluginId = props.pluginId
  teardownChannel()
  const prior = session.value
  const priorClient = sessionClient
  if (prior) {
    void closeServerSession(prior, priorClient)
  }
  if (!props.active) {
    loading.value = false
    return
  }
  loading.value = true
  error.value = null
  try {
    const opened = await client.openPluginUiSession(pluginId)
    if (unmounted || epoch !== openEpoch || client !== props.client || pluginId !== props.pluginId || !props.active) {
      void closeServerSession(opened, client)
      return
    }
    if (!isSafePluginUiEntryUrl(opened.entryUrl, pluginId, opened.releaseSha256)) {
      void closeServerSession(opened, client)
      error.value = { code: 'plugin_ui_invalid_entry_url', message: '服务端返回的插件界面入口地址无效，已拒绝加载。' }
      return
    }
    session.value = opened
    sessionClient = client
    staleByEvent.value = false
    bridgeAttachedForSessionId = null
    scheduleHandshakeTimeout()
  } catch (cause) {
    if (unmounted || epoch !== openEpoch || client !== props.client) return
    const uiError = toUiError(cause)
    if (cause instanceof ZbaRequestError && cause.status === 401) {
      emit('auth-expired', uiError)
    }
    error.value = uiError
  } finally {
    if (!unmounted && epoch === openEpoch && client === props.client) {
      loading.value = false
    }
  }
}

function attachBridge() {
  const current = session.value
  const frame = iframeEl.value
  if (!current || !frame?.contentWindow) return
  if (bridgeAttachedForSessionId === current.sessionId) {
    teardownChannel()
    try { frame.src = 'about:blank' } catch { /* ignore */ }
    void closeServerSession(current, sessionClient)
    error.value = {
      code: 'plugin_ui_unexpected_navigation',
      message: '插件界面发生了非预期跳转，已断开受控桥接。请关闭或重试以建立新会话。',
    }
    return
  }
  bridgeAttachedForSessionId = current.sessionId
  teardownChannel()
  const channel = new MessageChannel()
  const localPort = channel.port1
  const localController = createIframeBridgeController(current, () => ({
    client: sessionClient ?? props.client,
    mode: props.mode,
    writesEnabled: props.writesEnabled,
    active: props.active,
    theme: effectiveTheme.value,
    currentGenerationId: effectiveGeneration.value,
    onClose: () => emit('close'),
    onSaved: () => emit('saved'),
    onAuthExpired: (status, code) => emit('auth-expired', { code, message: `认证失效 (${status})`, status }),
  }))
  port1 = localPort
  controller = localController
  scheduleHandshakeTimeout()
  localPort.onmessage = async (event: MessageEvent) => {
    const data = event.data
    if (!data || localPort !== port1 || localController !== controller) return
    const lifecycle = localController.parseLifecycleEvent(data)
    if (lifecycle) {
      if (lifecycle.type === 'ready') {
        clearHandshakeTimer()
        bridgeReady.value = true
        handshakeTimedOut.value = false
      } else if (lifecycle.type === 'resize') {
        reportedHeight.value = lifecycle.height
      }
      return
    }
    if (data.type !== 'zba.ui.request') return
    const result = await localController.dispatch(data)
    if (localPort === port1) {
      localPort.postMessage({ type: 'zba.ui.response', requestId: data.requestId, ...result })
    }
  }
  frame.contentWindow.postMessage(localController.initPayload(), '*', [channel.port2])
}

watch([() => props.mode, () => props.writesEnabled, effectiveTheme, effectiveGeneration], () => {
  if (!port1 || !controller) return
  port1.postMessage({ ...controller.initPayload(), type: 'zba.ui.state' })
})

function attachEventWatch(): void {
  unsubSync?.()
  unsubSync = null
  syncHandle?.release()
  syncHandle = null
  if (!props.active) return
  const client = props.client as Partial<ZbaClient>
  if (typeof client.listEvents !== 'function') return
  syncHandle = acquireScheduler(props.client)
  let matchedPluginChange = false
  unsubSync = syncHandle.scheduler.subscribe({
    name: `plugin-ui-${props.pluginId}`,
    matches: (ev) => {
      const hit = ev.type.startsWith('plugin.')
        && ev.type !== 'plugin.ui.opened'
        && (!ev.reasonCode || ev.reasonCode === props.pluginId)
      if (hit) matchedPluginChange = true
      return hit
    },
    reload: async () => {
      if (!matchedPluginChange) return
      matchedPluginChange = false
      staleByEvent.value = true
    },
  })
}

watch([() => props.pluginId, () => props.client, () => props.active], () => {
  attachEventWatch()
  void openSession()
})

onMounted(() => {
  window.addEventListener('resize', onViewportResize)
  attachEventWatch()
  void openSession()
})

onBeforeUnmount(() => {
  unmounted = true
  ++openEpoch
  window.removeEventListener('resize', onViewportResize)
  unsubSync?.()
  unsubSync = null
  syncHandle?.release()
  syncHandle = null
  teardownChannel()
  void closeServerSession()
})

defineExpose({
  requestLeave: () => Promise.resolve(true),
  draftCount: computed(() => 0),
})
</script>

<template>
  <ManagementDialog
    :title="session?.title || pluginId"
    title-id="plugin-ui-dialog-title"
    test-id="plugin-ui-dialog"
    :active="active"
    :trigger="trigger"
    :fallback="fallback"
    :wide="true"
    :body-flush="true"
    @close="emit('close')"
  >
    <div class="plugin-ui-frame-shell">
      <div v-if="error" class="plugin-ui-error-box">
        <ErrorNotice :error="error" />
        <button type="button" class="tonal" data-testid="plugin-ui-retry" @click="openSession">重新建立界面会话</button>
      </div>
      <p v-else-if="loading" class="plugin-ui-loading">正在建立受控插件界面会话…</p>
      <template v-else-if="session">
        <div v-if="generationStale" class="plugin-ui-banner banner inline-notice bad" role="alert">
          插件已切换到新代次，当前旧界面已禁止写入；仍可按原操作键核对未决回执。
        </div>
        <div v-else-if="!session.backendReady || !session.versionMatched" class="plugin-ui-banner banner inline-notice warn" role="alert">
          {{ !session.versionMatched ? '前后端插件版本不匹配，已禁用写入。' : '后端插件未就绪，已禁用写入。' }}
        </div>
        <div v-if="handshakeTimedOut && !bridgeReady" class="plugin-ui-banner banner inline-notice warn" data-testid="plugin-ui-handshake-timeout" role="status">
          <span>界面初始化超时，可尝试重新建立会话。</span>
          <button type="button" class="tonal plugin-ui-banner-action" data-testid="plugin-ui-timeout-retry" @click="openSession">重新建立界面会话</button>
        </div>
        <div class="plugin-ui-viewport">
          <div v-if="!iframeVisible" class="plugin-ui-pending" data-testid="plugin-ui-pending" role="status" aria-live="polite">
            正在初始化插件界面…
          </div>
          <iframe
            ref="iframeEl"
            class="plugin-ui-iframe"
            :class="{ 'is-pending': !iframeVisible }"
            :style="iframeStyle"
            sandbox="allow-scripts"
            referrerpolicy="no-referrer"
            :title="session.title"
            :src="session.entryUrl"
            @load="attachBridge"
          />
        </div>
      </template>
    </div>
  </ManagementDialog>
</template>

<style scoped>
.plugin-ui-frame-shell {
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
}
.plugin-ui-error-box {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 10px;
  padding: 16px 20px;
}
.plugin-ui-loading {
  margin: 0;
  padding: 18px 20px;
  color: var(--text-soft);
  font-size: var(--text-sm);
}
.plugin-ui-banner.inline-notice {
  margin: 0;
  padding: 12px 20px;
  border: 0;
  border-bottom: 1px solid var(--border-subtle);
  border-radius: 0;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
}
.plugin-ui-banner-action {
  flex: none;
}
.plugin-ui-viewport {
  position: relative;
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  background: var(--surface);
}
.plugin-ui-pending {
  position: absolute;
  inset: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 16px 20px;
  background: var(--surface);
  color: var(--text-soft);
  font-size: var(--text-sm);
  pointer-events: none;
  z-index: 1;
}
.plugin-ui-iframe {
  display: block;
  flex: 0 1 auto;
  width: 100%;
  height: min(68dvh, 620px);
  min-height: 220px;
  border: 0;
  border-radius: 0;
  background: var(--surface);
  opacity: 1;
  transition: opacity var(--duration-fast) var(--ease-out);
}
.plugin-ui-iframe.is-pending {
  opacity: 0;
}
@media (max-width: 640px) {
  .plugin-ui-iframe {
    height: min(72dvh, 540px);
  }
}
</style>
