export type ZbaAgentInputKind = 'prompt' | 'steer' | 'followup'
export type ZbaSubagentAction = 'send' | 'followup' | 'steer' | 'stop' | 'archive'
export type ZbaAgentApprovalMode = 'tool_level' | 'task_pre_gate' | 'full_access'
export type ZbaWorkspaceApprovalMode = 'tool_level' | 'full_access'
export type ZbaAgentStreamEventKind =
  | 'run_started'
  | 'step_started'
  | 'reasoning_delta'
  | 'reasoning_done'
  | 'assistant_delta'
  | 'assistant_done'
  | 'tool_call_delta'
  | 'tool_call_started'
  | 'tool_call_output_delta'
  | 'tool_call_completed'
  | 'approval_waiting'
  | 'run_completed'
  | 'run_failed'
  | 'run_cancelled'

export interface ZbaAgentSessionSummary {
  sessionId: string
  scopeKind: string
  scopeKey: string
  title: string
  status: string
  isCurrent: boolean
  activeRunId?: string | null
  headSeq: number
  compactionEpoch: number
  rolloutBytes: number
  softLimitWarning: boolean
  targetId: string
  updatedAt: string
  approvalMode?: ZbaAgentApprovalMode | string
  cwd?: string | null
}

export interface ZbaAgentSessionPage {
  items: ZbaAgentSessionSummary[]
  workspaceTotalBytes: number
  softLimitWarning: boolean
  defaultApprovalMode?: ZbaWorkspaceApprovalMode | string
}

export interface ZbaAgentSessionCreateRequest {
  title?: string | null
  modelProfileId?: string | null
  targetId?: string | null
  cwd?: string | null
  approvalMode?: ZbaWorkspaceApprovalMode | null
}

export interface ZbaAgentApprovalModeRequest {
  approvalMode: ZbaWorkspaceApprovalMode | string
}

export interface ZbaWorkspaceApprovalDefaultResponse {
  defaultApprovalMode: ZbaWorkspaceApprovalMode | string
}

export interface ZbaAgentPromptRequest {
  text: string
}

export interface ZbaAgentInputRequest {
  kind: ZbaAgentInputKind | string
  text: string
}

export interface ZbaAgentInputUpdateRequest {
  text?: string | null
  promoteToSteer?: boolean
}

export interface ZbaAgentInputReorderRequest {
  orderedInputIds: string[]
}

export interface ZbaAgentOptionalActionRequest {
  reasonCode?: string | null
}

export interface ZbaAgentInputView {
  inputId: string
  sessionId: string
  kind: string
  state: string
  sortOrder: number
  text: string
  sourceKind: string
  consumedRunId?: string | null
  createdAt: string
  updatedAt: string
}

export interface ZbaAgentInputListResponse {
  sessionId: string
  items: ZbaAgentInputView[]
}

export interface ZbaAgentActionResult {
  accepted: boolean
  replayed: boolean
  reasonCode: string
  sessionId?: string | null
  inputId?: string | null
  runId?: string | null
}

export interface ZbaAgentForkRequest {
  throughSeq?: number | null
  title?: string | null
}

export interface ZbaAgentRolloutEntryView {
  entryId: string
  seq: number
  kind: string
  role: string
  runId: string
  toolCallId?: string | null
  toolName?: string | null
  contentText: string
  payloadJson: string
  contentBytes: number
  truncated: boolean
  compactionEpoch: number
  sourceSessionId: string
  createdAt: string
}

export interface ZbaAgentRolloutPage {
  sessionId: string
  headSeq: number
  compactionEpoch: number
  nextBeforeSeq?: number | null
  items: ZbaAgentRolloutEntryView[]
}

export interface ZbaAgentAttemptView {
  attemptId: string
  runId: string
  stepIndex: number
  attemptIndex: number
  protocolMode: string
  fallbackReason: string
  providerId: string
  modelId: string
  status: string
  promptTokens: number
  completionTokens: number
  cachedPromptTokens?: number | null
  durationMs: number
  errorCode: string
  safeErrorSummary: string
  createdAt: string
}

