<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import {
  type ZbaAgentInputKind,
  type ZbaAgentInputView,
  type ZbaAgentRolloutEntryView,
  type ZbaAgentSearchHitView,
  type ZbaAgentSessionSummary,
  type ZbaClient,
  type ZbaSubagentAction,
  type ZbaSubagentSummary,
} from '../../api/zba'
import { stateName } from '../../shared/friendly'
import AgentInputQueuePanel from './AgentInputQueuePanel.vue'
import AgentSubagentDrawer from './AgentSubagentDrawer.vue'
import { formatBytes, groupRolloutEntries, rolloutKindLabel } from './transcript-groups'

const props = defineProps<{
  client: ZbaClient
  canWrite: boolean
  active: boolean
}>()

const emit = defineEmits<{
  error: [err: unknown]
  notice: [message: string]
}>()

const busy = ref(false)
const sessions = ref<ZbaAgentSessionSummary[]>([])
const selectedSessionId = ref<string | null>(null)
const includeArchived = ref(false)
const workspaceTotalBytes = ref(0)
const softLimitWarning = ref(false)

const newSessionTitle = ref('')
const rolloutEntries = ref<ZbaAgentRolloutEntryView[]>([])
const nextBeforeSeq = ref<number | null>(null)
const pendingInputs = ref<ZbaAgentInputView[]>([])

const searchQuery = ref('')
const searchHits = ref<ZbaAgentSearchHitView[]>([])
const searchedQuery = ref<string | null>(null)

const composerKind = ref<ZbaAgentInputKind>('prompt')
const composerText = ref('')

const subagentsOpen = ref(false)
const includeArchivedSubagents = ref(false)
const subagents = ref<ZbaSubagentSummary[]>([])

const expandedActivityIds = reactive<Record<string, boolean>>({})
const queuePanelRef = ref<InstanceType<typeof AgentInputQueuePanel> | null>(null)
const subagentDrawerRef = ref<InstanceType<typeof AgentSubagentDrawer> | null>(null)

let loadSeq = 0
let subagentSeq = 0
let searchSeq = 0
let mutationSeq = 0

const selectedSession = computed(() =>
  sessions.value.find((s) => s.sessionId === selectedSessionId.value) ?? null
)

const isArchivedSession = computed(() => selectedSession.value?.status === 'archived')
const isRunningSession = computed(() => Boolean(selectedSession.value?.activeRunId))
const transcriptBlocks = computed(() => groupRolloutEntries(rolloutEntries.value))
const hasDraft = computed(() => Boolean(composerText.value.trim() || newSessionTitle.value.trim()))

function hasAgentClientSupport(): boolean {
  return typeof props.client.listAgentSessions === 'function'
}

function clearSessionDetailState(): void {
  rolloutEntries.value = []
  nextBeforeSeq.value = null
  pendingInputs.value = []
  subagents.value = []
  for (const key of Object.keys(expandedActivityIds)) {
    delete expandedActivityIds[key]
  }
  queuePanelRef.value?.resetEditing()
  subagentDrawerRef.value?.clearDrafts()
}

function clearSensitiveState(): void {
  ++loadSeq
  ++subagentSeq
  ++searchSeq
  ++mutationSeq
  busy.value = false
  sessions.value = []
  selectedSessionId.value = null
  workspaceTotalBytes.value = 0
  softLimitWarning.value = false
  newSessionTitle.value = ''
  searchQuery.value = ''
  searchHits.value = []
  searchedQuery.value = null
  composerText.value = ''
  subagentsOpen.value = false
  clearSessionDetailState()
}

