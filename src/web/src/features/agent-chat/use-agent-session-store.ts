import { computed, getCurrentScope, onScopeDispose, reactive, readonly, ref } from 'vue'
import {
  ZbaRequestError,
  type ZbaAgentAttemptView,
  type ZbaAgentInputKind,
  type ZbaAgentInputView,
  type ZbaAgentRolloutEntryView,
  type ZbaAgentSearchHitView,
  type ZbaAgentSessionCreateRequest,
  type ZbaAgentSessionSummary,
  type ZbaAgentStreamFrame,
  type ZbaApprovalSummary,
  type ZbaClient,
  type ZbaEvent,
  type ZbaSubagentAction,
  type ZbaSubagentSummary,
  type ZbaWorkspaceApprovalMode,
} from '../../api/zba'
import {
  connectAgentSessionStream,
  type AgentSessionStreamHandle,
  type AgentSessionStreamState,
} from '../../api/zba-agent-stream'
import { acquireScheduler } from '../../shared/sync/event-scheduler'
import { applyStreamFrame, type LiveRunState } from './live-run-state'
import { groupRolloutEntries } from './transcript-groups'

export interface AgentDraftConfig {
  title: string
  targetId: string
  cwd: string
  modelProfileId: string
  approvalMode: ZbaWorkspaceApprovalMode | null
}

export interface AgentSearchState {
  query: string
  searchedQuery: string | null
  hits: ZbaAgentSearchHitView[]
  searching: boolean
}

export interface ExecutionTargetOption {
  targetId: string
  nodeId: string | null
  label: string
  kind: 'local' | 'remote'
  connected: boolean
  apiEnabled: boolean
  os?: string
  arch?: string
  activeGrants?: number
}

export interface UseAgentSessionStoreOptions {
  getClient: () => ZbaClient
  canWrite: () => boolean
  manageApprovals?: () => boolean
  streamEnabled?: () => boolean
  acquireEvents?: typeof acquireScheduler
  onError?: (err: unknown) => void
  onNotice?: (message: string) => void
  onApprovalWaiting?: () => void
}

const LOCAL_TARGET_OPTION: ExecutionTargetOption = {
  targetId: 'local.container',
  nodeId: null,
  label: '本地容器 (local.container)',
  kind: 'local',
  connected: true,
  apiEnabled: true,
}

function emptyDraftConfig(): AgentDraftConfig {
  return {
    title: '',
    targetId: LOCAL_TARGET_OPTION.targetId,
    cwd: '',
    modelProfileId: '',
    approvalMode: null,
  }
}

export function deriveSessionTitleFromText(text: string, maxChars = 48): string {
  const firstLine = text
    .split(/\r?\n/)
    .map((line) => line.trim())
    .find((line) => line.length > 0) ?? ''
  const normalized = firstLine.replace(/\s+/g, ' ').trim()
  if (normalized.length <= maxChars) return normalized
  return `${normalized.slice(0, Math.max(1, maxChars - 1))}…`
}

export function isApprovalForSession(
  item: ZbaApprovalSummary,
  sessionId: string,
  childSessionIds?: ReadonlySet<string>
): boolean {
  if (!sessionId) return false
  if (item.parentSessionId === sessionId || item.sessionId === sessionId) return true
  if (item.sessionId && childSessionIds?.has(item.sessionId)) return true
  const rawSession = item.session
  if (!rawSession) return false
  if (rawSession === sessionId || rawSession === `session:${sessionId}`) return true
  if (rawSession.startsWith('session:')) {
    const targetId = rawSession.slice('session:'.length)
    return Boolean(childSessionIds?.has(targetId))
  }
  return Boolean(childSessionIds?.has(rawSession))
}

function hasAgentClientSupport(client: ZbaClient): boolean {
  return typeof client.listAgentSessions === 'function'
}

