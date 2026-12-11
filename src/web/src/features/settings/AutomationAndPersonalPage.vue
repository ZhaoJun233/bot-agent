<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type {
  ZbaClient,
  ZbaEvent,
  ZbaPersonalTodoView,
  ZbaScheduledJobRunView,
  ZbaScheduledJobView,
  ZbaWorkspaceIdentityResponse,
  ZbaWorkspaceMessageView,
} from '../../api/zba'
import { errorName } from '../../shared/friendly'
import { newNonce } from '../../shared/nonce'
import { acquireScheduler, type SyncSubscriber } from '../../shared/sync/event-scheduler'
import PageHeader from '../../shared/ui/PageHeader.vue'
import { toUiError, type UiError } from '../../shared/ui/ui-error'
import WakeEndpointsSection from './WakeEndpointsSection.vue'

type PersonalTab = 'todos' | 'automation' | 'identity-chat'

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
  'auth-expired': [err: UiError]
  busy: [value: boolean]
}>()

const activeTab = ref<PersonalTab>('automation')

const loading = ref(false)
const sending = ref(false)
const mutating = ref(false)
const confirmClear = ref(false)
const confirmEnableIdentity = ref(false)
const serverIdentityEnabled = ref(false)
const error = ref<UiError | null>(null)
const notice = ref<string | null>(null)

const messages = ref<ZbaWorkspaceMessageView[]>([])
const lastSequence = ref(0)
const draftText = ref('')
const draftMode = ref<'chat' | 'task'>('chat')
const attachmentName = ref<string | null>(null)
const attachmentBase64 = ref<string | null>(null)
const pendingSendKey = ref<string | null>(null)
const fileInputEl = ref<HTMLInputElement | null>(null)

const todos = ref<ZbaPersonalTodoView[]>([])
const todosRevision = ref(0)
const newTodoTitle = ref('')
const newTodoDue = ref('')

const jobs = ref<ZbaScheduledJobView[]>([])
const jobsRevision = ref(0)
const runs = ref<ZbaScheduledJobRunView[]>([])
const showRuns = ref(false)
const newSchedScope = ref('workspace:owner')
const newSchedKind = ref<'once_reminder' | 'cron_text'>('once_reminder')
const newSchedWhen = ref('')
const newSchedText = ref('')

const identity = ref<ZbaWorkspaceIdentityResponse>({
  enabled: false,
  shareTodos: false,
  shareKnowledge: false,
  sharePreferences: false,
  links: [],
  workspaceCanonicalPersonId: null,
})

const wakeSectionRef = ref<InstanceType<typeof WakeEndpointsSection> | null>(null)

const canWrite = computed(() => props.mode === 'admin' && props.writesEnabled)
const defaultTimezone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'Asia/Shanghai'

const linkedPersonIds = computed(() => {
  const counts = new Map<string, number>()
  for (const link of identity.value.links) {
    counts.set(link.canonicalPersonId, (counts.get(link.canonicalPersonId) ?? 0) + 1)
  }
  return [...counts.entries()].filter(([, c]) => c >= 2).map(([id]) => id)
})

function todoStatusLabel(status: string): string {
  return status === 'done' ? '已完成 (done)' : status === 'open' ? '进行中' : status
}

function jobKindLabel(kind: string): string {
  return kind === 'once_reminder' ? '一次性提醒' : kind === 'cron_text' ? '周期 Cron' : kind
}

function msgModeLabel(mode: string): string {
  return mode === 'task' ? '后台任务' : mode === 'chat' ? '快速对话' : mode
}

function runStatusLabel(status: string): string {
  const normalized = status.toLowerCase()
  if (normalized === 'delivered' || normalized === 'sent' || normalized === 'ok') return '已投递'
  if (normalized === 'skipped') return '已跳过'
  if (normalized === 'failed' || normalized === 'error') return '失败'
  return status
}

let schedulerHandle: ReturnType<typeof acquireScheduler> | null = null
let unsubSync: (() => void) | null = null
let pendingReload = false
let unmounted = false
let loadSeq = 0
let savedIdentitySnapshot: ZbaWorkspaceIdentityResponse = {
  enabled: false,
  shareTodos: false,
  shareKnowledge: false,
  sharePreferences: false,
  links: [],
  workspaceCanonicalPersonId: null,
}

function isIdentityDirty(): boolean {
  return confirmEnableIdentity.value
    || identity.value.enabled !== savedIdentitySnapshot.enabled
    || identity.value.shareTodos !== savedIdentitySnapshot.shareTodos
    || identity.value.shareKnowledge !== savedIdentitySnapshot.shareKnowledge
    || identity.value.sharePreferences !== savedIdentitySnapshot.sharePreferences
    || (identity.value.workspaceCanonicalPersonId ?? null) !== (savedIdentitySnapshot.workspaceCanonicalPersonId ?? null)
}