async function loadSessionDetail(sessionId: string, client: ZbaClient, seq: number): Promise<void> {
  const [rolloutPage, inputResp, subResp] = await Promise.all([
    client.readAgentRollout(sessionId, { limit: 50 }),
    client.listAgentInputs(sessionId),
    client.listAgentSubagents(sessionId, includeArchivedSubagents.value),
  ])
  if (seq !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
  rolloutEntries.value = rolloutPage.items
  nextBeforeSeq.value = rolloutPage.nextBeforeSeq ?? null
  pendingInputs.value = inputResp.items
  subagents.value = subResp.items
}

async function refresh(throwOnError = false): Promise<void> {
  if (!props.canWrite || !hasAgentClientSupport()) return
  const seq = ++loadSeq
  ++subagentSeq
  const client = props.client
  try {
    const page = await client.listAgentSessions({
      scopeKind: 'workspace_owner',
      scopeKey: 'workspace:owner',
      includeArchived: includeArchived.value,
      limit: 50,
    })
    if (seq !== loadSeq || client !== props.client || !props.canWrite) return
    sessions.value = page.items
    workspaceTotalBytes.value = page.workspaceTotalBytes
    softLimitWarning.value = page.softLimitWarning

    const currentStillExists = selectedSessionId.value
      && page.items.some((s) => s.sessionId === selectedSessionId.value)
    if (!currentStillExists) {
      const preferred = page.items.find((s) => s.isCurrent) ?? page.items[0] ?? null
      selectedSessionId.value = preferred?.sessionId ?? null
    }

    if (selectedSessionId.value) {
      await loadSessionDetail(selectedSessionId.value, client, seq)
    } else {
      clearSessionDetailState()
    }
  } catch (err) {
    if (seq !== loadSeq || client !== props.client || !props.canWrite) return
    if (throwOnError) throw err
    emit('error', err)
  }
}

async function selectSession(sessionId: string): Promise<void> {
  if (!props.canWrite || !hasAgentClientSupport() || !sessionId) return
  selectedSessionId.value = sessionId
  clearSessionDetailState()
  const client = props.client
  const seq = ++loadSeq
  ++subagentSeq
  ++mutationSeq
  try {
    await loadSessionDetail(sessionId, client, seq)
  } catch (err) {
    if (seq === loadSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) {
      emit('error', err)
    }
  }
}

async function createSession(): Promise<void> {
  if (!props.canWrite || busy.value || !hasAgentClientSupport()) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    const title = newSessionTitle.value.trim()
    const created = await client.createAgentSession(title ? { title } : {})
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite) return
    newSessionTitle.value = ''
    selectedSessionId.value = created.sessionId
    clearSessionDetailState()
    await refresh()
    emit('notice', `已新建会话 ${created.title}`)
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function submitComposer(): Promise<void> {
  if (!props.canWrite || busy.value || !hasAgentClientSupport()) return
  const sessionId = selectedSessionId.value
  const text = composerText.value.trim()
  if (!sessionId || !text) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    if (composerKind.value === 'prompt') {
      await client.promptAgentSession(sessionId, text)
    } else {
      await client.enqueueAgentInput(sessionId, { kind: composerKind.value, text })
    }
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    composerText.value = ''
    await refresh()
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function loadOlderRollout(): Promise<void> {
  const sessionId = selectedSessionId.value
  const cursor = nextBeforeSeq.value
  if (!props.canWrite || busy.value || !sessionId || !cursor || !hasAgentClientSupport()) return
  const client = props.client
  busy.value = true
  const seq = ++loadSeq
  try {
    const older = await client.readAgentRollout(sessionId, { beforeSeq: cursor, limit: 50 })
    if (seq !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    const existingSeqs = new Set(rolloutEntries.value.map((e) => e.seq))
    const merged = [...older.items.filter((e) => !existingSeqs.has(e.seq)), ...rolloutEntries.value]
      .sort((a, b) => a.seq - b.seq)
    rolloutEntries.value = merged
    nextBeforeSeq.value = older.nextBeforeSeq ?? null
  } catch (err) {
    if (seq === loadSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function handleEditInput(inputId: string, text: string): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || busy.value || !sessionId) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    const resp = await client.updateAgentInput(sessionId, inputId, { text })
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    pendingInputs.value = resp.items
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function handlePromoteInput(inputId: string): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || busy.value || !sessionId) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    const resp = await client.updateAgentInput(sessionId, inputId, { promoteToSteer: true })
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    pendingInputs.value = resp.items
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function handleReorderInputs(orderedIds: string[]): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || busy.value || !sessionId) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    const resp = await client.reorderAgentInputs(sessionId, orderedIds)
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    pendingInputs.value = resp.items
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function handleDeleteInput(inputId: string): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || busy.value || !sessionId) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    const resp = await client.deleteAgentInput(sessionId, inputId)
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    pendingInputs.value = resp.items
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function runSessionAction(action: 'continue' | 'stop' | 'compact' | 'fork' | 'archive' | 'restore'): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || busy.value || !sessionId) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    if (action === 'continue') {
      await client.continueAgentSession(sessionId)
    } else if (action === 'stop') {
      await client.stopAgentSession(sessionId, 'stopped_by_user')
      if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
      emit('notice', '已请求停止当前运行。')
    } else if (action === 'compact') {
      await client.compactAgentSession(sessionId)
      if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
      emit('notice', '已完成上下文压缩摘要。')
    } else if (action === 'fork') {
      const forked = await client.forkAgentSession(sessionId, {})
      if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
      selectedSessionId.value = forked.sessionId
      clearSessionDetailState()
      emit('notice', `已创建独立分叉会话 ${forked.title}`)
    } else if (action === 'archive') {
      await client.archiveAgentSession(sessionId)
      if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
      emit('notice', '已归档当前会话。')
    } else if (action === 'restore') {
      await client.restoreAgentSession(sessionId)
      if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
      emit('notice', '已恢复归档会话。')
    }
    if (mSeq === mutationSeq && client === props.client && props.canWrite) {
      await refresh()
    }
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

async function runSearch(): Promise<void> {
  const q = searchQuery.value.trim()
  if (!props.canWrite || busy.value || !q || !hasAgentClientSupport()) return
  const client = props.client
  const baseLoad = loadSeq
  const seq = ++searchSeq
  busy.value = true
  try {
    const resp = await client.searchAgentSessions({
      query: q,
      scopeKind: 'workspace_owner',
      limit: 50,
    })
    if (seq !== searchSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite) return
    searchHits.value = resp.hits
    searchedQuery.value = resp.query
  } catch (err) {
    if (seq === searchSeq && baseLoad === loadSeq && client === props.client && props.canWrite) emit('error', err)
  } finally {
    busy.value = false
  }
}

function clearSearch(): void {
  ++searchSeq
  searchQuery.value = ''
  searchHits.value = []
  searchedQuery.value = null
}

async function jumpToSearchHit(hit: ZbaAgentSearchHitView): Promise<void> {
  clearSearch()
  await selectSession(hit.sessionId)
}

async function refreshSubagents(): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || !sessionId || !hasAgentClientSupport()) return
  const client = props.client
  const baseLoad = loadSeq
  const seq = ++subagentSeq
  try {
    const resp = await client.listAgentSubagents(sessionId, includeArchivedSubagents.value)
    if (seq !== subagentSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    subagents.value = resp.items
  } catch (err) {
    if (seq === subagentSeq && baseLoad === loadSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) {
      emit('error', err)
    }
  }
}