export function useAgentSessionStore(options: UseAgentSessionStoreOptions) {
  const sessions = ref<ZbaAgentSessionSummary[]>([])
  const selectedSessionId = ref<string | null>(null)
  const includeArchived = ref(false)
  const isDraftMode = ref(false)
  const draftConfig = reactive<AgentDraftConfig>(emptyDraftConfig())

  const composerText = ref('')
  const composerKind = ref<ZbaAgentInputKind>('prompt')

  const rolloutEntries = ref<ZbaAgentRolloutEntryView[]>([])
  const nextBeforeSeq = ref<number | null>(null)
  const pendingInputs = ref<ZbaAgentInputView[]>([])

  const subagents = ref<ZbaSubagentSummary[]>([])
  const includeArchivedSubagents = ref(false)
  const attempts = ref<ZbaAgentAttemptView[]>([])

  const executionNodesEnabled = ref<boolean | null>(null)
  const executionTargets = ref<ExecutionTargetOption[]>([LOCAL_TARGET_OPTION])
  const pendingApprovals = ref<ZbaApprovalSummary[]>([])

  const workspaceTotalBytes = ref(0)
  const softLimitWarning = ref(false)
  const workspaceDefaultApprovalMode = ref<ZbaWorkspaceApprovalMode>('tool_level')
  const busy = ref(false)

  const liveRun = ref<LiveRunState | null>(null)
  const streamState = ref<AgentSessionStreamState>('closed')

  const searchState = reactive<AgentSearchState>({
    query: '',
    searchedQuery: null,
    hits: [],
    searching: false,
  })

  let loadSeq = 0
  let contextEpoch = 0
  let mutationSeq = 0
  let busySeq = 0
  let searchSeq = 0
  let subagentSeq = 0
  let attemptSeq = 0
  let targetSeq = 0
  let approvalSeq = 0
  let activeStreamHandle: AgentSessionStreamHandle | null = null
  let activeStreamSessionId: string | null = null
  let activeStreamClient: ZbaClient | null = null
  let activeStreamEpoch: number | null = null
  let activeStreamReadyLatestSeq: number | null = null
  let activeStreamReadyActiveRunId: string | null = null
  let reconcileTimer: ReturnType<typeof setTimeout> | null = null
  let reconcilingInFlight = false
  const lastStreamSeqBySession = new Map<string, number>()

  const selectedSession = computed<ZbaAgentSessionSummary | null>(() => {
    if (isDraftMode.value || !selectedSessionId.value) return null
    return sessions.value.find((s) => s.sessionId === selectedSessionId.value) ?? null
  })

  const visibleLiveRun = computed<LiveRunState | null>(() => {
    const activeLive = liveRun.value
    if (!activeLive || isDraftMode.value || activeLive.sessionId !== selectedSessionId.value) {
      return null
    }
    return activeLive
  })

  const isRunning = computed(() => Boolean(selectedSession.value?.activeRunId))
  const isArchived = computed(() => selectedSession.value?.status === 'archived')
  const transcriptBlocks = computed(() => {
    const activeLive = visibleLiveRun.value
    if (!activeLive) {
      return groupRolloutEntries(rolloutEntries.value)
    }
    if (activeLive.hasRunStart) {
      // 实时阶段保持 user_input 与其它历史条目渲染，对当前 runId 的中间/收口产物去重以免双气泡闪烁
      const filtered = rolloutEntries.value.filter(
        (entry) => entry.runId !== activeLive.runId || entry.kind === 'user_input'
      )
      return groupRolloutEntries(filtered)
    }

    // 环形溢出半途恢复时仅去重 liveRun 已覆盖的步骤/正文，保留前序已落盘工具与思考步骤
    const liveToolIds = new Set<string>()
    let hasLiveAssistant = false
    for (const step of activeLive.steps) {
      if (step.assistantText.length > 0 || step.assistantActive) hasLiveAssistant = true
      for (const tool of step.tools) {
        if (tool.toolCallId) liveToolIds.add(tool.toolCallId)
      }
    }
    const filtered = rolloutEntries.value.filter((entry) => {
      if (entry.runId !== activeLive.runId || entry.kind === 'user_input') return true
      if (entry.toolCallId && liveToolIds.has(entry.toolCallId)) return false
      if (hasLiveAssistant && entry.kind === 'assistant_message') return false
      return true
    })
    return groupRolloutEntries(filtered)
  })

  const sessionApprovals = computed(() => {
    const sid = selectedSession.value?.sessionId
    if (!sid) return []
    const childIds = new Set(subagents.value.map((sub) => sub.childSessionId))
    return pendingApprovals.value.filter((item) => isApprovalForSession(item, sid, childIds))
  })

  const hasDraft = computed(() => Boolean(
    composerText.value.trim()
    || draftConfig.title.trim()
    || draftConfig.cwd.trim()
    || draftConfig.modelProfileId.trim()
  ))

  const effectiveApprovalMode = computed<ZbaWorkspaceApprovalMode>(() => {
    if (isDraftMode.value || !selectedSessionId.value) {
      return draftConfig.approvalMode ?? workspaceDefaultApprovalMode.value
    }
    return selectedSession.value?.approvalMode === 'full_access' ? 'full_access' : 'tool_level'
  })

  function notifyError(err: unknown): void {
    options.onError?.(err)
  }

  function notifyNotice(msg: string): void {
    options.onNotice?.(msg)
  }

  function resetDraftConfig(): void {
    Object.assign(draftConfig, emptyDraftConfig())
  }

  function clearReconcileTimer(): void {
    if (reconcileTimer !== null) {
      clearTimeout(reconcileTimer)
      reconcileTimer = null
    }
  }

  function disconnectLiveStream(): void {
    clearReconcileTimer()
    const handle = activeStreamHandle
    activeStreamHandle = null
    activeStreamSessionId = null
    activeStreamClient = null
    activeStreamEpoch = null
    activeStreamReadyLatestSeq = null
    activeStreamReadyActiveRunId = null
    if (handle) {
      handle.close()
    }
    streamState.value = 'closed'
  }

  function clearSessionDetailState(): void {
    rolloutEntries.value = []
    nextBeforeSeq.value = null
    pendingInputs.value = []
    subagents.value = []
    attempts.value = []
    liveRun.value = null
    clearReconcileTimer()
  }

  function beginBusy(): number {
    const bSeq = ++busySeq
    busy.value = true
    return bSeq
  }

  function endBusy(bSeq: number): void {
    if (bSeq === busySeq) {
      busy.value = false
    }
  }

  function upsertSession(summary: ZbaAgentSessionSummary): void {
    const idx = sessions.value.findIndex((s) => s.sessionId === summary.sessionId)
    if (idx >= 0) {
      const next = [...sessions.value]
      next[idx] = summary
      sessions.value = next
    } else {
      sessions.value = [summary, ...sessions.value]
    }
  }

  function shouldManageApprovals(): boolean {
    return options.manageApprovals ? options.manageApprovals() : true
  }

  function clearSensitiveState(): void {
    disconnectLiveStream()
    lastStreamSeqBySession.clear()

    ++loadSeq
    ++contextEpoch
    ++mutationSeq
    ++busySeq
    ++searchSeq
    ++subagentSeq
    ++attemptSeq
    ++targetSeq
    ++approvalSeq

    busy.value = false
    sessions.value = []
    selectedSessionId.value = null
    includeArchived.value = false
    includeArchivedSubagents.value = false
    isDraftMode.value = false
    resetDraftConfig()
    composerText.value = ''
    composerKind.value = 'prompt'
    workspaceTotalBytes.value = 0
    softLimitWarning.value = false
    workspaceDefaultApprovalMode.value = 'tool_level'
    pendingApprovals.value = []
    executionTargets.value = [LOCAL_TARGET_OPTION]
    executionNodesEnabled.value = null

    searchState.query = ''
    searchState.searchedQuery = null
    searchState.hits = []
    searchState.searching = false

    clearSessionDetailState()
  }

  function buildCreateRequest(overrideTitle?: string): ZbaAgentSessionCreateRequest {
    const title = (overrideTitle ?? draftConfig.title).trim()
    const targetId = draftConfig.targetId.trim()
    const cwd = draftConfig.cwd.trim()
    const modelProfileId = draftConfig.modelProfileId.trim()
    const req: ZbaAgentSessionCreateRequest = {}
    if (title.length > 0) req.title = title
    if (targetId.length > 0) req.targetId = targetId
    if (cwd.length > 0) req.cwd = cwd
    if (modelProfileId.length > 0) req.modelProfileId = modelProfileId
    if (draftConfig.approvalMode !== null) req.approvalMode = draftConfig.approvalMode
    return req
  }

  async function loadSessionDetail(sessionId: string, client: ZbaClient, seq: number): Promise<void> {
    const baseSubSeq = subagentSeq
    const baseAttemptSeq = attemptSeq
    const attemptsPromise = typeof client.listAgentAttempts === 'function'
      ? client.listAgentAttempts(sessionId, 50).catch(() => null)
      : Promise.resolve(null)
    const [rolloutPage, inputResp, subResp, attemptsResp] = await Promise.all([
      client.readAgentRollout(sessionId, { limit: 50 }),
      client.listAgentInputs(sessionId),
      client.listAgentSubagents(sessionId, includeArchivedSubagents.value),
      attemptsPromise,
    ])
    if (
      seq !== loadSeq
      || client !== options.getClient()
      || !options.canWrite()
      || selectedSessionId.value !== sessionId
      || isDraftMode.value
    ) {
      return
    }
    rolloutEntries.value = rolloutPage.items
    nextBeforeSeq.value = rolloutPage.nextBeforeSeq ?? null
    pendingInputs.value = inputResp.items
    if (baseSubSeq === subagentSeq) {
      subagents.value = subResp.items
    }
    if (baseAttemptSeq === attemptSeq) {
      attempts.value = attemptsResp ? attemptsResp.items : []
    }
    convergeLiveRunWithPersistedState(sessionId)
  }

  function convergeLiveRunWithPersistedState(sessionId: string): void {
    const currentLive = liveRun.value
    if (!currentLive || currentLive.sessionId !== sessionId) return

    const session = sessions.value.find((s) => s.sessionId === sessionId)
    if (!session || session.activeRunId === currentLive.runId) return

    const persisted = rolloutEntries.value.some(
      (entry) => entry.runId === currentLive.runId && entry.kind !== 'user_input'
    )
    if (persisted || session.activeRunId !== null) {
      liveRun.value = null
      clearReconcileTimer()
      return
    }

    if (currentLive.status === 'running') {
      if (streamState.value === 'closed') {
        liveRun.value = null
        clearReconcileTimer()
        return
      }
      if (!reconcilingInFlight && reconcileTimer === null) {
        const expectedEpoch = contextEpoch
        reconcileTimer = setTimeout(() => {
          reconcileTimer = null
          void reconcileTerminalRun(sessionId, currentLive.runId, expectedEpoch, 1)
        }, 250)
      }
    }
  }

  async function loadExecutionTargets(throwOnError = false): Promise<void> {
    const client = options.getClient()
    if (typeof client.listExecutionNodes !== 'function') {
      executionTargets.value = [LOCAL_TARGET_OPTION]
      return
    }
    const seq = ++targetSeq
    try {
      const resp = await client.listExecutionNodes()
      if (seq !== targetSeq || client !== options.getClient()) return
      executionNodesEnabled.value = resp.enabled
      const remoteOptions: ExecutionTargetOption[] = resp.items.map((node) => ({
        targetId: node.targetId,
        nodeId: node.nodeId,
        label: `${node.nodeId} (${node.os}/${node.arch})`,
        kind: 'remote',
        connected: node.connected,
        apiEnabled: node.apiEnabled,
        os: node.os,
        arch: node.arch,
        activeGrants: node.activeGrants,
      }))
      executionTargets.value = [LOCAL_TARGET_OPTION, ...remoteOptions]
    } catch (err) {
      if (seq !== targetSeq || client !== options.getClient()) return
      if (throwOnError) throw err
      notifyError(err)
    }
  }

  async function loadApprovals(throwOnError = false): Promise<void> {
    if (!options.canWrite()) return
    const client = options.getClient()
    if (typeof client.listApprovals !== 'function') return
    const seq = ++approvalSeq
    try {
      const list = await client.listApprovals()
      if (seq !== approvalSeq || client !== options.getClient() || !options.canWrite()) return
      pendingApprovals.value = list
    } catch (err) {
      if (seq !== approvalSeq || client !== options.getClient() || !options.canWrite()) return
      if (throwOnError) throw err
      notifyError(err)
    }
  }

  function syncApprovals(items: readonly ZbaApprovalSummary[]): void {
    if (!options.canWrite()) {
      pendingApprovals.value = []
      return
    }
    pendingApprovals.value = [...items]
  }

  async function refresh(throwOnError = false): Promise<void> {
    const client = options.getClient()
    if (!options.canWrite() || !hasAgentClientSupport(client)) return
    const seq = ++loadSeq
    try {
      const page = await client.listAgentSessions({
        scopeKind: 'workspace_owner',
        scopeKey: 'workspace:owner',
        includeArchived: includeArchived.value,
        limit: 50,
      })
      if (seq !== loadSeq || client !== options.getClient() || !options.canWrite()) return
      sessions.value = page.items
      workspaceTotalBytes.value = page.workspaceTotalBytes
      softLimitWarning.value = page.softLimitWarning
      workspaceDefaultApprovalMode.value = page.defaultApprovalMode === 'full_access'
        ? 'full_access'
        : 'tool_level'

      if (isDraftMode.value) {
        return
      }

      const prevSessionId = selectedSessionId.value
      const currentStillExists = prevSessionId
        && page.items.some((s) => s.sessionId === prevSessionId)
      if (!currentStillExists) {
        const preferred = page.items.find((s) => s.isCurrent) ?? page.items[0] ?? null
        const nextSessionId = preferred?.sessionId ?? null
        if (nextSessionId !== prevSessionId) {
          disconnectLiveStream()
          clearSessionDetailState()
          ++contextEpoch
        }
        selectedSessionId.value = nextSessionId
      }

      if (selectedSessionId.value) {
        await loadSessionDetail(selectedSessionId.value, client, seq)
      } else {
        clearSessionDetailState()
      }
    } catch (err) {
      if (seq !== loadSeq || client !== options.getClient() || !options.canWrite()) return
      if (throwOnError) throw err
      notifyError(err)
    }
  }

  function enterDraftSession(): void {
    disconnectLiveStream()
    ++loadSeq
    ++contextEpoch
    ++subagentSeq
    ++attemptSeq
    ++mutationSeq
    isDraftMode.value = true
    selectedSessionId.value = null
    draftConfig.approvalMode = null
    composerKind.value = 'prompt'
    clearSessionDetailState()
  }

  async function selectSession(sessionId: string): Promise<void> {
    const client = options.getClient()
    if (!options.canWrite() || !hasAgentClientSupport(client) || !sessionId) return
    const isSameActiveSession = !isDraftMode.value && selectedSessionId.value === sessionId
    if (isSameActiveSession) {
      // Repeat-selecting the active session preserves in-flight liveRun, contextEpoch, and a healthy SSE subscription.
      if (
        !activeStreamHandle
        || activeStreamHandle.closed
        || activeStreamSessionId !== sessionId
        || activeStreamClient !== client
        || activeStreamEpoch !== contextEpoch
      ) {
        connectLiveStream(sessionId)
      }
      const seq = ++loadSeq
      try {
        await loadSessionDetail(sessionId, client, seq)
      } catch (err) {
        if (
          seq === loadSeq
          && client === options.getClient()
          && options.canWrite()
          && selectedSessionId.value === sessionId
          && !isDraftMode.value
        ) {
          notifyError(err)
        }
      }
      return
    }

    disconnectLiveStream()
    isDraftMode.value = false
    selectedSessionId.value = sessionId
    clearSessionDetailState()
    const seq = ++loadSeq
    ++contextEpoch
    ++subagentSeq
    ++attemptSeq
    ++mutationSeq
    try {
      await loadSessionDetail(sessionId, client, seq)
    } catch (err) {
      if (
        seq === loadSeq
        && client === options.getClient()
        && options.canWrite()
        && selectedSessionId.value === sessionId
        && !isDraftMode.value
      ) {
        notifyError(err)
      }
    }
  }

  async function createSession(overrideTitle?: string): Promise<ZbaAgentSessionSummary | null> {
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !hasAgentClientSupport(client)) return null
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      const req = buildCreateRequest(overrideTitle)
      const created = await client.createAgentSession(req)
      if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) {
        return null
      }
      // 作废更早的后台 refresh，避免旧会话列表覆盖刚创建的会话选择。
      ++loadSeq
      upsertSession(created)
      isDraftMode.value = false
      resetDraftConfig()
      selectedSessionId.value = created.sessionId
      clearSessionDetailState()
      await refresh()
      notifyNotice(`已新建会话 ${created.title}`)
      return created
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) notifyError(err)
      return null
    } finally {
      endBusy(bSeq)
    }
  }

  async function submitInput(overrideText?: string): Promise<boolean> {
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !hasAgentClientSupport(client)) return false
    const text = (overrideText ?? composerText.value).trim()
    if (!text) return false

    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      if (isDraftMode.value || !selectedSessionId.value) {
        const autoTitle = draftConfig.title.trim() || deriveSessionTitleFromText(text)
        const created = await client.createAgentSession(buildCreateRequest(autoTitle))
        if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) {
          return false
        }
        ++loadSeq
        upsertSession(created)
        isDraftMode.value = false
        resetDraftConfig()
        selectedSessionId.value = created.sessionId
        clearSessionDetailState()

        await client.promptAgentSession(created.sessionId, text)
        if (
          mSeq !== mutationSeq
          || client !== options.getClient()
          || !options.canWrite()
          || selectedSessionId.value !== created.sessionId
        ) {
          return false
        }
        composerText.value = ''
        await refresh()
        return true
      }

      const sessionId = selectedSessionId.value
      if (composerKind.value === 'prompt') {
        await client.promptAgentSession(sessionId, text)
      } else {
        await client.enqueueAgentInput(sessionId, { kind: composerKind.value, text })
      }
      if (
        mSeq !== mutationSeq
        || client !== options.getClient()
        || !options.canWrite()
        || selectedSessionId.value !== sessionId
      ) {
        return false
      }
      composerText.value = ''
      await refresh()
      return true
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) {
        notifyError(err)
      }
      return false
    } finally {
      endBusy(bSeq)
    }
  }

  async function mutatePendingInputs(
    run: (client: ZbaClient, sessionId: string) => Promise<{ items: ZbaAgentInputView[] }>
  ): Promise<void> {
    const sessionId = selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !sessionId || isDraftMode.value) return
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      const resp = await run(client, sessionId)
      if (
        mSeq !== mutationSeq
        || client !== options.getClient()
        || !options.canWrite()
        || selectedSessionId.value !== sessionId
      ) {
        return
      }
      pendingInputs.value = resp.items
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite() && selectedSessionId.value === sessionId) {
        notifyError(err)
      }
    } finally {
      endBusy(bSeq)
    }
  }

  function editQueueItem(inputId: string, text: string): Promise<void> {
    return mutatePendingInputs((client, sessionId) => client.updateAgentInput(sessionId, inputId, { text }))
  }

  function promoteQueueItem(inputId: string): Promise<void> {
    return mutatePendingInputs((client, sessionId) => client.updateAgentInput(sessionId, inputId, { promoteToSteer: true }))
  }

  function reorderQueue(orderedIds: string[]): Promise<void> {
    return mutatePendingInputs((client, sessionId) => client.reorderAgentInputs(sessionId, orderedIds))
  }

  function deleteQueueItem(inputId: string): Promise<void> {
    return mutatePendingInputs((client, sessionId) => client.deleteAgentInput(sessionId, inputId))
  }

  async function runAction(
    action: 'continue' | 'stop' | 'compact' | 'fork' | 'archive' | 'restore',
    targetSessionId?: string
  ): Promise<void> {
    const sessionId = targetSessionId ?? selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !sessionId) return
    const targetTitle = sessions.value.find((s) => s.sessionId === sessionId)?.title
    const isCurrentTarget = sessionId === selectedSessionId.value
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      if (action === 'continue') {
        await client.continueAgentSession(sessionId)
      } else if (action === 'stop') {
        await client.stopAgentSession(sessionId, 'stopped_by_user')
        if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) return
        notifyNotice('已请求停止当前运行。')
      } else if (action === 'compact') {
        await client.compactAgentSession(sessionId)
        if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) return
        notifyNotice('已完成上下文压缩摘要。')
      } else if (action === 'fork') {
        const forked = await client.forkAgentSession(sessionId, {})
        if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) return
        ++loadSeq
        upsertSession(forked)
        isDraftMode.value = false
        selectedSessionId.value = forked.sessionId
        clearSessionDetailState()
        notifyNotice(`已创建独立分叉会话 ${forked.title}`)
      } else if (action === 'archive') {
        await client.archiveAgentSession(sessionId)
        if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) return
        notifyNotice(
          isCurrentTarget
            ? '已归档当前会话。'
            : (targetTitle ? `已归档会话 ${targetTitle}。` : '已归档所选会话。')
        )
      } else if (action === 'restore') {
        await client.restoreAgentSession(sessionId)
        if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) return
        notifyNotice('已恢复归档会话。')
      }
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) {
        await refresh()
      }
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) {
        notifyError(err)
      }
    } finally {
      endBusy(bSeq)
    }
  }

  async function controlSubagent(
    childId: string,
    action: ZbaSubagentAction,
    text?: string
  ): Promise<void> {
    const sessionId = selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !sessionId || isDraftMode.value) return
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      await client.controlAgentSubagent(sessionId, childId, { action, text })
      if (
        mSeq !== mutationSeq
        || client !== options.getClient()
        || !options.canWrite()
        || selectedSessionId.value !== sessionId
      ) {
        return
      }
      await refresh()
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite() && selectedSessionId.value === sessionId) {
        notifyError(err)
      }
    } finally {
      endBusy(bSeq)
    }
  }

  async function refreshSubagents(): Promise<void> {
    const sessionId = selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || !sessionId || isDraftMode.value || !hasAgentClientSupport(client)) return
    const epoch = contextEpoch
    const seq = ++subagentSeq
    try {
      const resp = await client.listAgentSubagents(sessionId, includeArchivedSubagents.value)
      if (
        seq !== subagentSeq
        || epoch !== contextEpoch
        || client !== options.getClient()
        || !options.canWrite()
        || selectedSessionId.value !== sessionId
        || isDraftMode.value
      ) {
        return
      }
      subagents.value = resp.items
    } catch (err) {
      if (seq === subagentSeq && epoch === contextEpoch && client === options.getClient() && options.canWrite()) {
        notifyError(err)
      }
    }
  }

  async function loadAttempts(limit = 50): Promise<void> {
    const sessionId = selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || !sessionId || isDraftMode.value || typeof client.listAgentAttempts !== 'function') return
    const epoch = contextEpoch
    const seq = ++attemptSeq
    try {
      const resp = await client.listAgentAttempts(sessionId, limit)
      if (
        seq !== attemptSeq
        || epoch !== contextEpoch
        || client !== options.getClient()
        || !options.canWrite()
        || selectedSessionId.value !== sessionId
        || isDraftMode.value
      ) {
        return
      }
      attempts.value = resp.items
    } catch (err) {
      if (seq === attemptSeq && epoch === contextEpoch && client === options.getClient() && options.canWrite() && selectedSessionId.value === sessionId) {
        notifyError(err)
      }
    }
  }

  async function decideApproval(approvalId: string, approve: boolean): Promise<boolean> {
    const client = options.getClient()
    if (!options.canWrite() || busy.value || typeof client.decideApproval !== 'function') return false
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      const result = await client.decideApproval(approvalId, approve)
      if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) return false
      if (result.ok) {
        pendingApprovals.value = pendingApprovals.value.filter((item) => item.id !== approvalId)
        notifyNotice(approve ? '已批准该工具调用请求。' : '已拒绝该工具调用请求。')
      }
      if (shouldManageApprovals()) {
        await loadApprovals()
      }
      if (!isDraftMode.value && selectedSessionId.value) {
        await refresh()
      }
      return result.ok
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) {
        notifyError(err)
      }
      return false
    } finally {
      endBusy(bSeq)
    }
  }

  async function searchRollout(queryOverride?: string): Promise<void> {
    if (queryOverride !== undefined) searchState.query = queryOverride
    const q = searchState.query.trim()
    const client = options.getClient()
    if (!options.canWrite() || searchState.searching || !q || !hasAgentClientSupport(client)) return
    const seq = ++searchSeq
    searchState.searching = true
    try {
      const resp = await client.searchAgentSessions({
        query: q,
        scopeKind: 'workspace_owner',
        limit: 50,
      })
      if (seq !== searchSeq || client !== options.getClient() || !options.canWrite()) return
      searchState.hits = resp.hits
      searchState.searchedQuery = resp.query
    } catch (err) {
      if (seq === searchSeq && client === options.getClient() && options.canWrite()) {
        notifyError(err)
      }
    } finally {
      if (seq === searchSeq) {
        searchState.searching = false
      }
    }
  }

  function clearSearch(): void {
    ++searchSeq
    searchState.query = ''
    searchState.searchedQuery = null
    searchState.hits = []
    searchState.searching = false
  }

  async function loadOlder(): Promise<void> {
    const sessionId = selectedSessionId.value
    const cursor = nextBeforeSeq.value
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !sessionId || !cursor || isDraftMode.value || !hasAgentClientSupport(client)) {
      return
    }
    const seq = ++loadSeq
    const bSeq = beginBusy()
    try {
      const older = await client.readAgentRollout(sessionId, { beforeSeq: cursor, limit: 50 })
      if (
        seq !== loadSeq
        || client !== options.getClient()
        || !options.canWrite()
        || selectedSessionId.value !== sessionId
        || isDraftMode.value
      ) {
        return
      }
      const existingSeqs = new Set(rolloutEntries.value.map((e) => e.seq))
      const merged = [...older.items.filter((e) => !existingSeqs.has(e.seq)), ...rolloutEntries.value]
        .sort((a, b) => a.seq - b.seq)
      rolloutEntries.value = merged
      nextBeforeSeq.value = older.nextBeforeSeq ?? null
    } catch (err) {
      if (seq === loadSeq && client === options.getClient() && options.canWrite() && selectedSessionId.value === sessionId) {
        notifyError(err)
      }
    } finally {
      endBusy(bSeq)
    }
  }

  function setIncludeArchived(value: boolean): void {
    includeArchived.value = value
  }

  function setIncludeArchivedSubagents(value: boolean): void {
    includeArchivedSubagents.value = value
  }

  async function setSessionApprovalMode(
    mode: ZbaWorkspaceApprovalMode,
    targetSessionId?: string
  ): Promise<boolean> {
    const sessionId = targetSessionId ?? selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || busy.value || !sessionId || typeof client.updateAgentSessionApprovalMode !== 'function') {
      return false
    }
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      const updated = await client.updateAgentSessionApprovalMode(sessionId, mode)
      if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) {
        return false
      }
      upsertSession(updated)
      notifyNotice(
        mode === 'full_access'
          ? '已开启完全权限免审批模式，后续新工具将自动放行并记录审计。'
          : '已切回审批受控模式。'
      )
      await refresh()
      return true
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) {
        notifyError(err)
      }
      return false
    } finally {
      endBusy(bSeq)
    }
  }

  async function updateSelectedSessionTarget(targetId: string, cwd: string): Promise<boolean> {
    const normalizedTarget = targetId.trim() || LOCAL_TARGET_OPTION.targetId
    const normalizedCwd = cwd.trim()
    if (isDraftMode.value || !selectedSessionId.value) {
      draftConfig.targetId = normalizedTarget
      draftConfig.cwd = normalizedCwd
      return true
    }
    if (isRunning.value) {
      notifyNotice('会话运行中禁止切换节点/目录以防执行漂移')
      return false
    }
    const sessionId = selectedSessionId.value
    const client = options.getClient()
    if (!options.canWrite() || busy.value || typeof client.updateAgentSessionTarget !== 'function') {
      return false
    }
    const mSeq = ++mutationSeq
    const bSeq = beginBusy()
    try {
      const updated = await client.updateAgentSessionTarget(sessionId, {
        targetId: normalizedTarget,
        cwd: normalizedCwd,
      })
      if (mSeq !== mutationSeq || client !== options.getClient() || !options.canWrite()) {
        return false
      }
      upsertSession(updated)
      notifyNotice(`已切换会话执行环境至 ${updated.targetId}${updated.cwd ? ` (${updated.cwd})` : ''}`)
      await refresh()
      return true
    } catch (err) {
      if (mSeq === mutationSeq && client === options.getClient() && options.canWrite()) {
        if (err instanceof ZbaRequestError && err.code === 'session_busy') {
          notifyError(new ZbaRequestError(409, 'session_busy', '会话运行中禁止切换节点/目录以防执行漂移', 'target_lock'))
          void refresh()
        } else {
          notifyError(err)
        }
      }
      return false
    } finally {
      endBusy(bSeq)
    }
  }

  async function reconcileTerminalRun(sessionId: string, runId: string, epoch: number, attempt = 0): Promise<void> {
    if (
      epoch !== contextEpoch
      || !options.canWrite()
      || selectedSessionId.value !== sessionId
      || isDraftMode.value
    ) {
      return
    }
    let synced = false
    reconcilingInFlight = true
    try {
      await refresh(true)
      synced = true
    } catch {
      synced = false
    } finally {
      reconcilingInFlight = false
    }
    if (
      epoch !== contextEpoch
      || !options.canWrite()
      || selectedSessionId.value !== sessionId
      || isDraftMode.value
    ) {
      return
    }
    const persisted = synced && rolloutEntries.value.some(
      (entry) => entry.runId === runId && entry.kind !== 'user_input'
    )
    const stillActiveRun = selectedSession.value?.activeRunId === runId
    if (persisted || (synced && ((!stillActiveRun && attempt >= 1) || attempt >= 3))) {
      if (liveRun.value?.runId === runId && liveRun.value.sessionId === sessionId) {
        liveRun.value = null
      }
      return
    }
    if (!synced && attempt >= 4) {
      // Preserve terminal liveRun output instead of blanking out when loadSessionDetail fails repeatedly.
      return
    }
    const delayMs = synced ? 250 : ([500, 1000, 2000, 4000][Math.min(attempt, 3)] ?? 4000)
    clearReconcileTimer()
    reconcileTimer = setTimeout(() => {
      reconcileTimer = null
      void reconcileTerminalRun(sessionId, runId, epoch, attempt + 1)
    }, delayMs)
  }

  function isHistoricalReplayFrame(frame: ZbaAgentStreamFrame): boolean {
    // Always admit frames belonging to the current in-memory run so reconnect tail/terminal events converge even when activeRunId has already cleared or moved on.
    if (liveRun.value?.sessionId === frame.sessionId && liveRun.value.runId === frame.runId) {
      return false
    }
    if (activeStreamReadyLatestSeq !== null) {
      if (frame.seq > activeStreamReadyLatestSeq) return false
      return !activeStreamReadyActiveRunId || frame.runId !== activeStreamReadyActiveRunId
    }
    if (selectedSession.value?.activeRunId === frame.runId) {
      return false
    }
    return rolloutEntries.value.some((entry) => entry.runId === frame.runId && entry.kind !== 'user_input')
  }

  function handleStreamFrame(frame: ZbaAgentStreamFrame, expectedEpoch: number): void {
    if (
      expectedEpoch !== contextEpoch
      || !options.canWrite()
      || isDraftMode.value
      || selectedSessionId.value !== frame.sessionId
    ) {
      return
    }
    lastStreamSeqBySession.set(frame.sessionId, frame.seq)
    if (isHistoricalReplayFrame(frame)) {
      return
    }
    liveRun.value = applyStreamFrame(liveRun.value, frame)

    if (frame.kind === 'run_started') {
      const targetSession = sessions.value.find((s) => s.sessionId === frame.sessionId)
      if (targetSession && !targetSession.activeRunId) {
        upsertSession({
          ...targetSession,
          activeRunId: frame.runId,
        })
      }
    } else if (frame.kind === 'approval_waiting') {
      if (shouldManageApprovals()) {
        void loadApprovals()
      }
      options.onApprovalWaiting?.()
    } else if (
      frame.kind === 'run_completed'
      || frame.kind === 'run_failed'
      || frame.kind === 'run_cancelled'
    ) {
      void reconcileTerminalRun(frame.sessionId, frame.runId, expectedEpoch)
    }
  }

  function connectLiveStream(sessionIdOverride?: string): void {
    const client = options.getClient()
    const sessionId = sessionIdOverride ?? selectedSessionId.value
    const enabled = options.streamEnabled ? options.streamEnabled() : true
    if (
      !enabled
      || !options.canWrite()
      || isDraftMode.value
      || !sessionId
      || typeof client.openAgentSessionStreamResponse !== 'function'
    ) {
      disconnectLiveStream()
      return
    }
    if (
      activeStreamHandle
      && activeStreamSessionId === sessionId
      && activeStreamClient === client
      && activeStreamEpoch === contextEpoch
      && !activeStreamHandle.closed
    ) {
      return
    }
    disconnectLiveStream()
    const streamEpoch = contextEpoch
    const afterSeq = liveRun.value?.sessionId === sessionId
      ? Math.max(liveRun.value.lastSeq, lastStreamSeqBySession.get(sessionId) ?? 0)
      : 0
    activeStreamSessionId = sessionId
    activeStreamClient = client
    activeStreamEpoch = streamEpoch
    activeStreamHandle = connectAgentSessionStream({
      client,
      sessionId,
      afterSeq,
      onReady: (meta) => {
        if (streamEpoch !== contextEpoch || activeStreamSessionId !== sessionId) return
        activeStreamReadyLatestSeq = meta.latestSeq
        activeStreamReadyActiveRunId = meta.activeRunId
        if (
          liveRun.value?.sessionId === sessionId
          && liveRun.value.status === 'running'
          && meta.activeRunId !== liveRun.value.runId
          && meta.latestSeq !== null
          && meta.latestSeq <= liveRun.value.lastSeq
        ) {
          void refresh()
        }
      },
      onResync: (reason) => {
        if (streamEpoch !== contextEpoch || activeStreamSessionId !== sessionId) return
        if (reason === 'seq_reset') {
          lastStreamSeqBySession.delete(sessionId)
        }
        if (liveRun.value?.sessionId === sessionId) {
          void refresh()
        }
      },
      onStateChange: (state) => {
        if (streamEpoch === contextEpoch && activeStreamSessionId === sessionId) {
          streamState.value = state
        }
      },
      onFrame: (frame) => handleStreamFrame(frame, streamEpoch),
      onAuthError: (status, code) => {
        if (streamEpoch !== contextEpoch) return
        disconnectLiveStream()
        notifyError(new ZbaRequestError(status, code, status === 401 ? '会话令牌已失效。' : '需要管理员权限。'))
      },
      onFatalError: () => {
        if (streamEpoch !== contextEpoch) return
        const hadLiveRun = liveRun.value?.sessionId === sessionId
        disconnectLiveStream()
        if (hadLiveRun) {
          void refresh()
        }
      },
    })
  }

  function connectEvents(clientOverride?: ZbaClient): () => void {
    const client = clientOverride ?? options.getClient()
    if (typeof client.listEvents !== 'function') {
      return () => {}
    }
    const acquire = options.acquireEvents ?? acquireScheduler
    const lease = acquire(client)
    const offs: Array<() => void> = []

    if (hasAgentClientSupport(client)) {
      offs.push(lease.scheduler.subscribe({
        name: 'agent-sessions',
        matches: (event: ZbaEvent) => event.type.startsWith('agent.'),
        reload: async () => {
          if (!options.canWrite()) return
          await refresh(true)
        },
      }))
    }

    if (typeof client.listExecutionNodes === 'function') {
      offs.push(lease.scheduler.subscribe({
        name: 'execution-nodes',
        matches: (event: ZbaEvent) => event.type.startsWith('execution.node.'),
        reload: async () => {
          await loadExecutionTargets(true)
        },
      }))
    }

    if (typeof client.listApprovals === 'function' && shouldManageApprovals()) {
      offs.push(lease.scheduler.subscribe({
        name: 'agent-approvals',
        matches: (event: ZbaEvent) =>
          event.type === 'agent.tool.approval.waiting' || event.type === 'approval.decided',
        reload: async () => {
          if (!options.canWrite()) return
          await loadApprovals(true)
        },
      }))
    }

    let disconnected = false
    const disconnect = (): void => {
      if (disconnected) return
      disconnected = true
      for (const off of offs) off()
      lease.release()
    }

    if (getCurrentScope()) {
      onScopeDispose(() => {
        disconnect()
        disconnectLiveStream()
      })
    }
    return disconnect
  }

  if (getCurrentScope()) {
    onScopeDispose(disconnectLiveStream)
  }

  return {
    // State
    sessions: readonly(sessions),
    selectedSessionId: readonly(selectedSessionId),
    selectedSession,
    includeArchived: readonly(includeArchived),
    draftConfig,
    isDraftMode: readonly(isDraftMode),
    composerText,
    composerKind,
    rolloutEntries: readonly(rolloutEntries),
    nextBeforeSeq: readonly(nextBeforeSeq),
    transcriptBlocks,
    pendingInputs: readonly(pendingInputs),
    subagents: readonly(subagents),
    includeArchivedSubagents: readonly(includeArchivedSubagents),
    attempts: readonly(attempts),
    executionNodesEnabled: readonly(executionNodesEnabled),
    executionTargets: readonly(executionTargets),
    pendingApprovals: readonly(pendingApprovals),
    sessionApprovals,
    workspaceTotalBytes: readonly(workspaceTotalBytes),
    softLimitWarning: readonly(softLimitWarning),
    workspaceDefaultApprovalMode: readonly(workspaceDefaultApprovalMode),
    effectiveApprovalMode,
    isRunning,
    isArchived,
    busy: readonly(busy),
    liveRun: visibleLiveRun,
    streamState: readonly(streamState),
    searchState,
    hasDraft,
    // Actions
    enterDraftSession,
    selectSession,
    createSession,
    submitInput,
    runAction,
    editQueueItem,
    promoteQueueItem,
    reorderQueue,
    deleteQueueItem,
    controlSubagent,
    refreshSubagents,
    decideApproval,
    setSessionApprovalMode,
    updateSelectedSessionTarget,
    loadAttempts,
    loadExecutionTargets,
    loadApprovals,
    syncApprovals,
    setIncludeArchived,
    setIncludeArchivedSubagents,
    searchRollout,
    clearSearch,
    loadOlder,
    refresh,
    clearSensitiveState,
    connectEvents,
    connectLiveStream,
    disconnectLiveStream,
  }
}