const draftCount = computed(() => {
  let count = 0
  if (draftText.value.trim() || attachmentBase64.value) count += 1
  if (newTodoTitle.value.trim() || newTodoDue.value.trim()) count += 1
  if (newSchedText.value.trim() || newSchedWhen.value.trim()) count += 1
  if (isIdentityDirty()) count += 1
  count += wakeSectionRef.value?.draftCount ?? 0
  return count
})

function handleError(err: unknown): void {
  const ui = toUiError(err)
  const resolved = errorName(ui.code)
  error.value = resolved ? { ...ui, message: resolved } : ui
  if (ui.status === 401 || (ui.status === 403 && ui.code === 'forbidden')) {
    emit('auth-expired', ui)
  }
}

function clearSensitiveState(): void {
  messages.value = []
  lastSequence.value = 0
  todos.value = []
  todosRevision.value = 0
  jobs.value = []
  jobsRevision.value = 0
  runs.value = []
  showRuns.value = false
  draftText.value = ''
  newTodoTitle.value = ''
  newTodoDue.value = ''
  newSchedScope.value = 'workspace:owner'
  newSchedKind.value = 'once_reminder'
  newSchedWhen.value = ''
  newSchedText.value = ''
  attachmentName.value = null
  attachmentBase64.value = null
  pendingSendKey.value = null
  confirmClear.value = false
  confirmEnableIdentity.value = false
  wakeSectionRef.value?.clearSensitiveState()
  identity.value = {
    ...savedIdentitySnapshot,
    links: identity.value.links,
  }
  if (fileInputEl.value) fileInputEl.value.value = ''
}

function parseFutureUnix(raw: string): { ok: true; unix: number } | { ok: false; code: string; message: string } {
  const trimmed = raw.trim()
  const normalized = /^\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}(:\d{2})?$/.test(trimmed)
    ? trimmed.replace(/\s+/, 'T')
    : trimmed
  const ms = Date.parse(normalized)
  if (Number.isNaN(ms)) {
    return {
      ok: false,
      code: 'scheduler_time_invalid',
      message: '时间格式无效，请使用 YYYY-MM-DD HH:mm 或 ISO-8601 格式。',
    }
  }
  const unix = Math.floor(ms / 1000)
  if (unix <= Math.floor(Date.now() / 1000)) {
    return {
      ok: false,
      code: 'scheduler_fire_time_in_past',
      message: '触发或截止时间必须晚于当前时间。',
    }
  }
  return { ok: true, unix }
}

function isFiveFieldCron(raw: string): boolean {
  return raw.trim().split(/\s+/).filter(Boolean).length === 5
}

async function loadAll(throwOnError = false): Promise<void> {
  pendingReload = true
  if (loading.value) return
  loading.value = true
  emit('busy', true)
  try {
    while (pendingReload) {
      pendingReload = false
      error.value = null
      const currentSeq = ++loadSeq
      const activeClient = props.client
      const writableAtStart = canWrite.value
      try {
        const [schedSnap, idSnap, todoSnap, ws] = await Promise.all([
          activeClient.listScheduledJobs(),
          activeClient.readWorkspaceIdentity(),
          writableAtStart ? activeClient.listPersonalTodos() : Promise.resolve(null),
          writableAtStart ? activeClient.readWorkspaceMessages() : Promise.resolve(null),
        ])
        if (unmounted || activeClient !== props.client || currentSeq !== loadSeq) continue
        jobs.value = schedSnap.jobs
        jobsRevision.value = schedSnap.revision
        const keepIdentityDraft = canWrite.value && isIdentityDirty()
        savedIdentitySnapshot = idSnap
        serverIdentityEnabled.value = idSnap.enabled
        identity.value = keepIdentityDraft
          ? { ...identity.value, links: [...idSnap.links] }
          : { ...idSnap, links: [...idSnap.links] }

        if (canWrite.value && writableAtStart && todoSnap) {
          todos.value = todoSnap.items
          todosRevision.value = todoSnap.revision
        } else {
          todos.value = []
          todosRevision.value = 0
        }

        if (canWrite.value && writableAtStart && ws) {
          messages.value = ws.messages
          lastSequence.value = ws.lastSequence
        } else {
          messages.value = []
          lastSequence.value = 0
        }
      } catch (err) {
        if (unmounted || activeClient !== props.client) continue
        handleError(err)
        if (throwOnError) throw err
      }
    }
  } finally {
    loading.value = false
    emit('busy', false)
  }
}