async function handleSubagentControl(childId: string, action: ZbaSubagentAction, text?: string): Promise<void> {
  const sessionId = selectedSessionId.value
  if (!props.canWrite || busy.value || !sessionId) return
  const client = props.client
  const baseLoad = loadSeq
  const mSeq = ++mutationSeq
  busy.value = true
  try {
    await client.controlAgentSubagent(sessionId, childId, { action, text })
    if (mSeq !== mutationSeq || baseLoad !== loadSeq || client !== props.client || !props.canWrite || selectedSessionId.value !== sessionId) return
    await refresh()
  } catch (err) {
    if (mSeq === mutationSeq && client === props.client && props.canWrite && selectedSessionId.value === sessionId) emit('error', err)
  } finally {
    busy.value = false
  }
}

function toggleActivity(blockId: string): void {
  expandedActivityIds[blockId] = !expandedActivityIds[blockId]
}

watch(() => props.canWrite, (writable) => {
  if (!writable) {
    clearSensitiveState()
  } else if (props.active) {
    void refresh()
  }
})

watch(() => props.active, (isActive) => {
  if (isActive && props.canWrite) {
    void refresh()
  }
})

watch(() => props.client, () => {
  clearSensitiveState()
  if (props.active && props.canWrite) {
    void refresh()
  }
})

onMounted(() => {
  if (props.active && props.canWrite) {
    void refresh()
  }
})

defineExpose({ refresh, clearSensitiveState, hasDraft })
</script>