export interface ZbaAgentAttemptPage {
  sessionId: string
  items: ZbaAgentAttemptView[]
}

export interface ZbaAgentSearchRequest {
  query: string
  scopeKind?: string | null
  sessionIds?: string[] | null
  limit?: number
}

export interface ZbaAgentSearchHitView {
  sessionId: string
  sourceSessionId: string
  entryId: string
  seq: number
  kind: string
  snippet: string
  startOffset: number
  totalChars: number
  createdAt: string
}

export interface ZbaAgentSearchResponse {
  query: string
  hits: ZbaAgentSearchHitView[]
}

export interface ZbaSubagentSummary {
  childSessionId: string
  parentSessionId: string
  title: string
  state: string
  delegatedTools: string[]
  modelProfileId: string
  inheritContext: boolean
  lastReportSeq: number
  createdAt: string
  updatedAt: string
  approvalMode?: ZbaWorkspaceApprovalMode | string
}

export interface ZbaSubagentListResponse {
  parentSessionId: string
  items: ZbaSubagentSummary[]
}

export interface ZbaSubagentControlRequest {
  action: ZbaSubagentAction | string
  text?: string | null
}

export interface ZbaSubagentControlResult {
  ok: boolean
  childSessionId: string
  action: string
  state: string
  reasonCode: string
}

export interface ZbaAgentDirectoryEntry {
  name: string
  fullPath: string
  hasWorkspaceMarker: boolean
}

export interface ZbaAgentDirectoryListResponse {
  ok: boolean
  targetId: string
  currentPath: string
  parentPath?: string | null
  suggestedRoots: string[]
  directories: ZbaAgentDirectoryEntry[]
  errorCode?: string | null
}

export interface ZbaAgentSessionTargetRequest {
  targetId: string
  cwd?: string | null
  idempotencyKey?: string | null
}

export interface ZbaAgentStreamFrame {
  seq: number
  sessionId: string
  runId: string
  stepIndex: number
  kind: ZbaAgentStreamEventKind
  timestamp: string
  text?: string | null
  toolCallId?: string | null
  toolName?: string | null
  argumentsJson?: string | null
  ok?: boolean | null
  durationMs?: number | null
  autoApproved?: boolean | null
  reasonCode?: string | null
}

function isObj(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isInt(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value)
}

function isOptNullStr(value: unknown): value is string | null | undefined {
  return value === undefined || value === null || typeof value === 'string'
}

function isOptNullInt(value: unknown): value is number | null | undefined {
  return value === undefined || value === null || isInt(value)
}

function isStrArray(value: unknown): value is string[] {
  return Array.isArray(value) && value.every((item) => typeof item === 'string')
}

export function isAgentSessionSummary(value: unknown): value is ZbaAgentSessionSummary {
  return isObj(value)
    && typeof value.sessionId === 'string' && value.sessionId.length > 0
    && typeof value.scopeKind === 'string'
    && typeof value.scopeKey === 'string'
    && typeof value.title === 'string'
    && typeof value.status === 'string'
    && typeof value.isCurrent === 'boolean'
    && isOptNullStr(value.activeRunId)
    && isInt(value.headSeq) && value.headSeq >= 0
    && isInt(value.compactionEpoch) && value.compactionEpoch >= 0
    && isInt(value.rolloutBytes) && value.rolloutBytes >= 0
    && typeof value.softLimitWarning === 'boolean'
    && typeof value.targetId === 'string'
    && typeof value.updatedAt === 'string'
    && isOptNullStr(value.approvalMode)
    && isOptNullStr(value.cwd)
}

export function isAgentSessionPage(value: unknown): value is ZbaAgentSessionPage {
  return isObj(value)
    && Array.isArray(value.items) && value.items.every(isAgentSessionSummary)
    && isInt(value.workspaceTotalBytes) && value.workspaceTotalBytes >= 0
    && typeof value.softLimitWarning === 'boolean'
    && isOptNullStr(value.defaultApprovalMode)
}