async function reload(): Promise<void> {
  await loadAll()
  if (canWrite.value && wakeSectionRef.value) {
    await wakeSectionRef.value.reload()
  }
}

async function onFileSelected(event: Event): Promise<void> {
  const input = event.target as HTMLInputElement
  const activeClient = props.client
  const file = input.files?.[0]
  if (!file) {
    attachmentName.value = null
    attachmentBase64.value = null
    return
  }
  if (file.size === 0 || file.size > 10 * 1024 * 1024) {
    attachmentName.value = null
    attachmentBase64.value = null
    input.value = ''
    error.value = { code: 'attachment_too_large', message: errorName('attachment_too_large') ?? '附件体积超过 10 MiB 上限或内容为空' }
    return
  }
  const bytes = new Uint8Array(await file.arrayBuffer())
  if (unmounted || activeClient !== props.client || !canWrite.value) return
  let bin = ''
  const chunk = 0x8000
  for (let i = 0; i < bytes.length; i += chunk) {
    bin += String.fromCharCode(...bytes.subarray(i, i + chunk))
  }
  attachmentName.value = file.name
  attachmentBase64.value = btoa(bin)
}

async function sendMessage(): Promise<void> {
  if (!canWrite.value || sending.value) return
  if (!draftText.value.trim() && !attachmentBase64.value) return
  sending.value = true
  error.value = null
  notice.value = null
  const activeClient = props.client
  const idempotencyKey = pendingSendKey.value ?? `ws-${newNonce()}`
  pendingSendKey.value = idempotencyKey
  try {
    const res = await activeClient.sendWorkspaceMessage({
      idempotencyKey,
      text: draftText.value.trim(),
      mode: draftMode.value,
      attachmentName: attachmentName.value,
      attachmentBase64: attachmentBase64.value,
    })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    messages.value = res.snapshot.messages
    lastSequence.value = res.snapshot.lastSequence
    if (!res.ok) {
      error.value = {
        code: res.reasonCode || 'workspace_send_failed',
        message: errorName(res.reasonCode) ?? '发送失败，请保留草稿后重试。',
      }
      return
    }
    draftText.value = ''
    attachmentName.value = null
    attachmentBase64.value = null
    pendingSendKey.value = null
    if (fileInputEl.value) fileInputEl.value.value = ''
    if (res.taskId) {
      notice.value = `已提交后台任务 ${res.taskId}`
    }
  } catch (err) {
    if (unmounted || activeClient !== props.client) return
    handleError(err)
  } finally {
    sending.value = false
  }
}

function requestClearMessages(): void {
  if (!canWrite.value || mutating.value) return
  confirmClear.value = true
}