<template>
  <div class="wc-console" data-testid="wc-console">
    <div v-if="softLimitWarning" class="inline-notice warn" role="status" data-testid="wc-soft-limit-banner">
      工作台历史总容量已达 {{ formatBytes(workspaceTotalBytes) }}（软上限 256 MiB），建议及时压缩或归档旧会话。
    </div>

    <div class="wc-toolbar">
      <div class="wc-session-picker">
        <select
          :value="selectedSessionId ?? ''"
          :disabled="busy || sessions.length === 0"
          data-testid="wc-session-select"
          @change="selectSession(($event.target as HTMLSelectElement).value)"
        >
          <option v-if="sessions.length === 0" value="">暂无会话，请先新建</option>
          <option v-for="s in sessions" :key="s.sessionId" :value="s.sessionId">
            {{ s.title }} · {{ stateName(s.status) }} (seq {{ s.headSeq }})
          </option>
        </select>
        <label class="wc-check-inline">
          <input
            v-model="includeArchived"
            type="checkbox"
            :disabled="busy"
            data-testid="wc-include-archived"
            @change="refresh()"
          />
          含归档
        </label>
        <button type="button" class="tonal" :disabled="busy" data-testid="wc-refresh" @click="refresh()">刷新</button>
      </div>

      <div class="wc-session-create">
        <input
          v-model="newSessionTitle"
          type="text"
          placeholder="新会话标题（可选）…"
          :disabled="busy"
          data-testid="wc-new-title"
        />
        <button type="button" class="btn primary" :disabled="busy" data-testid="wc-create-session" @click="createSession">
          新建会话
        </button>
      </div>

      <div v-if="selectedSession" class="wc-action-bar">
        <button
          type="button"
          class="tonal"
          :disabled="busy || isArchivedSession || isRunningSession"
          data-testid="wc-compact"
          @click="runSessionAction('compact')"
        >
          压缩摘要
        </button>
        <button
          type="button"
          class="tonal"
          :disabled="busy || isArchivedSession"
          data-testid="wc-fork"
          @click="runSessionAction('fork')"
        >
          独立分叉
        </button>
        <button
          type="button"
          class="tonal"
          :disabled="busy || isArchivedSession || isRunningSession"
          data-testid="wc-continue"
          @click="runSessionAction('continue')"
        >
          继续
        </button>
        <button
          v-if="isRunningSession"
          type="button"
          class="danger"
          :disabled="busy"
          data-testid="wc-stop"
          @click="runSessionAction('stop')"
        >
          停止
        </button>
        <button
          v-if="!isArchivedSession"
          type="button"
          class="tonal"
          :disabled="busy"
          data-testid="wc-archive"
          @click="runSessionAction('archive')"
        >
          归档
        </button>
        <button
          v-else
          type="button"
          class="btn primary"
          :disabled="busy"
          data-testid="wc-restore"
          @click="runSessionAction('restore')"
        >
          恢复
        </button>
        <button
          type="button"
          class="tonal"
          data-testid="wc-subagents-toggle"
          @click="subagentsOpen = !subagentsOpen"
        >
          子代理 ({{ subagents.length }})
        </button>
      </div>
    </div>

    <div class="wc-search-bar" data-testid="wc-search-bar">
      <input
        v-model="searchQuery"
        type="search"
        placeholder="检索 workspace:owner 历史 Rollout…"
        :disabled="busy"
        data-testid="wc-search-input"
        @keydown.enter.prevent="runSearch"
      />
      <button type="button" class="tonal" :disabled="busy || !searchQuery.trim()" data-testid="wc-search-submit" @click="runSearch">
        检索
      </button>
      <button v-if="searchedQuery !== null" type="button" class="tonal" data-testid="wc-search-clear" @click="clearSearch">
        清除
      </button>
    </div>

    <div v-if="searchedQuery !== null" class="wc-search-results" data-testid="wc-search-results">
      <div class="wc-search-meta muted">搜索「{{ searchedQuery }}」命中 {{ searchHits.length }} 条：</div>
      <ul v-if="searchHits.length > 0" class="wc-hit-list">
        <li v-for="hit in searchHits" :key="hit.entryId" class="wc-hit-item">
          <button type="button" class="wc-hit-btn" :data-testid="`wc-search-hit-${hit.entryId}`" @click="jumpToSearchHit(hit)">
            <strong>{{ hit.sessionId }} · #{{ hit.seq }} ({{ rolloutKindLabel(hit.kind) }})</strong>
            <span class="wc-hit-snippet">{{ hit.snippet }}</span>
          </button>
        </li>
      </ul>
      <p v-else class="muted wc-empty-hint">未找到匹配的 workspace:owner 历史条目。</p>
    </div>

    <div class="wc-transcript" data-testid="wc-transcript">
      <div v-if="nextBeforeSeq !== null" class="wc-load-older-row">
        <button type="button" class="tonal" :disabled="busy" data-testid="wc-load-older" @click="loadOlderRollout">
          加载更早记录（seq &lt; {{ nextBeforeSeq }}）
        </button>
      </div>

      <template v-for="block in transcriptBlocks" :key="block.id">
        <div
          v-if="block.type === 'activity'"
          class="wc-activity-group"
          :data-testid="`wc-activity-group-${block.id}`"
        >
          <button
            type="button"
            class="wc-activity-toggle"
            :aria-expanded="Boolean(expandedActivityIds[block.id])"
            :data-testid="`wc-activity-toggle-${block.id}`"
            @click="toggleActivity(block.id)"
          >
            <span>活动轨迹 · {{ block.entries.length }} 项（seq {{ block.seqStart }}–{{ block.seqEnd }}）</span>
            <span v-if="block.toolNames.length > 0" class="muted"> · {{ block.toolNames.join(', ') }}</span>
            <span>{{ expandedActivityIds[block.id] ? '收起 ▲' : '展开 ▼' }}</span>
          </button>
          <div v-if="expandedActivityIds[block.id]" class="wc-activity-details" :data-testid="`wc-activity-details-${block.id}`">
            <div v-for="item in block.entries" :key="item.entryId" class="wc-activity-entry">
              <div class="wc-entry-meta">
                <strong>{{ rolloutKindLabel(item.kind) }}</strong>
                <span v-if="item.toolName"> · {{ item.toolName }}</span>
                <span v-if="item.toolCallId"> · {{ item.toolCallId }}</span>
                <span class="muted"> · #{{ item.seq }}</span>
                <span v-if="item.truncated" class="badge">已截断</span>
              </div>
              <pre class="wc-entry-pre">{{ item.contentText || item.payloadJson }}</pre>
            </div>
          </div>
        </div>

        <article
          v-else
          class="wc-entry"
          :class="{
            'wc-compaction-card': block.entry.kind === 'compaction_summary',
            'wc-subagent-report': block.entry.kind === 'subagent_report',
            'wc-entry--assistant': block.entry.role === 'assistant',
          }"
          :data-testid="block.entry.kind === 'compaction_summary' ? 'wc-compaction-card' : `wc-entry-${block.entry.seq}`"
        >
          <div class="wc-entry-meta">
            <strong>{{ rolloutKindLabel(block.entry.kind) }}</strong>
            <span class="muted"> · #{{ block.entry.seq }} · epoch {{ block.entry.compactionEpoch }}</span>
            <span v-if="block.entry.truncated" class="badge">已截断</span>
          </div>
          <p class="wc-entry-body">{{ block.entry.contentText }}</p>
        </article>
      </template>

      <p v-if="selectedSession && transcriptBlocks.length === 0" class="muted wc-empty-hint">
        当前会话尚无 Rollout 历史，可在下方发送 Prompt 启动或入队。
      </p>
    </div>

    <AgentInputQueuePanel
      ref="queuePanelRef"
      :items="pendingInputs"
      :can-write="canWrite && !isArchivedSession"
      :disabled="busy"
      @edit="handleEditInput"
      @promote="handlePromoteInput"
      @reorder="handleReorderInputs"
      @delete="handleDeleteInput"
    />

    <form v-if="selectedSession && !isArchivedSession" class="wc-composer" data-testid="wc-composer" @submit.prevent="submitComposer">
      <div class="wc-composer-bar">
        <select v-model="composerKind" :disabled="busy" data-testid="wc-input-kind">
          <option value="prompt">Prompt（空闲立即执行）</option>
          <option value="steer">Steer（运行中优先插队引导）</option>
          <option value="followup">FollowUp（当前轮收尾后继续）</option>
        </select>
      </div>
      <textarea
        v-model="composerText"
        rows="3"
        placeholder="输入指令或队列追问内容…"
        :disabled="busy"
        data-testid="wc-input-text"
      />
      <div class="wc-composer-actions">
        <button type="submit" class="btn primary" :disabled="busy || !composerText.trim()" data-testid="wc-input-submit">
          {{ composerKind === 'prompt' ? '执行 Prompt' : '加入队列' }}
        </button>
      </div>
    </form>

    <AgentSubagentDrawer
      ref="subagentDrawerRef"
      :open="subagentsOpen"
      :items="subagents"
      :include-archived="includeArchivedSubagents"
      :can-write="canWrite"
      :disabled="busy"
      @update:include-archived="(v) => { includeArchivedSubagents = v; void refreshSubagents() }"
      @refresh="refreshSubagents"
      @close="subagentsOpen = false"
      @control="handleSubagentControl"
    />
  </div>