export function isWorkspaceApprovalDefaultResponse(value: unknown): value is ZbaWorkspaceApprovalDefaultResponse {
  return isObj(value)
    && (value.defaultApprovalMode === 'tool_level' || value.defaultApprovalMode === 'full_access')
}

export function isAgentInputView(value: unknown): value is ZbaAgentInputView {
  return isObj(value)
    && typeof value.inputId === 'string' && value.inputId.length > 0
    && typeof value.sessionId === 'string'
    && typeof value.kind === 'string'
    && typeof value.state === 'string'
    && isInt(value.sortOrder) && value.sortOrder >= 0
    && typeof value.text === 'string'
    && typeof value.sourceKind === 'string'
    && isOptNullStr(value.consumedRunId)
    && typeof value.createdAt === 'string'
    && typeof value.updatedAt === 'string'
}

export function isAgentInputListResponse(value: unknown): value is ZbaAgentInputListResponse {
  return isObj(value)
    && typeof value.sessionId === 'string'
    && Array.isArray(value.items) && value.items.every(isAgentInputView)
}

export function isAgentActionResult(value: unknown): value is ZbaAgentActionResult {
  return isObj(value)
    && typeof value.accepted === 'boolean'
    && typeof value.replayed === 'boolean'
    && typeof value.reasonCode === 'string'
    && isOptNullStr(value.sessionId)
    && isOptNullStr(value.inputId)
    && isOptNullStr(value.runId)
}

export function isAgentRolloutEntryView(value: unknown): value is ZbaAgentRolloutEntryView {
  return isObj(value)
    && typeof value.entryId === 'string' && value.entryId.length > 0
    && isInt(value.seq) && value.seq >= 1
    && typeof value.kind === 'string'
    && typeof value.role === 'string'
    && typeof value.runId === 'string'
    && isOptNullStr(value.toolCallId)
    && isOptNullStr(value.toolName)
    && typeof value.contentText === 'string'
    && typeof value.payloadJson === 'string'
    && isInt(value.contentBytes) && value.contentBytes >= 0
    && typeof value.truncated === 'boolean'
    && isInt(value.compactionEpoch) && value.compactionEpoch >= 0
    && typeof value.sourceSessionId === 'string'
    && typeof value.createdAt === 'string'
}

export function isAgentRolloutPage(value: unknown): value is ZbaAgentRolloutPage {
  return isObj(value)
    && typeof value.sessionId === 'string'
    && isInt(value.headSeq) && value.headSeq >= 0
    && isInt(value.compactionEpoch) && value.compactionEpoch >= 0
    && isOptNullInt(value.nextBeforeSeq)
    && Array.isArray(value.items) && value.items.every(isAgentRolloutEntryView)
}

export function isAgentAttemptView(value: unknown): value is ZbaAgentAttemptView {
  return isObj(value)
    && typeof value.attemptId === 'string'
    && typeof value.runId === 'string'
    && isInt(value.stepIndex) && value.stepIndex >= 1
    && isInt(value.attemptIndex) && value.attemptIndex >= 1
    && typeof value.protocolMode === 'string'
    && typeof value.fallbackReason === 'string'
    && typeof value.providerId === 'string'
    && typeof value.modelId === 'string'
    && typeof value.status === 'string'
    && isInt(value.promptTokens) && value.promptTokens >= 0
    && isInt(value.completionTokens) && value.completionTokens >= 0
    && isOptNullInt(value.cachedPromptTokens)
    && isInt(value.durationMs) && value.durationMs >= 0
    && typeof value.errorCode === 'string'
    && typeof value.safeErrorSummary === 'string'
    && typeof value.createdAt === 'string'
}

export function isAgentAttemptPage(value: unknown): value is ZbaAgentAttemptPage {
  return isObj(value)
    && typeof value.sessionId === 'string'
    && Array.isArray(value.items) && value.items.every(isAgentAttemptView)
}