async function clearMessages(): Promise<void> {
  if (!canWrite.value || mutating.value) return
  mutating.value = true
  confirmClear.value = false
  error.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.clearWorkspaceMessages()
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    messages.value = res.snapshot.messages
    lastSequence.value = res.snapshot.lastSequence
    notice.value = '已清空快速文档问答记录。'
  } catch (err) {
    if (unmounted || activeClient !== props.client) return
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function addTodo(): Promise<void> {
  if (!canWrite.value || mutating.value || !newTodoTitle.value.trim()) return
  error.value = null
  let dueUnix: number | null = null
  if (newTodoDue.value.trim()) {
    const parsed = parseFutureUnix(newTodoDue.value)
    if (!parsed.ok) {
      error.value = { code: parsed.code, message: parsed.message }
      return
    }
    dueUnix = parsed.unix
  }
  mutating.value = true
  const activeClient = props.client
  try {
    const res = await activeClient.savePersonalTodo({
      expectedRevision: todosRevision.value,
      idempotencyKey: `todo-${newNonce()}`,
      title: newTodoTitle.value.trim(),
      priority: 2,
      status: 'open',
      dueUnix,
      timezoneIana: defaultTimezone,
    })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    todos.value = res.snapshot.items
    todosRevision.value = res.snapshot.revision
    newTodoTitle.value = ''
    newTodoDue.value = ''
    if (dueUnix) {
      const sched = await activeClient.listScheduledJobs()
      if (unmounted || activeClient !== props.client || !canWrite.value) return
      jobs.value = sched.jobs
      jobsRevision.value = sched.revision
    }
  } catch (err) {
    if (unmounted || activeClient !== props.client) return
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function completeTodo(item: ZbaPersonalTodoView): Promise<void> {
  if (!canWrite.value || mutating.value) return
  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.savePersonalTodo({
      expectedRevision: todosRevision.value,
      idempotencyKey: `todo-done-${newNonce()}`,
      todoId: item.todoId,
      title: item.title,
      notes: item.notes ?? null,
      priority: item.priority,
      status: 'done',
      dueUnix: item.dueUnix ?? null,
    })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    todos.value = res.snapshot.items
    todosRevision.value = res.snapshot.revision
    if (item.linkedJobId) {
      const sched = await activeClient.listScheduledJobs()
      if (unmounted || activeClient !== props.client || !canWrite.value) return
      jobs.value = sched.jobs
      jobsRevision.value = sched.revision
    }
  } catch (err) {
    if (unmounted || activeClient !== props.client) return
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function removeTodo(todoId: string): Promise<void> {
  if (!canWrite.value || mutating.value) return
  mutating.value = true
  error.value = null
  const activeClient = props.client
  try {
    const res = await activeClient.deletePersonalTodo({
      expectedRevision: todosRevision.value,
      idempotencyKey: `todo-del-${newNonce()}`,
      todoId,
    })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    todos.value = res.snapshot.items
    todosRevision.value = res.snapshot.revision
    const sched = await activeClient.listScheduledJobs()
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    jobs.value = sched.jobs
    jobsRevision.value = sched.revision
  } catch (err) {
    if (unmounted || activeClient !== props.client) return
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function addSchedule(): Promise<void> {
  if (!canWrite.value || mutating.value || !newSchedText.value.trim()) return
  error.value = null
  const isCron = newSchedKind.value === 'cron_text'
  let nextFireUnix = 0
  if (isCron) {
    if (!isFiveFieldCron(newSchedWhen.value)) {
      error.value = { code: 'cron_expr_invalid', message: '周期任务需要合法的 5 段 Cron 表达式（例如 */15 * * * *）。' }
      return
    }
  } else {
    const parsed = parseFutureUnix(newSchedWhen.value)
    if (!parsed.ok) {
      error.value = { code: parsed.code, message: parsed.message }
      return
    }
    nextFireUnix = parsed.unix
  }
  mutating.value = true
  try {
    const res = await props.client.saveScheduledJob({
      expectedRevision: jobsRevision.value,
      idempotencyKey: `sched-${newNonce()}`,
      scopeKey: newSchedScope.value.trim() || 'workspace:owner',
      kind: newSchedKind.value,
      cronExpr: isCron ? newSchedWhen.value.trim() : null,
      timezoneIana: defaultTimezone,
      text: newSchedText.value.trim(),
      missedPolicy: 'skip_and_notify',
      enabled: true,
      nextFireUnix,
    })
    jobs.value = res.snapshot.jobs
    jobsRevision.value = res.snapshot.revision
    newSchedWhen.value = ''
    newSchedText.value = ''
  } catch (err) {
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function toggleJob(job: ZbaScheduledJobView): Promise<void> {
  if (!canWrite.value || mutating.value) return
  mutating.value = true
  error.value = null
  try {
    const res = await props.client.saveScheduledJob({
      expectedRevision: jobsRevision.value,
      idempotencyKey: `sched-tog-${newNonce()}`,
      jobId: job.jobId,
      scopeKey: job.scopeKey,
      kind: job.kind,
      cronExpr: job.cronExpr ?? null,
      timezoneIana: job.timezoneIana,
      text: job.text,
      missedPolicy: job.missedPolicy,
      enabled: !job.enabled,
      nextFireUnix: job.nextFireUnix,
    })
    jobs.value = res.snapshot.jobs
    jobsRevision.value = res.snapshot.revision
  } catch (err) {
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function removeJob(jobId: string): Promise<void> {
  if (!canWrite.value || mutating.value) return
  mutating.value = true
  error.value = null
  try {
    const res = await props.client.deleteScheduledJob({
      expectedRevision: jobsRevision.value,
      idempotencyKey: `sched-del-${newNonce()}`,
      jobId,
    })
    jobs.value = res.snapshot.jobs
    jobsRevision.value = res.snapshot.revision
  } catch (err) {
    handleError(err)
  } finally {
    mutating.value = false
  }
}

async function toggleRuns(): Promise<void> {
  showRuns.value = !showRuns.value
  if (!showRuns.value) return
  try {
    const res = await props.client.listScheduledRuns({ limit: 20 })
    runs.value = res.runs
  } catch (err) {
    handleError(err)
  }
}

async function saveIdentity(confirmedEnable = false): Promise<void> {
  if (!canWrite.value || mutating.value) return
  if (identity.value.enabled && !serverIdentityEnabled.value && !confirmedEnable) {
    confirmEnableIdentity.value = true
    return
  }
  const nextEnabled = confirmedEnable ? true : identity.value.enabled
  identity.value.enabled = nextEnabled
  confirmEnableIdentity.value = false
  mutating.value = true
  error.value = null
  try {
    const activeClient = props.client
    const saved = await activeClient.toggleWorkspaceIdentity({
      enabled: nextEnabled,
      shareTodos: nextEnabled ? identity.value.shareTodos : false,
      shareKnowledge: nextEnabled ? identity.value.shareKnowledge : false,
      sharePreferences: nextEnabled ? identity.value.sharePreferences : false,
      workspaceCanonicalPersonId: nextEnabled ? (identity.value.workspaceCanonicalPersonId ?? null) : null,
    })
    if (unmounted || activeClient !== props.client || !canWrite.value) return
    savedIdentitySnapshot = saved
    identity.value = { ...saved, links: [...saved.links] }
    serverIdentityEnabled.value = saved.enabled
    notice.value = '已保存跨平台本人身份关联设置。'
  } catch (err) {
    if (!unmounted) handleError(err)
  } finally {
    mutating.value = false
  }
}

function mountSync(): void {
  unsubSync?.()
  unsubSync = null
  schedulerHandle?.release()
  schedulerHandle = null
  const activeClient = props.client
  schedulerHandle = acquireScheduler(activeClient)
  let pendingReloadWorkspace = false
  const subscriber: SyncSubscriber = {
    name: 'automation-personal',
    matches: (event: ZbaEvent) => {
      if (!props.active) return false
      if (event.type === 'workspace.message.appended') {
        pendingReloadWorkspace = true
        return true
      }
      return false
    },
    reload: async () => {
      if (!props.active || unmounted || activeClient !== props.client) return
      const reloadWorkspace = pendingReloadWorkspace
      pendingReloadWorkspace = false
      if (!reloadWorkspace) {
        await loadAll(true)
        return
      }
      if (canWrite.value) {
        const ws = await activeClient.readWorkspaceMessages()
        if (unmounted || activeClient !== props.client || !canWrite.value) return
        messages.value = ws.messages
        lastSequence.value = ws.lastSequence
      }
    },
  }
  unsubSync = schedulerHandle.scheduler.subscribe(subscriber)
}

watch([draftText, draftMode, attachmentBase64], () => {
  pendingSendKey.value = null
})

watch(() => props.active, (active) => {
  if (!active) {
    wakeSectionRef.value?.clearSensitiveState()
  } else {
    void loadAll()
  }
})

watch(canWrite, (writable) => {
  if (!writable) {
    ++loadSeq
    clearSensitiveState()
    if (props.active) void loadAll()
  } else if (props.active) {
    void loadAll()
  }
})

watch(() => props.client, () => {
  clearSensitiveState()
  mountSync()
  if (props.active) void loadAll()
})

onMounted(() => {
  mountSync()
  void loadAll()
})

onBeforeUnmount(() => {
  unmounted = true
  ++loadSeq
  unsubSync?.()
  unsubSync = null
  schedulerHandle?.release()
  schedulerHandle = null
  clearSensitiveState()
})

async function requestLeave(
  reason: 'lock' | 'downgrade' | 'navigate',
  _trigger?: HTMLElement | null
): Promise<boolean> {
  if (reason === 'lock' || reason === 'downgrade') {
    clearSensitiveState()
  } else {
    wakeSectionRef.value?.clearSensitiveState()
  }
  return true
}

function discardSecretsOnLeave(): void {
  clearSensitiveState()
}

defineExpose({ reload, draftCount, requestLeave, discardSecretsOnLeave })
</script>

<template>
  <section class="domain-page ap-page" data-testid="workspace-page">
    <PageHeader
      title="自动化与个人"
      title-id="personal-title"
      description="统一管理个人待办（级联提醒）、定时任务与 Wake 外部唤醒、ADR-0006 跨端身份及过渡期快速文档问答。"
    >
      <template #metadata>
        <span class="tabular-nums">待办 <strong>{{ todos.length }}</strong> · 定时 <strong>{{ jobs.length }}</strong></span>
      </template>

      <template #actions>
        <div class="ap-seg" role="tablist" aria-label="自动化与个人分段">
          <button
            type="button"
            class="ap-seg-btn"
            :class="{ active: activeTab === 'todos' }"
            role="tab"
            :aria-selected="activeTab === 'todos'"
            data-testid="ap-tab-todos"
            @click="activeTab = 'todos'"
          >
            个人待办
          </button>
          <button
            type="button"
            class="ap-seg-btn"
            :class="{ active: activeTab === 'automation' }"
            role="tab"
            :aria-selected="activeTab === 'automation'"
            data-testid="ap-tab-automation"
            @click="activeTab = 'automation'"
          >
            定时与 Wake
          </button>
          <button
            type="button"
            class="ap-seg-btn"
            :class="{ active: activeTab === 'identity-chat' }"
            role="tab"
            :aria-selected="activeTab === 'identity-chat'"
            data-testid="ap-tab-identity-chat"
            @click="activeTab = 'identity-chat'"
          >
            跨端身份与文档问答
          </button>
        </div>
      </template>
    </PageHeader>

    <div v-if="error" class="inline-notice bad" role="alert" data-testid="ws-error">
      {{ error.message }}
    </div>
    <div v-if="notice" class="inline-notice ok" role="status" data-testid="ws-notice">
      {{ notice }}
    </div>

    <!-- 分段 1：个人待办（级联提醒） -->
    <section v-show="activeTab === 'todos'" class="panel ap-section" data-testid="ap-section-todos">
      <div class="ap-section-head">
        <div>
          <h2>个人待办</h2>
          <p class="ap-hint">严格限于本人工作台与可靠私聊作用域，群聊不可见；含截止时间的待办会自动挂接一次性定时提醒。</p>
        </div>
        <span class="ap-count tabular-nums">{{ todos.length }} 项</span>
      </div>

      <div v-if="canWrite" class="ap-inline-form">
        <input v-model="newTodoTitle" type="text" placeholder="新增待办标题…" data-testid="ws-todo-title" />
        <input v-model="newTodoDue" type="text" placeholder="可选截止 ISO/本地时间 (2026-12-01 09:30)" data-testid="ws-todo-due" />
        <button type="button" class="primary" :disabled="mutating" data-testid="ws-todo-add" @click="addTodo">添加待办</button>
      </div>

      <ul class="ap-list" data-testid="ws-todo-list">
        <li v-for="item in todos" :key="item.todoId" class="ap-row">
          <div class="ap-row-main">
            <strong>[P{{ item.priority }}] {{ item.title }}</strong>
            <span class="muted tabular-nums"> · {{ todoStatusLabel(item.status) }}<template v-if="item.linkedJobId"> · 提醒 {{ item.linkedJobId }}</template></span>
          </div>
          <div v-if="canWrite" class="ap-row-actions">
            <button v-if="item.status === 'open'" type="button" class="tonal" :disabled="mutating" :data-testid="`ws-todo-complete-${item.todoId}`" @click="completeTodo(item)">完成</button>
            <button type="button" class="danger" :disabled="mutating" :data-testid="`ws-todo-delete-${item.todoId}`" @click="removeTodo(item.todoId)">删</button>
          </div>
        </li>
        <li v-if="todos.length === 0" class="muted">{{ canWrite ? '暂无个人待办' : '切换管理员以查看个人待办' }}</li>
      </ul>
    </section>

    <!-- 分段 2：定时任务与 Wake 外部受控唤醒 -->
    <section v-show="activeTab === 'automation'" class="panel ap-section" data-testid="ap-section-automation">
      <div class="ap-section-head">
        <div>
          <h2>定时与提醒</h2>
          <p class="ap-hint">支持一次性提醒与标准 5 段 Cron 周期推送。</p>
        </div>
        <button type="button" class="tonal" data-testid="ws-sched-runs" @click="toggleRuns">
          {{ showRuns ? '收起记录' : '执行记录' }}
        </button>
      </div>

      <div v-if="canWrite" class="ap-form-grid">
        <input v-model="newSchedScope" type="text" placeholder="作用域 (workspace:owner / group:10001)" data-testid="ws-sched-scope" />
        <select v-model="newSchedKind" data-testid="ws-sched-kind">
          <option value="once_reminder">一次性提醒</option>
          <option value="cron_text">周期 Cron 推送</option>
        </select>
        <input v-model="newSchedWhen" type="text" :placeholder="newSchedKind === 'cron_text' ? '*/15 * * * *（5 段 Cron）' : '2026-12-01T09:30 或 Cron'" data-testid="ws-sched-when" />
        <input v-model="newSchedText" type="text" placeholder="提醒正文…" data-testid="ws-sched-text" />
        <button type="button" class="primary" :disabled="mutating" data-testid="ws-sched-add" @click="addSchedule">创建定时</button>
      </div>

      <ul class="ap-list" data-testid="ws-sched-list">
        <li v-for="j in jobs" :key="j.jobId" class="ap-row">
          <div class="ap-row-main">
            <strong>{{ j.text }}</strong>
            <div class="muted tabular-nums">{{ j.maskedScope }} · {{ jobKindLabel(j.kind) }} · {{ j.enabled ? '启用' : '暂停' }}</div>
          </div>
          <div v-if="canWrite" class="ap-row-actions">
            <button type="button" class="tonal" :disabled="mutating" :data-testid="`ws-sched-toggle-${j.jobId}`" @click="toggleJob(j)">{{ j.enabled ? '暂停' : '启用' }}</button>
            <button type="button" class="danger" :disabled="mutating" :data-testid="`ws-sched-delete-${j.jobId}`" @click="removeJob(j.jobId)">删</button>
          </div>
        </li>
        <li v-if="jobs.length === 0" class="muted">暂无定时任务</li>
      </ul>

      <ul v-if="showRuns" class="ap-list" data-testid="ws-sched-runs-list">
        <li v-for="r in runs" :key="r.runKey" class="ap-row muted tabular-nums">
          {{ r.jobId }} · {{ runStatusLabel(r.deliveryStatus) }} ({{ r.reasonCode || 'ok' }})
        </li>
      </ul>

      <WakeEndpointsSection
        ref="wakeSectionRef"
        :client="props.client"
        :can-write="canWrite"
        :active="props.active"
        @enable-admin="emit('enable-admin')"
        @auth-expired="(err) => emit('auth-expired', err)"
        @notice="(msg) => { notice = msg }"
      />
    </section>

    <!-- 分段 3：跨平台本人身份（ADR-0006）与过渡期快速文档问答 -->
    <section v-show="activeTab === 'identity-chat'" class="panel ap-section" data-testid="ap-section-identity-chat">
      <div class="ap-subblock">
        <div class="ap-section-head">
          <div>
            <h2>跨平台本人身份（ADR-0006）</h2>
            <p class="ap-hint">默认关闭；仅共享明确勾选的个人数据，永不共享聊天记录与群权限。</p>
          </div>
          <span class="ap-count tabular-nums">已绑定 {{ identity.links.length }} 个端点</span>
        </div>

        <div class="ap-checks">
          <label><input v-model="identity.enabled" type="checkbox" :disabled="!canWrite || mutating" data-testid="ws-identity-enabled" /> 启用跨端身份绑定</label>
          <label><input v-model="identity.shareTodos" type="checkbox" :disabled="!canWrite || !identity.enabled || mutating" /> 共享个人待办</label>
          <label><input v-model="identity.shareKnowledge" type="checkbox" :disabled="!canWrite || !identity.enabled || mutating" /> 共享个人知识库</label>
          <label><input v-model="identity.sharePreferences" type="checkbox" :disabled="!canWrite || !identity.enabled || mutating" /> 共享个人偏好</label>
          <select v-if="canWrite && identity.enabled && linkedPersonIds.length > 0" v-model="identity.workspaceCanonicalPersonId" data-testid="ws-identity-bind-person">
            <option :value="null">工作台独立作用域（不关联跨端分组）</option>
            <option v-for="pid in linkedPersonIds" :key="pid" :value="pid">绑定跨端身份 {{ pid }}</option>
          </select>
          <div class="ap-row-actions">
            <button v-if="canWrite && !confirmEnableIdentity" type="button" class="tonal" :disabled="mutating" data-testid="ws-identity-save" @click="saveIdentity(false)">保存绑定开关</button>
            <template v-if="canWrite && confirmEnableIdentity">
              <button type="button" class="primary" :disabled="mutating" data-testid="ws-identity-confirm-enable" @click="saveIdentity(true)">确认开启跨端绑定</button>
              <button type="button" class="tonal" :disabled="mutating" @click="confirmEnableIdentity = false">取消</button>
            </template>
          </div>
        </div>
      </div>

      <div class="ap-subblock">
        <div class="ap-section-head">
          <div>
            <h2>快速文档问答（过渡保留）</h2>
            <p class="ap-hint">作用域：<code>workspace:owner</code>（与群聊物理隔离；支持上传 ≤ 10 MiB 文档）。日常深度协作请前往主舞台 Agent 会话。</p>
          </div>
          <div v-if="canWrite" class="ap-row-actions">
            <button
              v-if="!confirmClear"
              type="button"
              class="tonal"
              :disabled="mutating"
              data-testid="ws-clear"
              @click="requestClearMessages"
            >
              清空对话
            </button>
            <template v-else>
              <button type="button" class="danger" :disabled="mutating" data-testid="ws-clear-confirm" @click="clearMessages">确认清空</button>
              <button type="button" class="tonal" :disabled="mutating" @click="confirmClear = false">取消</button>
            </template>
          </div>
        </div>

        <div v-if="!canWrite" class="ap-readonly-banner" data-testid="ws-readonly-banner">
          <p>读取与发送 <code>workspace:owner</code> 快速问答需要管理员模式。</p>
          <button type="button" class="primary" data-testid="ws-unlock-admin" @click="emit('enable-admin')">切换管理员</button>
        </div>

        <template v-else>
          <div class="ap-messages" data-testid="ws-messages">
            <div v-for="m in messages" :key="m.sequence" class="ap-msg" :class="`ap-msg--${m.role}`">
              <div class="ap-msg-meta">
                <strong>{{ m.role === 'assistant' ? 'BotAgent' : '本人' }}</strong>
                <span> · {{ msgModeLabel(m.mode) }}</span>
                <span v-if="m.attachmentName"> · 附件: {{ m.attachmentName }}</span>
                <span v-if="m.taskId"> · 任务 {{ m.taskId }}</span>
              </div>
              <p class="ap-msg-body">{{ m.text }}</p>
            </div>
            <p v-if="messages.length === 0" class="muted">在本人专属作用域开始快速问答或上传文档（≤ 10 MiB）。</p>
          </div>

          <form class="ws-composer" @submit.prevent="sendMessage">
            <div class="ap-composer-bar">
              <select v-model="draftMode" data-testid="ws-mode">
                <option value="chat">快速对话</option>
                <option value="task">后台 Agent 任务</option>
              </select>
              <input ref="fileInputEl" class="ap-file-input" type="file" data-testid="ws-file" @change="onFileSelected" />
              <span v-if="attachmentName" class="muted">{{ attachmentName }}</span>
            </div>
            <textarea v-model="draftText" rows="3" placeholder="输入问题、待办整理或对上传文档提问…" data-testid="ws-input" />
            <div class="ap-composer-actions">
              <button type="submit" class="primary" :disabled="sending || mutating" data-testid="ws-send">
                {{ sending ? '发送中…' : '发送' }}
              </button>
            </div>
          </form>
        </template>
      </div>
    </section>
  </section>
</template>

<style scoped>
.ap-page {
  display: flex;
  flex-direction: column;
  gap: 20px;
}

.ap-seg {
  display: inline-flex;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface-muted);
  padding: 2px;
  gap: 2px;
}

.ap-seg-btn {
  border: 0;
  background: transparent;
  color: var(--text-muted);
  padding: 6px 12px;
  min-height: 32px;
  border-radius: var(--radius-sm);
  font-size: var(--text-sm);
  font-weight: 500;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

@media (hover: hover) and (pointer: fine) {
  .ap-seg-btn:hover:not(:disabled):not(.active) {
    background: var(--surface);
    color: var(--text);
  }
}

.ap-seg-btn.active {
  background: var(--surface);
  color: var(--text);
  font-weight: 600;
}

.ap-section {
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.ap-subblock {
  padding-top: 18px;
  border-top: 1px solid var(--border);
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.ap-subblock:first-child {
  padding-top: 0;
  border-top: 0;
}

.ap-section-head {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 10px;
}

.ap-section-head h2 {
  margin: 0;
  font-size: var(--text-heading);
  font-weight: 600;
  letter-spacing: -0.02em;
}

.ap-hint {
  margin: 4px 0 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
  line-height: 1.55;
}

.ap-count {
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.ap-inline-form,
.ap-form-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(200px, 100%), 1fr));
  gap: 10px;
  align-items: center;
}

.ap-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.ap-row {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 10px;
  padding: 12px 0;
  border-bottom: 1px solid var(--border);
  min-width: 0;
}

.ap-row-main {
  flex: 1 1 240px;
  min-width: 0;
  overflow-wrap: anywhere;
}

.ap-row-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.ap-checks {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.ap-checks label {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: var(--text-body);
}

.ap-readonly-banner {
  padding: 14px 16px;
  border-radius: var(--radius-md);
  border: 1px solid var(--border);
  background: var(--surface-muted);
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  align-items: center;
  gap: 10px;
}

.ap-readonly-banner p {
  margin: 0;
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.ap-messages {
  max-height: 420px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.ap-msg {
  padding: 10px 12px;
  border-radius: var(--radius-md);
  border: 1px solid var(--border);
  background: var(--surface);
}

.ap-msg--assistant {
  background: var(--surface-muted);
}

.ap-msg-meta {
  font-size: var(--text-sm);
  color: var(--text-muted);
}

.ap-msg-body {
  margin: 6px 0 0;
  font-size: var(--text-body);
  line-height: 1.6;
  white-space: pre-wrap;
  word-break: break-word;
}

.ws-composer {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: var(--radius-md);
  background: var(--surface-muted);
}

.ap-composer-bar {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}

.ap-file-input {
  max-width: 100%;
}

.ap-composer-actions {
  display: flex;
  justify-content: flex-end;
}

@media (max-width: 480px) {
  .ap-seg {
    display: flex;
    width: 100%;
    flex-wrap: wrap;
  }

  .ap-seg-btn {
    flex: 1 1 auto;
    padding: 6px 8px;
    white-space: nowrap;
  }
}
</style>