</template>

<style scoped>
.wc-console {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}

.wc-toolbar,
.wc-search-results {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.wc-session-picker,
.wc-session-create,
.wc-action-bar,
.wc-search-bar,
.wc-composer-bar {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
  min-width: 0;
}

.wc-session-picker select,
.wc-session-create input,
.wc-search-bar input,
.wc-composer-bar select,
.wc-composer textarea {
  flex: 1 1 160px;
  min-width: 0;
  box-sizing: border-box;
  padding: 6px 8px;
  border-radius: var(--radius-sm);
  border: 1px solid var(--border-input);
  background: var(--surface);
  color: var(--text);
}

.wc-composer textarea {
  width: 100%;
}

.wc-composer {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wc-composer-actions {
  display: flex;
  justify-content: flex-end;
}

.wc-check-inline {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: var(--text-xs);
}

.wc-search-results {
  border: 1px solid var(--border);
  border-radius: var(--radius-sm);
  padding: 8px;
  background: var(--surface-muted);
}

.wc-hit-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wc-hit-btn {
  width: 100%;
  text-align: left;
  padding: 6px 8px;
  border-radius: var(--radius-sm);
  border: 1px solid var(--border);
  background: var(--surface);
  color: var(--text);
  display: flex;
  flex-direction: column;
  gap: 2px;
  cursor: pointer;
}

.wc-hit-snippet {
  font-size: var(--text-xs);
  color: var(--text-muted);
  overflow-wrap: anywhere;
}

.wc-transcript {
  max-height: 440px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.wc-load-older-row {
  display: flex;
  justify-content: center;
}

.wc-entry {
  border: 1px solid var(--border);
  border-radius: var(--radius);
  padding: 8px 10px;
  background: var(--surface);
  min-width: 0;
}

.wc-entry--assistant {
  background: var(--surface-muted);
}

.wc-compaction-card {
  background: var(--accent-tint);
  border-color: var(--accent-strong);
}

.wc-subagent-report {
  border-left: 3px solid var(--primary);
}

.wc-entry-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  align-items: center;
  font-size: var(--text-xs);
  margin-bottom: 4px;
}

.wc-entry-body {
  margin: 0;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.wc-activity-group {
  border: 1px dashed var(--border);
  border-radius: var(--radius-sm);
  background: var(--surface-muted);
  min-width: 0;
}

.wc-activity-toggle {
  width: 100%;
  text-align: left;
  padding: 6px 8px;
  border: 0;
  background: transparent;
  color: var(--text);
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  gap: 6px;
  cursor: pointer;
  font-size: var(--text-xs);
}

.wc-activity-details {
  border-top: 1px solid var(--border-subtle);
  padding: 6px 8px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.wc-activity-entry {
  border: 1px solid var(--border-subtle);
  border-radius: var(--radius-sm);
  padding: 6px;
  background: var(--surface);
}

.wc-entry-pre {
  margin: 0;
  font-family: var(--font-mono);
  font-size: var(--text-xs);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.wc-empty-hint {
  margin: 0;
  font-size: var(--text-xs);
}
</style>