export function isAgentSearchHitView(value: unknown): value is ZbaAgentSearchHitView {
  return isObj(value)
    && typeof value.sessionId === 'string'
    && typeof value.sourceSessionId === 'string'
    && typeof value.entryId === 'string'
    && isInt(value.seq) && value.seq >= 1
    && typeof value.kind === 'string'
    && typeof value.snippet === 'string'
    && isInt(value.startOffset) && value.startOffset >= 0
    && isInt(value.totalChars) && value.totalChars >= 0
    && typeof value.createdAt === 'string'
}

export function isAgentSearchResponse(value: unknown): value is ZbaAgentSearchResponse {
  return isObj(value)
    && typeof value.query === 'string'
    && Array.isArray(value.hits) && value.hits.every(isAgentSearchHitView)
}

export function isSubagentSummary(value: unknown): value is ZbaSubagentSummary {
  return isObj(value)
    && typeof value.childSessionId === 'string' && value.childSessionId.length > 0
    && typeof value.parentSessionId === 'string'
    && typeof value.title === 'string'
    && typeof value.state === 'string'
    && isStrArray(value.delegatedTools)
    && typeof value.modelProfileId === 'string'
    && typeof value.inheritContext === 'boolean'
    && isInt(value.lastReportSeq) && value.lastReportSeq >= 0
    && typeof value.createdAt === 'string'
    && typeof value.updatedAt === 'string'
    && (value.approvalMode === undefined || typeof value.approvalMode === 'string')
}

export function isSubagentListResponse(value: unknown): value is ZbaSubagentListResponse {
  return isObj(value)
    && typeof value.parentSessionId === 'string'
    && Array.isArray(value.items) && value.items.every(isSubagentSummary)
}

const AGENT_STREAM_KINDS = new Set<string>([
  'run_started',
  'step_started',
  'reasoning_delta',
  'reasoning_done',
  'assistant_delta',
  'assistant_done',
  'tool_call_delta',
  'tool_call_started',
  'tool_call_output_delta',
  'tool_call_completed',
  'approval_waiting',
  'run_completed',
  'run_failed',
  'run_cancelled',
])

function isOptNullBool(value: unknown): value is boolean | null | undefined {
  return value === undefined || value === null || typeof value === 'boolean'
}

export function isSubagentControlResult(value: unknown): value is ZbaSubagentControlResult {
  return isObj(value)
    && typeof value.ok === 'boolean'
    && typeof value.childSessionId === 'string'
    && typeof value.action === 'string'
    && typeof value.state === 'string'
    && typeof value.reasonCode === 'string'
}

export function isAgentDirectoryEntry(value: unknown): value is ZbaAgentDirectoryEntry {
  return isObj(value)
    && typeof value.name === 'string'
    && typeof value.fullPath === 'string'
    && typeof value.hasWorkspaceMarker === 'boolean'
}

export function isAgentDirectoryListResponse(value: unknown): value is ZbaAgentDirectoryListResponse {
  return isObj(value)
    && typeof value.ok === 'boolean'
    && typeof value.targetId === 'string'
    && typeof value.currentPath === 'string'
    && isOptNullStr(value.parentPath)
    && isStrArray(value.suggestedRoots)
    && Array.isArray(value.directories) && value.directories.every(isAgentDirectoryEntry)
    && isOptNullStr(value.errorCode)
}

export function isAgentStreamFrame(value: unknown): value is ZbaAgentStreamFrame {
  return isObj(value)
    && isInt(value.seq) && value.seq >= 0
    && typeof value.sessionId === 'string' && value.sessionId.length > 0
    && typeof value.runId === 'string'
    && isInt(value.stepIndex) && value.stepIndex >= 0
    && typeof value.kind === 'string' && AGENT_STREAM_KINDS.has(value.kind)
    && typeof value.timestamp === 'string'
    && isOptNullStr(value.text)
    && isOptNullStr(value.toolCallId)
    && isOptNullStr(value.toolName)
    && isOptNullStr(value.argumentsJson)
    && isOptNullBool(value.ok)
    && isOptNullInt(value.durationMs)
    && isOptNullBool(value.autoApproved)
    && isOptNullStr(value.reasonCode)
}
