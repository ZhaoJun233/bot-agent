import { QuotaApi, type ZbaQuotaPage, type ZbaQuotaSaveRequest, type ZbaQuotaSaveResult, type ZbaQuotaFindResult } from '../../../../contracts/ui/quotas/quotas'
export type { ZbaQuota, ZbaQuotaPage, ZbaQuotaSaveRequest, ZbaQuotaSaveResult, ZbaQuotaFindResult } from '../../../../contracts/ui/quotas/quotas'
import { hasValidPluginRuntime, type PythonPluginRuntime } from './plugin-runtime'
import { hasValidSharedContracts, type PluginSharedContract } from './plugin-shared-contracts'
import { hasValidPluginData, type PluginPackageData } from './plugin-data'
import { hasValidPluginConfiguration, type PluginConfigurationDeclaration } from './plugin-configuration'
import {
  hasValidPluginUi,
  isPluginBundlePreview,
  isPluginUiSession,
  isPluginUiSessionClosed,
  type PluginUiDeclaration,
  type ZbaPluginBundlePreview,
  type ZbaPluginUiSession,
  type ZbaPluginUiSessionClosed,
} from './plugin-ui'
import { hasValidSettingNumberConstraints, type PluginSettingNumberConstraints } from './plugin-setting-numbers'
import { isPluginGovernance, isPluginGovernanceSource, type PluginGovernance, type PluginGovernanceSource } from './plugin-governance'
import { isPluginLifecyclePreview, matchesLifecycleSelection, type PluginLifecyclePreview, type PluginLifecyclePreviewRequest } from './plugin-lifecycle'
import { isBuiltinPluginList, isPluginPresentation, type PluginPresentationMetadata, type ZbaBuiltinPlugin } from './plugin-presentation'
import {
  isConversationProfileView,
  parseConversationProfileAddress,
  type ZbaConversationProfileEdit,
  type ZbaConversationProfileKey,
  type ZbaConversationProfileView
} from './zba-profiles'

export * from './zba-profiles'
import {
  isPersonalTodosResponse,
  isPersonalTodoWriteResult,
  isSchedulerJobsResponse,
  isSchedulerRunsResponse,
  isSchedulerWriteResult,
  type ZbaPersonalTodoDeleteRequest,
  type ZbaPersonalTodoSaveRequest,
  type ZbaPersonalTodosResponse,
  type ZbaPersonalTodoWriteResult,
  type ZbaSchedulerDeleteRequest,
  type ZbaSchedulerJobsResponse,
  type ZbaSchedulerRunsRequest,
  type ZbaSchedulerRunsResponse,
  type ZbaSchedulerSaveRequest,
  type ZbaSchedulerWriteResult
} from './zba-scheduler'
import {
  isWorkspaceClearResult,
  isWorkspaceIdentityResponse,
  isWorkspaceMessagesResponse,
  isWorkspaceSendResult,
  type ZbaWorkspaceClearResult,
  type ZbaWorkspaceIdentityResponse,
  type ZbaWorkspaceIdentityToggleRequest,
  type ZbaWorkspaceMessagesResponse,
  type ZbaWorkspaceSendRequest,
  type ZbaWorkspaceSendResult
} from './zba-workspace'
export * from './zba-scheduler'
export * from './zba-workspace'
import {
  isAgentActionResult,
  isAgentAttemptPage,
  isAgentDirectoryListResponse,
  isAgentInputListResponse,
  isAgentRolloutEntryView,
  isAgentRolloutPage,
  isAgentSearchResponse,
  isAgentSessionPage,
  isAgentSessionSummary,
  isSubagentControlResult,
  isSubagentListResponse,
  isWorkspaceApprovalDefaultResponse,
  type ZbaAgentActionResult,
  type ZbaAgentApprovalModeRequest,
  type ZbaAgentAttemptPage,
  type ZbaAgentDirectoryListResponse,
  type ZbaAgentForkRequest,
  type ZbaAgentInputListResponse,
  type ZbaAgentInputRequest,
  type ZbaAgentInputUpdateRequest,
  type ZbaAgentRolloutEntryView,
  type ZbaAgentRolloutPage,
  type ZbaAgentSearchRequest,
  type ZbaAgentSearchResponse,
  type ZbaAgentSessionCreateRequest,
  type ZbaAgentSessionPage,
  type ZbaAgentSessionSummary,
  type ZbaAgentSessionTargetRequest,
  type ZbaWorkspaceApprovalDefaultResponse,
  type ZbaWorkspaceApprovalMode,
  type ZbaSubagentControlRequest,
  type ZbaSubagentControlResult,
  type ZbaSubagentListResponse
} from './zba-agent-sessions'
export * from './zba-agent-sessions'
import {
  isExecutionNodeKillResponse,
  isExecutionNodeListResponse,
  isExecutionNodePairingResponse,
  isExecutionNodeSummary,
  type ZbaExecutionNodeKillResponse,
  type ZbaExecutionNodeListResponse,
  type ZbaExecutionNodePairingRequest,
  type ZbaExecutionNodePairingResponse,
  type ZbaExecutionNodePatchRequest,
  type ZbaExecutionNodeSummary,
} from './zba-execution-nodes'
export * from './zba-execution-nodes'
import {
  isWakeCreateResponse,
  isWakeDeleteResponse,
  isWakeEndpointSummary,
  isWakeListResponse,
  isWakeRotateSecretResponse,
  type ZbaWakeCreateRequest,
  type ZbaWakeCreateResponse,
  type ZbaWakeDeleteResponse,
  type ZbaWakeEndpointSummary,
  type ZbaWakeListResponse,
  type ZbaWakeRotateSecretResponse,
  type ZbaWakeUpdateRequest,
} from './zba-wakes'
export * from './zba-wakes'
import { newNonce } from '../shared/nonce'
import { isPluginInstallPreview, isPluginSourceDiscovery, type PluginInstallPreview, type PluginPreviewRequest, type PluginSourceDiscovery } from './plugin-import'
import { TaskObservation, type TaskObservationSnapshot } from './task-observation'
import { isMessagingSnapshot, type MessagingCapabilitySnapshot } from './messaging-capabilities'
import { isPluginMetadataFailures, type PluginPackageMetadataFailure } from './plugin-metadata'
import { isOperationFindResult, type OperationFindResult } from './operation-recovery'

export interface ZbaHealth {
  status: string
  ready: boolean
  configured: boolean
  contractVersion: string
  checkedAt: string
}

export interface ZbaComponent {
  id: string
  kind: string
  displayName: string
  state: string
  available: boolean
  reasonCode?: string
  updatedAt?: string
}

export interface ZbaErrorSummary {
  at: string
  scope: string
  code: string
}

export interface ZbaStatus {
  state: string
  ready: boolean
  version: string
  startedAt: string
  updatedAt: string
  configurationVersion?: string
  configurationApplyState: string
  components: ZbaComponent[]
  recentErrors: ZbaErrorSummary[]
}

export interface ZbaMeta {
  contractVersion: string
  serverVersion: string
  authentication: string
  scopes: string[]
  sse: boolean
  mcpManagement: boolean
  dockerManagement: boolean
  maxBodyBytes: number
  instanceId: string
  features: string[]
}

// 以下为 S2 写操作前的 wire 类型；枚举在 zba-1.0 中按数字传输。
export type ZbaTaskState = 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7

export interface ZbaTaskPage {
  items: ZbaTaskSummary[]
  /**
   * 末页没有下一个游标。
   *
   * ZbaJson 用 JsonIgnoreCondition.WhenWritingNull 序列化：null 会被**整段省略**，
   * 所以真实末页是「没有这个字段」，不是 `nextCursor: null`。强制要求它存在
   * 会把合法末页判成 invalid_json（S3-02）。
   */
  nextCursor?: string | null
}

/** 事件环里的一条事件：只带标识/状态/错误码，不带提示词、工具载荷或聊天正文。 */
export interface ZbaEvent {
  sequence: number
  type: string
  at: string
  taskId?: string | null
  state?: string | null
  version?: string | null
  reasonCode?: string | null
}

/**
 * 事件分页。
 *
 * `nextSequence` 是服务端已确认的游标锚点；`resyncRequired` 表示中间有缺口
 * （环淘汰、序号落盘失败、进程重启），必须先整份重读状态，再从记录的锚点补读。
 */
export interface ZbaEventPage {
  items: ZbaEvent[]
  nextSequence: number
  resyncRequired: boolean
  generatedAt: string
}

/**
 * 轨迹节点的形状：只有种类/状态/耗时/工具号/原因码与计数，**不含任何会话内容**。
 */
export interface ZbaTraceNode {
  kind: string
  status: string
  durationMs: number
  toolId?: string | null
  reasonCode?: string | null
  count?: number | null
}

/**
 * 单轮轨迹的只读摘要。
 *
 * 缓存用量是三态：`cachedPromptTokens` 缺失/null 或 `cacheUsageUnknown` 为 true，
 * 都表示供应商没报缓存用量 —— 面板必须显示「未知」而不是 0 命中。
 */
export interface ZbaTraceSummary {
  runId: string
  outcome: string
  startedAt: string
  totalMs: number
  promptTokens: number
  completionTokens: number
  fallbackHops: number
  /** null/缺失 = 供应商没报，不能当成 0 命中。 */
  cachedPromptTokens?: number | null
  cacheWriteTokens?: number | null
  cacheUsageUnknown: boolean
  nodes: ZbaTraceNode[]
}

/** 进程级缓存用量合计：未知轮数独立一列，不能并进 0 命中。 */
export interface ZbaTraceCacheUsage {
  doneTurns: number
  activeTurns: number
  capacity: number
  cachedPromptTokens: number
  cacheWriteTokens: number
  cacheUnknownTurns: number
}

/** 轨迹页数据：最近若干轮的形状 + 进程级合计。 */
export interface ZbaTracePage {
  items: ZbaTraceSummary[]
  cache: ZbaTraceCacheUsage
}

/** 后端安全摘要，不含原始日志自由文本。 */
export interface ZbaRuntimeLogEntry {
  time: number
  level: 'info' | 'warn' | 'error'
  source: string
  message: string
  redacted: boolean
}

export interface ZbaRuntimeLogPage {
  items: ZbaRuntimeLogEntry[]
  capacity: number
}

/** 只含安全日志投影；序号用十进制字符串，避免超过 JS 的安全整数。 */
export interface ZbaRuntimeLogFeedEntry extends ZbaRuntimeLogEntry {
  id: string
  sequence: string
}
export interface ZbaRuntimeLogFeed {
  items: ZbaRuntimeLogFeedEntry[]
  cursor: string
  hasMore: boolean
  capacity: number
  resetReason?: 'expired' | 'restart' | 'ahead' | null
  omittedCount?: number
}

export interface ZbaSessionSummary {
  id: string
  name: string
  backend: string
  current: boolean
  turns: number
  historyChars: number
  createdAt: string
  updatedAt: string
}

export interface ZbaSessionPage {
  items: ZbaSessionSummary[]
  /** 与任务列表同源：末页整段省略该字段。 */
  nextCursor?: string | null
}

export interface ZbaSessionEnsureResult {
  session: ZbaSessionSummary
  created: boolean
}

export interface ZbaTaskListQuery {
  limit?: number
  cursor?: string
}

export interface ZbaTaskAccepted {
  id: string
  state: ZbaTaskState
  acceptedAt: string
}

export interface ZbaTaskSubmission {
  sourceKey: string
  sessionId: string
  prompt: string
  target: 'server'
  timeoutSeconds: number
}

const TASK_FIND_CODES: ZbaTaskFindCode[] = ['found', 'expired', 'accepted_unknown', 'unknown']

export interface ZbaTaskSummary {
  id: string
  state: ZbaTaskState
  target: string
  sessionId: string
  createdAt: string
  updatedAt: string
  durationMs?: number
  toolCalls?: number
  errorCode?: string
  cancellationRequested: boolean
}

export interface ZbaTaskResult {
  id: string
  state: ZbaTaskState
  updatedAt: string
  available: boolean
  reasonCode?: string
  summary?: string
  summaryTruncated: boolean
  summaryChars: number
  toolCalls?: number
  durationMs?: number
  errorCode?: string
}

export type ZbaTaskFindCode = 'found' | 'expired' | 'accepted_unknown' | 'unknown'

export interface ZbaTaskFindResult {
  code: ZbaTaskFindCode
  instanceId: string
  task?: ZbaTaskSummary
  taskId?: string
  acceptedAt?: string
}

export interface ZbaApprovalSummary {
  id: string
  toolId: string
  summary: string
  session: string
  expiresAt: string
  policyVersion: number
  granularity?: string | null
  sessionId?: string | null
  suspensionId?: string | null
  parentSessionId?: string | null
}

export interface ZbaApprovalDecisionResult {
  ok: boolean
  decision: string
  reasonCode: string
}

export interface ZbaTaskCancelResult {
  state: ZbaTaskState
  cancellationRequested: boolean
  outcome: string
}


// ── S2-3 能力管理（manage 契约，枚举按数字传输） ──────────────────────────

export type ZbaManagedKind = 0 | 1 | 2 | 3 | 4
export type ZbaManagedAction = 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8
export type ZbaManagedRuntimeState = 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7
export type ZbaManagedOperationState = 0 | 1 | 2 | 3 | 4 | 5 | 6
export type ZbaManagedResultCode =
  | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8
  | 9 | 10 | 11 | 12 | 13 | 14 | 15 | 16
export type ZbaManagedCommandKind = 'driver' | 'plugin' | 'provider' | 'mcp'

/** 判别键：kind 决定 key 的形状（driver/device 是对象，plugin/provider/mcp 是字符串）。 */
export type ZbaManagedObjectKey =
  | { kind: 'driver'; key: { platformId: string; accountScope: string; instanceId: string } }
  | { kind: 'device'; key: { deviceId: string } }
  | { kind: 'plugin'; key: string }
  | { kind: 'provider'; key: string }
  | { kind: 'mcp'; key: string }

export interface ZbaActionCapability {
  action: ZbaManagedAction
  supported: boolean
  reasonCode: string
}

export interface ZbaManagedDescriptor {
  key: ZbaManagedObjectKey
  displayName: string
  desiredEnabled?: boolean | null
  runtimeState: ZbaManagedRuntimeState
  actions: ZbaActionCapability[]
  credentialConfigured: boolean
  errorCode?: string
  descriptorRevision: string
}

export interface ZbaManagedPage {
  code: ZbaManagedResultCode
  items: ZbaManagedDescriptor[]
  nextCursor?: string | null
  descriptorRevision: string
}

export interface ZbaManagedInspectResult {
  code: ZbaManagedResultCode
  descriptor?: ZbaManagedDescriptor
  messaging?: MessagingCapabilitySnapshot | null
}

export interface ZbaManagedReceipt {
  key: string
  target: ZbaManagedObjectKey
  action: ZbaManagedAction
  descriptorRevision: string
  state: ZbaManagedOperationState
  errorCode?: string
}

export interface ZbaManagedOperationResult {
  code: ZbaManagedResultCode
  replayed: boolean
  receipt?: ZbaManagedReceipt
}

export interface ZbaManagedCancellationResult {
  code: ZbaManagedResultCode
  state: ZbaManagedOperationState
}

export interface ZbaCapabilityListQuery {
  kind?: ZbaManagedKind
  limit?: number
  cursor?: string
}

export type ZbaConfigurationResultCode =
  | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8
  | 9 | 10 | 11 | 12 | 13 | 14 | 15 | 16

export type ZbaConfigurationDecision = 0 | 1
export type ZbaCommitState = 0 | 1 | 2
export type ZbaApplyState = 0 | 1 | 2 | 3 | 4 | 5
export type ZbaApplyStep = 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7
export type ZbaFieldEffect = 0 | 1 | 2 | 3
export type ZbaCredentialSource = 0 | 1 | 2

export interface ZbaSecretMetadata {
  slot: number
  configured: boolean
  source: ZbaCredentialSource
}

export interface ZbaFieldDescriptor {
  id: number
  effect: ZbaFieldEffect
  canClear: boolean
  editable: boolean
  legacyNeedsReview: boolean
}

export type ZbaFieldVisibility = 0 | 1 | 2
export type ZbaUserValueKind = 0 | 1 | 2
export type ZbaConfigurationValueSource = 0 | 1 | 2 | 3 | 4
export type ZbaCredentialBindingState = 0 | 1 | 2 | 3

/**
 * 配置 read 的字段投影（cfg-0.3.3）。
 *
 * `visibility` 决定携带哪个值字段：`0` 隐藏、`1` 可编辑（`value`）、
 * `2` 可改名（`nameRaw`）。`display` 是服务端已脱敏的展示串，永远不是原始值。
 */
export interface ZbaReadField<T = unknown> {
  visibility: ZbaFieldVisibility
  display: string
  rule: ZbaFieldDescriptor
  userMode: ZbaUserValueKind
  effectiveSource: ZbaConfigurationValueSource
  applyState: ZbaApplyState
  value?: T
  nameRaw?: string
}

export interface ZbaPolicyAccountDefault {
  kind: 'accountDefault'
  platformId: string
  accountScope: string
}

export interface ZbaPolicyInstance {
  kind: 'instance'
  key: { platformId: string; accountScope: string; instanceId: string }
}

export type ZbaPolicyTarget = ZbaPolicyAccountDefault | ZbaPolicyInstance

export interface ZbaListRuleValue {
  kind: 0 | 1 | 2
  value: string
}

export interface ZbaActionRuleValue {
  kind: 0 | 1
  actions: string[]
}

export interface ZbaFeatureOverride {
  feature: number
  enabled: boolean
}

export interface ZbaPlatformPolicyEntryView {
  target: ZbaPolicyTarget
  enabled: ZbaReadField<number>
  chatEnabled: ZbaReadField<number>
  groupWhitelist: ZbaReadField<ZbaListRuleValue>
  privateWhitelist: ZbaReadField<ZbaListRuleValue>
  allowedActions: ZbaReadField<ZbaActionRuleValue>
  features: ZbaReadField<ZbaFeatureOverride[]>
}

export interface ZbaPluginConfigurationView {
  key: string
  desiredEnabled: boolean
}

export interface ZbaProviderConfigurationView {
  key: string
  name: ZbaReadField<string>
  baseUrl: ZbaReadField<string>
  modelName: ZbaReadField<string>
  priority: number
  desiredEnabled: boolean
  credential: ZbaCredentialBindingState
  runtimeApplyState: ZbaApplyState
  /** Absent on legacy snapshots: OpenAI Chat Completions remains the default. */
  protocol?: ZbaProviderProtocol
  options?: ZbaProviderOptions | null
  credentialKey?: string | null
  credentialConfigured?: boolean
}

export type ZbaProviderProtocol = 0 | 1 | 2 | 3 | 4 | 5

export interface ZbaProviderModels {
  models: string[]
  errorCode?: string
}

export interface ZbaProviderOptions {
  azureDeployment?: string | null
  azureApiVersion?: string
  anthropicVersion?: string
  timeoutSeconds?: number | null
  /** 开启后 OpenAI 兼容通道带 prompt_cache_key，Anthropic 通道用 cache_control。 */
  promptCache?: boolean
}

export interface ZbaRegisteredConfigurationView {
  plugins: ZbaPluginConfigurationView[]
  providers: ZbaProviderConfigurationView[]
  modelCredentials?: Array<{ key: string; configured: boolean; keyUsable: boolean }>
  conversationProfiles?: ZbaConversationProfileView[]
}

/** `platform` 分区除通用字段外还带策略列表；其余分区只按字段名索引。 */
export interface ZbaPlatformView {
  [key: string]: ZbaReadField
  platformPolicies: ZbaReadField<ZbaPlatformPolicyEntryView[]>
}

export interface ZbaConfigurationView {
  behavior: Record<string, ZbaReadField>
  model: Record<string, ZbaReadField>
  agent: Record<string, ZbaReadField>
  platform: ZbaPlatformView
  voice: Record<string, ZbaReadField>
  music: Record<string, ZbaReadField>
  reporting: Record<string, ZbaReadField>
  registered: ZbaRegisteredConfigurationView
}

export interface ZbaFieldAddress {
  field: number
  object:
    | { kind: 'policy'; target: ZbaPolicyTarget }
    | { kind: 'conversationProfile'; key: ZbaConversationProfileKey }
    | null
}

export interface ZbaConfigurationRuntimeEffect {
  field: ZbaFieldAddress
  state: 'current' | 'restartRequired' | 'applyFailed' | 'unknown'
  restartTarget?: 'botAgent'
}

export interface ZbaConfigurationReadResult {
  code: ZbaConfigurationResultCode
  version: string
  generation: string
  contractRevision: string
  serverUnixSeconds: number
  // view 为 null 时按 wire 约定省略；非空形状已按 cfg-0.3.3 冻结（8 分区）。
  view?: ZbaConfigurationView
  secrets: ZbaSecretMetadata[]
  fields: ZbaFieldDescriptor[]
  latestApplyState: ZbaApplyState
  runtimeEffects?: ZbaConfigurationRuntimeEffect[]
}

/** 0 = 概览投影（隐藏值），1 = 可编辑投影（带 value）。 */
export type ZbaConfigurationReadKind = 0 | 1

export type ZbaSecretSlot = 0 | 1 | 2 | 3 | 4 | 5
export type ZbaSecretEditKind = 0 | 1 | 2

export type ZbaSecretEdit = { kind: ZbaSecretEditKind; value?: string } & (
  | { slot: ZbaSecretSlot; credentialKey?: never }
  | { credentialKey: string; slot?: never }
)

export type ZbaFieldEditKind = 0 | 1 | 2

/** 单个字段的 Keep(0)/Set(1)/Clear(2)；Clear 不带 value。 */
export interface ZbaFieldEdit {
  kind: ZbaFieldEditKind
  value?: unknown
}

export type ZbaPatchSection =
  | 'behavior' | 'model' | 'agent' | 'platform' | 'voice' | 'music' | 'reporting'

/**
 * 已登记对象的改名意图（S4-L1）。
 *
 * 与标量分区不同：供应商改名走 `changes.registered.providers[].changes.nameRaw`，
 * 它的值必须来自 `nameRaw`（真名），**绝不能**用 `display`（服务端已脱敏的
 * 展示串）——那会把「Pri***ry」写回数据库，正是 PNL-11 禁止的回写路径。
 */
export interface ZbaProviderNameEdit {
  key: string
  /** Legacy updates omit operation; 1 creates disabled, 2 deletes. */
  operation?: 0 | 1 | 2
  authorizeEndpoint?: boolean
  /**
   * 六个字段必须**全部**出现：Core 的 ProviderMetadataPatch 是闭合记录
   * （未知字段拒绝、缺字段同样拒绝），只发 nameRaw 会被服务端判成
   * save_2「服务端校验失败」。没改的字段一律用 Keep（kind:0）。
   */
  changes: {
    nameRaw: ZbaFieldEdit
    priority: ZbaFieldEdit
    baseUrl: ZbaFieldEdit
    modelName: ZbaFieldEdit
    enabled: ZbaFieldEdit
    credential: { kind: 0 | 1 | 2 | 3; key?: string }
    protocol?: ZbaFieldEdit
    options?: ZbaFieldEdit
  }
}

/** 一条策略条目写入意图：目标 + 六个字段的完整配置（闭合记录）。 */
export interface ZbaPolicyEdit {
  target: ZbaPolicyTarget
  // Only changed policy rows are sent. Each row preserves all unchanged raw fields.
  configuration: ZbaPolicyConfiguration
}

export interface ZbaPolicyConfiguration {
  enabled: number
  chatEnabled: number
  groupWhitelist: ZbaListRuleValue
  privateWhitelist: ZbaListRuleValue
  allowedActions: ZbaActionRuleValue
  features: ZbaFeatureOverride[]
}

export interface ZbaRegisteredConfigurationPatch {
  plugins: unknown[]
  policies: ZbaPolicyEdit[]
  providers: ZbaProviderNameEdit[]
  conversationProfiles?: ZbaConversationProfileEdit[]
}

export type ZbaConfigurationPatch =
  Partial<Record<ZbaPatchSection, Record<string, ZbaFieldEdit>>>
  & { registered?: ZbaRegisteredConfigurationPatch }

export interface ZbaConfigurationSaveRequest {
  contractRevision: string
  expectedVersion: string
  key: string
  changes: ZbaConfigurationPatch
  secrets: ZbaSecretEdit[]
}

export interface ZbaConfigurationValidationRequest {
  contractRevision: string
  expectedVersion: string
  changes: ZbaConfigurationPatch
  secrets: ZbaSecretEdit[]
}

export interface ZbaManagedValidationResult {
  code: number
  errors: ZbaFieldError[]
}

export interface ZbaApplyStepReport {
  step: ZbaApplyStep
  state: ZbaApplyState
  errorCode?: string
}

export interface ZbaDeviceKeyAssignment {
  inputOrdinal: number
  key: string
}

export interface ZbaConfigurationReceipt {
  key: string
  contractRevision: string
  decision: ZbaConfigurationDecision
  observedVersion: string
  committedVersion?: string
  commitState: ZbaCommitState
  applyState: ZbaApplyState
  steps: ZbaApplyStepReport[]
  deviceKeyAssignments: ZbaDeviceKeyAssignment[]
}

export interface ZbaFieldError {
  address: {
    field: number
    object?: unknown
  }
  code: string
}

export interface ZbaConfigurationSaveResult {
  code: ZbaConfigurationResultCode
  replayed: boolean
  receipt?: ZbaConfigurationReceipt
  currentVersion: string
  errors: ZbaFieldError[]
}

export interface ZbaConfigurationFindResult {
  code: ZbaConfigurationResultCode
  receipt?: ZbaConfigurationReceipt
}

// ── 插件市场（冻结线 wire） ───────────────────────────────────────────────
//
// 与配置面不同，插件市场的写操作自带幂等键：同键重放返回原回执，因此结果
// 未知时一律用 findPluginOperation 核对，绝不换键重提。

export type ZbaPluginSettingType = 'string' | 'boolean' | 'number' | 'secret' | 'select'

export interface ZbaPluginSettingDefinition {
  key: string
  label: string
  type: ZbaPluginSettingType
  defaultValue?: string | null
  required?: boolean
  choices?: string[] | null
  numberConstraints?: PluginSettingNumberConstraints | null
}

export interface ZbaPluginDependency {
  id: string
  version: string
}

export interface ZbaPluginPackageManifest {
  id: string
  version: string
  entryAssembly?: string | null
  entryType?: string | null
  sha256: string
  downloadUrl: string
  apiVersion: number
  targetFramework?: string | null
  runtime?: PythonPluginRuntime | null
  minimumHostVersion?: string | null
  permissions?: string[] | null
  dependencies?: ZbaPluginDependency[] | null
  sharedContracts?: PluginSharedContract[] | null
  data?: PluginPackageData | null
  control?: boolean
  toolApiVersion?: number | null
  configuration?: PluginConfigurationDeclaration | null
  ui?: PluginUiDeclaration | null
  adoption?: 'cold' | 'online' | null
  exclusiveResources?: string[] | null
  settings?: ZbaPluginSettingDefinition[] | null
}

/**
 * 目录/已安装条目。冻结字段是 manifest + 安装状态；展示元数据
 * （name/summary/category/author/tags/repository）是服务端可选附带，出现即
 * 校验类型，缺失时由页面回落到 manifest.id，而不是判成非法响应。
 */
export interface ZbaPluginCatalogItem {
  isCompatible?: boolean
  compatibilityMessage?: string | null
  governance?: PluginGovernance
  installedGovernance?: PluginGovernance
  manifest: ZbaPluginPackageManifest
  previousManifest?: ZbaPluginPackageManifest | null
  pendingManifest?: ZbaPluginPackageManifest | null
  metadata?: PluginPresentationMetadata
  installedVersion?: string | null
  enabled: boolean
  status: string
  restartRequired: boolean
  name?: string
  summary?: string
  category?: string
  author?: string
  tags?: string[] | null
  repository?: string
}

export interface ZbaPluginCatalogQuery {
  q?: string
  category?: string
}

export interface ZbaPluginCatalog {
  metadataFailures?: PluginPackageMetadataFailure[]
  governanceSource?: PluginGovernanceSource
  metadataNotice?: string
  revision: string
  source: string
  trustNotice: string
  categories: string[]
  plugins: ZbaPluginCatalogItem[]
  builtinPlugins?: ZbaBuiltinPlugin[]
}

export interface ZbaPluginSourceResolution {
  manifest: ZbaPluginPackageManifest
  trustNotice: string
}

export interface ZbaInstalledPlugins {
  metadataFailures?: PluginPackageMetadataFailure[]
  governanceSource?: PluginGovernanceSource
  revision: string
  plugins: ZbaPluginCatalogItem[]
  builtinPlugins?: ZbaBuiltinPlugin[]
}

export type ZbaPluginOperationKind = 'install' | 'update' | 'rollback' | 'uninstall'
export type ZbaPluginOperationStatus = 'staged' | 'restart_required' | 'installed' | 'not_installed' | 'reload_required' | 'failed'

export interface ZbaPluginOperation {
  id: string
  pluginId: string
  kind: ZbaPluginOperationKind
  status: ZbaPluginOperationStatus
  restartRequired: boolean
  errorCode?: string
}

/** 变更受理与按幂等键核对共用同一回执形状；revision 是下一次变更的期望代际。 */
export interface ZbaPluginOperationResult {
  operation: ZbaPluginOperation
  revision: string
}

export interface ZbaPluginInstallRequest {
  /** New installs require a server-bound preview; optional only for construction compatibility. */
  previewId?: string
  manifest: ZbaPluginPackageManifest
  expectedRevision: string
  idempotencyKey: string
  /** 字面量 true：没有显式确认信任的请求不该被序列化出来。 */
  trustAcknowledged: true
}

export interface ZbaPluginUpdateRequest {
  /** Optional for legacy receipt callers only; new mutations require a preview. */
  previewId?: string
  manifest: ZbaPluginPackageManifest
  expectedRevision: string
  idempotencyKey: string
  trustAcknowledged: true
}

export interface ZbaPluginUninstallRequest {
  previewId?: string
  trustAcknowledged?: true
  expectedRevision: string
  idempotencyKey: string
}

export interface ZbaPluginSettings {
  revision: string
  schema: ZbaPluginSettingDefinition[]
  values: Record<string, string>
  configuredSecrets: Record<string, boolean>
  restartRequired: boolean
}

/** 0 保留、1 设置、2 删除（删除只对 secret 有意义）。 */
export type ZbaPluginSettingEditKind = 0 | 1 | 2

export interface ZbaPluginSettingEdit {
  key: string
  kind: ZbaPluginSettingEditKind
  value?: string
}

export interface ZbaPluginSettingsSaveRequest {
  expectedRevision: string
  idempotencyKey: string
  edits: ZbaPluginSettingEdit[]
}

export type WorkspaceRoleValue = 0 | 1 | 2 | 3 | 4

export interface ZbaMcpServerView {
  id: string
  enabled: boolean
  source: string
  readOnlyLocked: boolean
  endpoint: string
  allowedTools: string[]
  readOnlyTools: string[]
  callTimeoutSeconds: number
  maxResultBytes: number
  hasAuthToken: boolean
}

export interface ZbaMcpDiscoveredToolView {
  name: string
  qualifiedName: string
  serverId: string
  description: string
  readOnlyHint: boolean
  readOnlyConfirmed: boolean
}

export interface ZbaMcpServersResponse {
  revision: number
  allowPrivate: boolean
  servers: ZbaMcpServerView[]
  discoveredTools: ZbaMcpDiscoveredToolView[]
}

export interface ZbaMcpServerSaveRequest {
  expectedRevision: number
  idempotencyKey: string
  id: string
  enabled: boolean
  endpoint: string
  allowedTools: string[]
  readOnlyTools?: string[]
  callTimeoutSeconds?: number
  maxResultBytes?: number
  authToken?: string | null
  clearAuthToken?: boolean
}

export interface ZbaMcpServerDeleteRequest {
  expectedRevision: number
  idempotencyKey: string
  id: string
}

export interface ZbaMcpServerWriteResult {
  ok: boolean
  replayed: boolean
  reasonCode?: string | null
  snapshot: ZbaMcpServersResponse
}

export interface ZbaMcpServerTestRequest {
  endpoint: string
  id?: string | null
  authToken?: string | null
  callTimeoutSeconds?: number
}

export interface ZbaMcpProbeToolView {
  name: string
  description: string
  readOnlyHint: boolean
}

export interface ZbaMcpServerTestResult {
  ok: boolean
  reasonCode: string
  tools: ZbaMcpProbeToolView[]
}

export interface ZbaMcpReloadResult {
  ok: boolean
  toolCount: number
  snapshot: ZbaMcpServersResponse
}

export interface ZbaAccessRoleItem {
  platformId: string
  accountScope: string
  instanceId: string
  scopeConversationKey?: string | null
  scopeConversationKeyRaw?: string | null
  nativeUserId: string
  nativeUserIdRaw?: string | null
  role: WorkspaceRoleValue
  note?: string | null
  noteRaw?: string | null
}

export interface ZbaAccessRolesResponse {
  revision: number
  masked: boolean
  items: ZbaAccessRoleItem[]
}

export interface ZbaAccessRoleBindingInput {
  platformId: string
  accountScope: string
  instanceId: string
  scopeConversationKey?: string | null
  nativeUserId: string
  role: WorkspaceRoleValue
  note?: string | null
}

export interface ZbaAccessRolesSaveRequest {
  expectedRevision: number
  idempotencyKey: string
  bindings: ZbaAccessRoleBindingInput[]
}

export interface ZbaAccessRolesSaveResult {
  ok: boolean
  replayed: boolean
  reasonCode?: string | null
  snapshot: ZbaAccessRolesResponse
}

export class ZbaRequestError extends Error {
  readonly status: number
  readonly code: string
  readonly reason?: string
  readonly requestId?: string

  constructor(status: number, code: string, message: string, reason?: string, requestId?: string) {
    super(message)
    this.name = 'ZbaRequestError'
    this.status = status
    this.code = code
    this.reason = reason
    this.requestId = requestId
  }
}

export class ZbaNetworkError extends Error {
  readonly detail?: unknown

  constructor(detail?: unknown) {
    super('network_unavailable')
    this.name = 'ZbaNetworkError'
    this.detail = detail
  }
}

export interface ZbaClientOptions {
  baseUrl?: string
  token?: string
  fetchImpl?: typeof fetch
  timeoutMs?: number
}

interface ZbaResponse {
  status: number
  ok: boolean
  headers: Headers
  data: unknown
}

type AuthMode = 'required' | 'none'

/** A transport error may follow a commit; ambiguous responses require an original-key lookup. */
export function classifySubmissionFailure(cause: unknown): 'rejected' | 'unknown' {
  if (!(cause instanceof ZbaRequestError)) return 'unknown'
  if (cause.status >= 500 || (cause.status >= 200 && cause.status < 300)) return 'unknown'
  if (['idempotency_unverifiable', 'invalid_json'].includes(cause.code)) return 'unknown'
  if ([408, 409, 429].includes(cause.status)) return 'unknown'
  return cause.status >= 400 && cause.status < 500 ? 'rejected' : 'unknown'
}

/** Preserve the task API while sharing its admission rules with configuration saves. */
export function classifyTaskSubmitFailure(cause: unknown): 'rejected' | 'unknown' {
  return classifySubmissionFailure(cause)
}

export class ZbaClient {
  readonly baseUrl: string
  /**
   * 本地身份上下文标签：令牌的**单向摘要**。
   *
   * 只用于「同服务 + 同身份」的本地比对（例如锁定后恢复未决提交的只读核对），
   * 不参与鉴权、不进请求、不落存储，也无法从它还原令牌。
   */
  readonly identityLabel: string
  private readonly token: string
  private readonly fetchImpl: typeof fetch
  private readonly timeoutMs: number
  private readonly taskObservation = new TaskObservation()

  /** Safe current-client aggregate; never includes task ids, request keys, or credentials. */
  getTaskObservation(): TaskObservationSnapshot { return this.taskObservation.snapshot() }

  private observeTask(action: (observation: TaskObservation) => void): void {
    try { action(this.taskObservation) }
    catch { this.taskObservation.markFault() } // Measurement failure must not alter a task response.
  }

  constructor(options: ZbaClientOptions = {}) {
    this.baseUrl = (options.baseUrl ?? '/zba/v1').replace(/\/+$/, '')
    this.token = options.token?.trim() ?? ''
    this.identityLabel = digest(this.token)
    this.fetchImpl = options.fetchImpl ?? globalThis.fetch.bind(globalThis)
    this.timeoutMs = options.timeoutMs ?? 10_000
  }

  async health(): Promise<ZbaHealth> {
    const response = await this.fetchJson('/health', { method: 'GET' }, 'none')

    // /health 在 unhealthy 时以 503 返回 ZbaHealth 本体，而不是 error 体；
    // 这是有效的 liveness 结果，不能当成传输失败。
    if (response.ok && isHealth(response.data)) return response.data
    if (response.status === 503 && isHealth(response.data)) return response.data
    if (response.ok) throw this.invalidResponse(response)
    throw this.errorFrom(response)
  }

  meta(): Promise<ZbaMeta> {
    return this.request('/meta', { method: 'GET' }, 'required', isMeta)
  }

  status(): Promise<ZbaStatus> {
    return this.request('/status', { method: 'GET' }, 'required', isStatus)
  }

  /**
   * 读取配置快照。kind=1 返回可编辑投影（字段带 `value`），kind=0 只返回
   * 隐藏投影（字段不带值）。两者都只读；保存走 `/configuration/save`。
   */
  async readConfiguration(kind: ZbaConfigurationReadKind = 1): Promise<ZbaConfigurationReadResult> {
    const result = await this.request('/configuration/read', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ kind })
    }, 'required', isConfigurationReadResult)
    return { ...result, runtimeEffects: parseRuntimeEffects(result.runtimeEffects) }
  }

  private readonly quotaApi = new QuotaApi((path, init, validate) => this.request(path, init, 'required', validate))
  listQuotas(): Promise<ZbaQuotaPage> { return this.quotaApi.listQuotas() }
  saveQuota(request: ZbaQuotaSaveRequest): Promise<ZbaQuotaSaveResult> { return this.quotaApi.saveQuota(request) }
  findQuota(idempotencyKey: string): Promise<ZbaQuotaFindResult> { return this.quotaApi.findQuota(idempotencyKey) }

  listMcpServers(): Promise<ZbaMcpServersResponse> {
    return this.request('/mcp/servers', { method: 'GET' }, 'required', isMcpServersResponse)
  }

  saveMcpServer(request: ZbaMcpServerSaveRequest): Promise<ZbaMcpServerWriteResult> {
    return this.request('/mcp/servers/save', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required', isMcpServerWriteResult)
  }

  deleteMcpServer(request: ZbaMcpServerDeleteRequest): Promise<ZbaMcpServerWriteResult> {
    return this.request('/mcp/servers/delete', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required', isMcpServerWriteResult)
  }

  testMcpServer(request: ZbaMcpServerTestRequest): Promise<ZbaMcpServerTestResult> {
    return this.request('/mcp/servers/test', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required', isMcpServerTestResult)
  }

  reloadMcpServers(): Promise<ZbaMcpReloadResult> {
    return this.request('/mcp/reload', { method: 'POST' }, 'required', isMcpReloadResult)
  }

  listAccessRoles(): Promise<ZbaAccessRolesResponse> {
    return this.request('/permissions/roles', { method: 'GET' }, 'required', isAccessRolesResponse)
  }

  saveAccessRoles(request: ZbaAccessRolesSaveRequest): Promise<ZbaAccessRolesSaveResult> {
    return this.request('/permissions/roles/save', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required', isAccessRolesSaveResult)
  }

  /** Safe evidence only; this lookup never executes or resubmits an operation. */
  findOperation(owner: string, idempotencyKey: string): Promise<OperationFindResult> {
    return this.request('/operations/find', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ owner, idempotencyKey })
    }, 'required', (value): value is OperationFindResult => isOperationFindResult(value)
      && (!value.found || value.receipt.owner === owner))
  }

  /** Discovery uses only the saved provider on the host, never a browser vendor request. */
  providerModels(key: string): Promise<ZbaProviderModels> {
    return this.request(`/providers/${encodeURIComponent(key)}/models`, { method: 'GET' }, 'required', isProviderModels)
  }


  // ── 插件市场（冻结线） ──────────────────────────────────────────────────
  //
  // 三条只读入口（catalog/sources/installed/settings）用 request 的「状态码 →
  // 校验器」顺序；写入口先拿原始 response，因为失败仍可能带回执（幂等冲突/
  // 结果未知），页面必须能分辨「没提交」与「不知道有没有提交」。

  /** 读取市场目录；q/category 为空时不带查询参数。绝不在这里拉取清单里的地址。 */
  pluginCatalog(query: ZbaPluginCatalogQuery = {}): Promise<ZbaPluginCatalog> {
    const params = new URLSearchParams()
    const q = query.q?.trim() ?? ''
    const category = query.category?.trim() ?? ''
    if (q.length > 0) params.set('q', q)
    if (category.length > 0) params.set('category', category)
    const suffix = params.size > 0 ? `?${params.toString()}` : ''
    return this.request(`/plugins/catalog${suffix}`, { method: 'GET' }, 'required', isPluginCatalog)
  }

  /**
   * 解析一个数据源地址（GitHub 仓库或固定版本 Release）为清单。
   *
   * 地址只交给主机解析；浏览器本地只用 githubSourceError 做形状校验，
   * 既不发 fetch 也不把地址拼进任何请求。
   */
  async resolvePluginSource(sourceUrl: string): Promise<ZbaPluginSourceResolution> {
    const response = await this.fetchJson('/plugins/sources/resolve', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ sourceUrl })
    }, 'required')
    if (!response.ok) throw this.errorFrom(response)
    if (!isPluginSourceResolution(response.data)) throw this.invalidResponse(response)
    return response.data
  }

  discoverPluginSource(sourceUrl: string): Promise<PluginSourceDiscovery> {
    return this.request('/plugins/source/discover', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sourceUrl }) }, 'required', isPluginSourceDiscovery)
  }

  previewPlugin(request: PluginPreviewRequest): Promise<PluginInstallPreview> {
    return this.request('/plugins/preview', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request) }, 'required', (value): value is PluginInstallPreview => isPluginInstallPreview(value, isPluginPackageManifest))
  }

  previewPluginLifecycle(request: PluginLifecyclePreviewRequest): Promise<PluginLifecyclePreview> {
    return this.request('/plugins/lifecycle/preview', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request) },
      'required', (value): value is PluginLifecyclePreview => isPluginLifecyclePreview(value, isPluginPackageManifest) && matchesLifecycleSelection(value, request))
  }

  /** 已安装/已暂存插件；与目录同一条目形状，单列出来供页面独立刷新。 */
  installedPlugins(): Promise<ZbaInstalledPlugins> {
    return this.request('/plugins/installed', { method: 'GET' }, 'required', isInstalledPlugins)
  }

  /**
   * 发起一次插件变更（安装/更新/卸载）。
   *
   * 404 plugin_operation_not_found / 409 idempotency_conflict 走 errorFrom，
   * 由调用方按 code 识别（与 managedResultStatus 的既有模式一致）：
   * 前者表示该幂等键从未被受理，后者表示同键换体，都必须人工核对而不是重试。
   */
  installPlugin(request: ZbaPluginInstallRequest): Promise<ZbaPluginOperationResult> {
    return this.mutatePlugin('/plugins/install', {
      previewId: request.previewId,
      manifest: request.manifest,
      expectedRevision: request.expectedRevision,
      idempotencyKey: request.idempotencyKey,
      trustAcknowledged: true
    })
  }

  updatePlugin(request: ZbaPluginUpdateRequest): Promise<ZbaPluginOperationResult> {
    return this.mutatePlugin('/plugins/update', {
      previewId: request.previewId,
      manifest: request.manifest,
      expectedRevision: request.expectedRevision,
      idempotencyKey: request.idempotencyKey,
      trustAcknowledged: true
    })
  }

  rollbackPlugin(request: ZbaPluginUpdateRequest): Promise<ZbaPluginOperationResult> {
    return this.mutatePlugin('/plugins/rollback', { manifest: request.manifest, previewId: request.previewId,
      expectedRevision: request.expectedRevision, idempotencyKey: request.idempotencyKey, trustAcknowledged: true })
  }

  uninstallPlugin(id: string, request: ZbaPluginUninstallRequest): Promise<ZbaPluginOperationResult> {
    return this.mutatePlugin(`/plugins/${encodeURIComponent(id)}/uninstall`, {
      previewId: request.previewId,
      trustAcknowledged: request.trustAcknowledged,
      expectedRevision: request.expectedRevision,
      idempotencyKey: request.idempotencyKey
    })
  }

  /** 按幂等键核对一次插件变更的最终状态（只读，绝不能换键重试）。 */
  pluginOperation(idempotencyKey: string): Promise<ZbaPluginOperationResult> {
    return this.request(`/plugins/operations/${encodeURIComponent(idempotencyKey)}`, { method: 'GET' }, 'required', isPluginOperationResult)
  }

  /** 读取某个插件的声明式设置；密钥只回 configuredSecrets 布尔值。 */
  pluginSettings(id: string): Promise<ZbaPluginSettings> {
    return this.request(`/plugins/${encodeURIComponent(id)}/settings`, { method: 'GET' }, 'required', isPluginSettings)
  }

  /** 写入声明式设置。Keep(0) 表示不动该字段，因此旧值永不回显、也不会被覆盖。 */
  async savePluginSettings(id: string, request: ZbaPluginSettingsSaveRequest): Promise<ZbaPluginSettings> {
    const response = await this.fetchJson(`/plugins/${encodeURIComponent(id)}/settings`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        expectedRevision: request.expectedRevision,
        idempotencyKey: request.idempotencyKey,
        edits: request.edits.map((edit) => edit.kind === 0
          ? { key: edit.key, kind: 0 }
          : { key: edit.key, kind: edit.kind, value: edit.value ?? '' })
      })
    }, 'required')
    if (!response.ok) throw this.errorFrom(response)
    if (!isPluginSettings(response.data)) throw this.invalidResponse(response)
    return response.data
  }

  openPluginUiSession(id: string): Promise<ZbaPluginUiSession> {
    return this.request(`/plugins/${encodeURIComponent(id)}/ui/sessions`, { method: 'POST' }, 'required', isPluginUiSession)
  }

  closePluginUiSession(id: string, sessionId: string): Promise<ZbaPluginUiSessionClosed> {
    return this.request(`/plugins/${encodeURIComponent(id)}/ui/sessions/${encodeURIComponent(sessionId)}`, { method: 'DELETE' }, 'required', isPluginUiSessionClosed)
  }

  previewPluginBundle(manifests: ZbaPluginPackageManifest[]): Promise<ZbaPluginBundlePreview> {
    return this.request('/plugins/bundle/preview', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ manifests }),
    }, 'required', isPluginBundlePreview)
  }

  applyPluginBundle(request: {
    manifests: ZbaPluginPackageManifest[]
    expectedRevision: string
    idempotencyKey: string
    trustAcknowledged: boolean
    previewId?: string | null
  }): Promise<ZbaPluginOperationResult> {
    return this.mutatePlugin('/plugins/bundle/apply', request)
  }

  /** 插件变更的共享发送路径：先验 HTTP 状态，再认回执形状。 */
  private async mutatePlugin(path: string, body: unknown): Promise<ZbaPluginOperationResult> {
    const response = await this.fetchJson(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    }, 'required')
    if (!response.ok) throw this.errorFrom(response)
    if (!isPluginOperationResult(response.data)) throw this.invalidResponse(response)
    return response.data
  }
  /** 只校验、不落盘；需要 admin（路由 scope 为 Admin）。 */
  async validateConfiguration(request: ZbaConfigurationValidationRequest): Promise<ZbaManagedValidationResult> {
    const response = await this.fetchJson('/capabilities/validate', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required')
    // 版本冲突/校验失败以 409/400 返回，但 body 仍是结果对象而不是 error 体。
    // 与其它 managed 接口一致：业务码必须与 HTTP 状态构成契约配对，否则不具权威性。
    if (isManagedValidationResult(response.data)
      && managedResultStatus(response.data.code as ZbaManagedResultCode) === response.status) return response.data
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 整批保存；同一个 key + 同一个请求体重放会返回 replayed=true 的原回执。 */
  async saveConfiguration(request: ZbaConfigurationSaveRequest): Promise<ZbaConfigurationSaveResult> {
    const response = await this.fetchJson('/configuration/save', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required')
    if (isConfigurationSaveResult(response.data)
      && configurationResultStatus(response.data.code) === response.status) return response.data
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 按操作键核对一次提交的最终状态；NotFound(14) 表示同代际内没有该回执。 */
  async findConfiguration(key: string): Promise<ZbaConfigurationFindResult> {
    const response = await this.fetchJson('/configuration/find', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ key })
    }, 'required')
    // 与保存一样：只有状态码与业务码构成契约上的配对，这次核对才具权威性。
    // HTTP 503 上带 code 14 这类矛盾响应既不是“没有回执”，也不是可靠失败，
    // 不能据此断言提交没有落盘；抛出错误让页面保留操作键与未知态。
    if (isConfigurationFindResult(response.data)
      && configurationResultStatus(response.data.code) === response.status) return response.data
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

/**
   * 能力目录（分页）。游标是后端签发的不透明令牌（Base64URL 无填充 + '.' + 签名），
   * 客户端只负责原样回传；翻页失败就抛真实错误，由页面显示，不重试、不改写。
   */
  async listCapabilities(query: ZbaCapabilityListQuery = {}): Promise<ZbaManagedPage> {
    const params = new URLSearchParams()
    if (query.kind !== undefined) params.set('kind', String(query.kind))
    if (query.limit !== undefined) params.set('limit', String(query.limit))
    if (query.cursor !== undefined) params.set('cursor', query.cursor)
    const suffix = params.size > 0 ? `?${params.toString()}` : ''
    const response = await this.fetchJson(`/capabilities${suffix}`, { method: 'GET' }, 'required')
    if (isManagedPage(response.data) && managedResultStatus(response.data.code) === response.status) return response.data
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 单个能力的描述符；NotFound(2) 以 404 返回，仍是可解释结果。 */
  async inspectCapability(key: ZbaManagedObjectKey): Promise<ZbaManagedInspectResult> {
    const response = await this.fetchJson('/capabilities/inspect', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ key })
    }, 'required')
    if (isManagedInspectResult(response.data) && managedResultStatus(response.data.code) === response.status) {
      return response.data
    }
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 执行一个受支持的管理动作；operation key 由 mg1 生成，回执用于核对。 */
  async executeCapability(request: {
    contractRevision: string
    expectedDescriptorRevision: string
    key: string
    command: unknown
  }): Promise<ZbaManagedOperationResult> {
    const response = await this.fetchJson('/capabilities/execute', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request)
    }, 'required')
    if (isManagedOperationResult(response.data) && managedResultStatus(response.data.code) === response.status) {
      return response.data
    }
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 按 operation key 核对动作结果（只读）。 */
  async queryCapability(key: string): Promise<ZbaManagedOperationResult> {
    const response = await this.fetchJson('/capabilities/query', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(key)
    }, 'required')
    if (isManagedOperationResult(response.data) && managedResultStatus(response.data.code) === response.status) {
      return response.data
    }
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 请求取消一个管理动作；返回的状态是服务端真实状态，不是“已取消”。 */
  async cancelCapability(key: string): Promise<ZbaManagedCancellationResult> {
    const response = await this.fetchJson('/capabilities/cancel', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(key)
    }, 'required')
    if (isManagedCancellationResult(response.data) && managedResultStatus(response.data.code) === response.status) {
      return response.data
    }
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  // ── S3：Agent 会话 ───────────────────────────────────────────────────────

  /** 列出某个来源下已存在的 server 会话。 */
  async listSessions(sourceKey: string, limit = 50): Promise<ZbaSessionPage> {
    const params = new URLSearchParams({ sourceKey, limit: String(limit) })
    const response = await this.fetchJson(`/sessions?${params.toString()}`, { method: 'GET' }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (isSessionPage(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  /**
   * 确保来源下存在一个当前 server 会话。
   *
   * 提交任务前必须先有会话：后端对不存在的 sessionId 直接 404 session_not_found，
   * 不会替你新建。这里是唯一被允许的“顺带创建”入口。
   */
  async ensureSession(sourceKey: string): Promise<ZbaSessionEnsureResult> {
    const response = await this.fetchJson('/sessions/ensure', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ sourceKey })
    }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (isSessionEnsureResult(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  // ── S3：Agent 任务 ───────────────────────────────────────────────────────

  /** 任务列表（分页）。游标由后端签发，客户端只原样回传。 */
  async listTasks(query: ZbaTaskListQuery = {}): Promise<ZbaTaskPage> {
    const params = new URLSearchParams()
    if (query.limit !== undefined) params.set('limit', String(query.limit))
    if (query.cursor !== undefined) params.set('cursor', query.cursor)
    const suffix = params.size > 0 ? `?${params.toString()}` : ''
    const response = await this.fetchJson(`/tasks${suffix}`, { method: 'GET' }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (isTaskPage(response.data)) {
      const page = response.data
      this.observeTask(observation => { for (const task of page.items) observation.observe(task.id, task.state) })
      return page
    }
    throw this.invalidResponse(response)
  }

  /**
   * 提交任务。幂等键由调用方持有：同键重复提交不会产生第二个任务，
   * 结果未知时用它 /tasks/find 核对，而不是换键重提。
   */
  async submitTask(request: ZbaTaskSubmission, idempotencyKey: string): Promise<ZbaTaskAccepted> {
    let attempt: number | null = null
    this.observeTask(observation => { attempt = observation.begin(idempotencyKey) })
    try {
      const response = await this.fetchJson('/tasks', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
        body: JSON.stringify(request)
      }, 'required')
      if (!response.ok) throw this.errorFrom(response)
      if (!isTaskAccepted(response.data)) throw this.invalidResponse(response)
      const accepted = response.data
      this.observeTask(observation => observation.accepted(attempt, accepted.id, accepted.state))
      return accepted
    } catch (cause) {
      this.observeTask(observation => observation.failed(attempt, classifyTaskSubmitFailure(cause)))
      throw cause
    }
  }

  /** 按幂等键核对提交结果：found / expired / accepted_unknown / unknown。 */
  async findTask(key: string): Promise<ZbaTaskFindResult> {
    const response = await this.fetchJson('/tasks/find', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ key })
    }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (isTaskFindResult(response.data)) {
      const result = response.data
      if (result.code === 'found' && result.task) {
        const task = result.task
        this.observeTask(observation => observation.found(key, task.id, task.state))
      }
      return result
    }
    throw this.invalidResponse(response)
  }

  /** 单个任务当前状态；404 是可解释结果（任务不存在）。 */
  async getTask(id: string): Promise<ZbaTaskSummary | null> {
    const response = await this.fetchJson(`/tasks/${encodeURIComponent(id)}`, { method: 'GET' })
    if (response.status === 200 && isTaskSummary(response.data)) {
      const task = response.data
      this.observeTask(observation => observation.observe(task.id, task.state))
      return task
    }
    if (response.status === 404 && isTaskNotFound(response.data)) {
      this.observeTask(observation => observation.unavailable(id))
      return null
    }
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 有界结果摘要；admin 路由，不可用时 available=false 并给出 reasonCode。 */
  async getTaskResult(id: string): Promise<ZbaTaskResult | null> {
    const response = await this.fetchJson(`/tasks/${encodeURIComponent(id)}/result`, { method: 'GET' })
    if (response.status === 200 && isTaskResult(response.data)) return response.data
    if (response.status === 404 && isTaskNotFound(response.data)) return null
    if (!response.ok) throw this.errorFrom(response)
    throw this.invalidResponse(response)
  }

  /** 请求取消：返回服务端真实状态，不把“已请求”写成“已取消”。 */
  async cancelTask(id: string): Promise<ZbaTaskCancelResult> {
    const response = await this.fetchJson(`/tasks/${encodeURIComponent(id)}/cancel`, { method: 'POST' }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (isTaskCancelResult(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  // ── S3：审批 ────────────────────────────────────────────────────────────

  /** 待审批列表（已脱敏摘要，不含工具载荷）。 */
  async listApprovals(): Promise<ZbaApprovalSummary[]> {
    const response = await this.fetchJson('/approvals', { method: 'GET' }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (!isApprovalList(response.data)) throw this.invalidResponse(response)
    return Array.isArray(response.data) ? response.data : response.data.items
  }

  /** 批准或拒绝一次待审批请求；拒绝与过期都不能当作已执行。 */
  async decideApproval(id: string, approve: boolean): Promise<ZbaApprovalDecisionResult> {
    const response = await this.fetchJson(`/approvals/${encodeURIComponent(id)}/decide`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ approve })
    }, 'required')
    // 先验 HTTP 状态再认成功体：5xx/4xx 的错误体即使长得像成功回包也不能算受理。
    if (!response.ok) throw this.errorFrom(response)
    if (isApprovalDecisionResult(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  /**
   * 读取 after 之后的有序事件。
   *
   * 事件只是**失效通知**：不携带结果，也不能当作状态。客户端据此重读对应资源，
   * 最终状态以资源读取为准。resyncRequired=true 表示中间有缺口，必须整份重读。
   */
  async listEvents(after: number, limit = 100): Promise<ZbaEventPage> {
    const params = new URLSearchParams({ after: String(after), limit: String(limit) })
    const response = await this.fetchJson(`/events?${params.toString()}`, { method: 'GET' }, 'required')
    if (!response.ok) throw this.errorFrom(response)
    if (isEventPage(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  /**
   * 读取最近若干轮的轨迹形状与进程级缓存用量。
   *
   * 只读端点 `GET /zba/v1/traces?limit=N`：后端刻意不接受会话过滤参数，
   * 返回里也没有会话 key、消息正文或工具载荷 —— 页面只展示形状。
   */
  async listRuntimeLogs(limit = 200): Promise<ZbaRuntimeLogPage> {
    const params = new URLSearchParams({ limit: String(limit) })
    const response = await this.fetchJson(`/logs?${params.toString()}`, { method: 'GET' }, 'required')
    if (!response.ok) throw this.errorFrom(response)
    if (isRuntimeLogPage(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  async listRuntimeLogFeed(cursor?: string, signal?: AbortSignal): Promise<ZbaRuntimeLogFeed> {
    const query = cursor === undefined ? '' : '?cursor=' + encodeURIComponent(cursor)
    const response = await this.fetchJson('/logs/feed' + query, { method: 'GET', signal })
    if (!response.ok) throw this.errorFrom(response)
    const feed = response.data
    if (!isRuntimeLogFeed(feed) || (feed.hasMore && feed.cursor === cursor)) throw this.invalidResponse(response)
    return {
      capacity: feed.capacity, cursor: feed.cursor, hasMore: feed.hasMore,
      items: feed.items.map(({ id, sequence, time, level, source, message, redacted }) => ({ id, sequence, time, level, source, message, redacted })),
      ...(feed.resetReason ? { resetReason: feed.resetReason } : {}),
      ...(feed.omittedCount === undefined ? {} : { omittedCount: feed.omittedCount })
    }
  }

  async listTraces(limit = 20): Promise<ZbaTracePage> {
    const params = new URLSearchParams({ limit: String(limit) })
    const response = await this.fetchJson(`/traces?${params.toString()}`, { method: 'GET' }, 'required')
    if (!response.ok) throw this.errorFrom(response)
    if (isTracePage(response.data)) return response.data
    throw this.invalidResponse(response)
  }

  // ── Phase 5：定时提醒、个人待办与个人工作台 ────────────────────────────────────

  listScheduledJobs(): Promise<ZbaSchedulerJobsResponse> {
    return this.request('/scheduler/jobs', { method: 'GET' }, 'required', isSchedulerJobsResponse)
  }

  saveScheduledJob(req: ZbaSchedulerSaveRequest): Promise<ZbaSchedulerWriteResult> {
    return this.request('/scheduler/save', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isSchedulerWriteResult)
  }

  deleteScheduledJob(req: ZbaSchedulerDeleteRequest): Promise<ZbaSchedulerWriteResult> {
    return this.request('/scheduler/delete', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isSchedulerWriteResult)
  }

  listScheduledRuns(req: ZbaSchedulerRunsRequest = {}): Promise<ZbaSchedulerRunsResponse> {
    return this.request('/scheduler/runs', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isSchedulerRunsResponse)
  }

  listPersonalTodos(): Promise<ZbaPersonalTodosResponse> {
    return this.request('/todos', { method: 'GET' }, 'required', isPersonalTodosResponse)
  }

  savePersonalTodo(req: ZbaPersonalTodoSaveRequest): Promise<ZbaPersonalTodoWriteResult> {
    return this.request('/todos/save', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isPersonalTodoWriteResult)
  }

  deletePersonalTodo(req: ZbaPersonalTodoDeleteRequest): Promise<ZbaPersonalTodoWriteResult> {
    return this.request('/todos/delete', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isPersonalTodoWriteResult)
  }

  readWorkspaceMessages(): Promise<ZbaWorkspaceMessagesResponse> {
    return this.request('/workspace/messages', { method: 'GET' }, 'required', isWorkspaceMessagesResponse)
  }

  sendWorkspaceMessage(req: ZbaWorkspaceSendRequest): Promise<ZbaWorkspaceSendResult> {
    return this.request('/workspace/messages/send', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isWorkspaceSendResult, 90_000)
  }

  clearWorkspaceMessages(): Promise<ZbaWorkspaceClearResult> {
    return this.request('/workspace/messages/clear', { method: 'POST' }, 'required', isWorkspaceClearResult)
  }

  readWorkspaceIdentity(): Promise<ZbaWorkspaceIdentityResponse> {
    return this.request('/workspace/identity', { method: 'GET' }, 'required', isWorkspaceIdentityResponse)
  }

  toggleWorkspaceIdentity(req: ZbaWorkspaceIdentityToggleRequest): Promise<ZbaWorkspaceIdentityResponse> {
    return this.request('/workspace/identity/toggle', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    }, 'required', isWorkspaceIdentityResponse)
  }

  // ── Phase C：WorkConsole 持久 Agent Session、Queue、Rollout、Search 与 Subagent ──

  listAgentSessions(opts: { scopeKind?: string; scopeKey?: string; includeArchived?: boolean; limit?: number } = {}): Promise<ZbaAgentSessionPage> {
    const params = new URLSearchParams()
    if (opts.scopeKind !== undefined) params.set('scopeKind', opts.scopeKind)
    if (opts.scopeKey !== undefined) params.set('scopeKey', opts.scopeKey)
    if (opts.includeArchived !== undefined) params.set('includeArchived', String(opts.includeArchived))
    if (opts.limit !== undefined) params.set('limit', String(opts.limit))
    const suffix = params.size > 0 ? `?${params.toString()}` : ''
    return this.request(`/agent/sessions${suffix}`, { method: 'GET' }, 'required', isAgentSessionPage)
  }

  createAgentSession(req: ZbaAgentSessionCreateRequest = {}, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentSessionSummary> {
    return this.request('/agent/sessions', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(req),
    }, 'required', isAgentSessionSummary)
  }

  searchAgentSessions(req: ZbaAgentSearchRequest): Promise<ZbaAgentSearchResponse> {
    return this.request('/agent/sessions/search', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(req),
    }, 'required', isAgentSearchResponse)
  }

  promptAgentSession(sessionId: string, text: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentActionResult> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/prompt`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ text }),
    }, 'required', isAgentActionResult, 90_000)
  }

  listAgentInputs(sessionId: string): Promise<ZbaAgentInputListResponse> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/inputs`, { method: 'GET' }, 'required', isAgentInputListResponse)
  }

  enqueueAgentInput(sessionId: string, req: ZbaAgentInputRequest, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentActionResult> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/inputs`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(req),
    }, 'required', isAgentActionResult, 90_000)
  }

  updateAgentInput(
    sessionId: string,
    inputId: string,
    req: ZbaAgentInputUpdateRequest,
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaAgentInputListResponse> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/inputs/${encodeURIComponent(inputId)}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(req),
    }, 'required', isAgentInputListResponse)
  }

  reorderAgentInputs(
    sessionId: string,
    orderedInputIds: string[],
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaAgentInputListResponse> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/inputs/reorder`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ orderedInputIds }),
    }, 'required', isAgentInputListResponse)
  }

  deleteAgentInput(sessionId: string, inputId: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentInputListResponse> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/inputs/${encodeURIComponent(inputId)}`, {
      method: 'DELETE',
      headers: { 'Idempotency-Key': idempotencyKey },
    }, 'required', isAgentInputListResponse)
  }

  continueAgentSession(sessionId: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentActionResult> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/continue`, {
      method: 'POST',
      headers: { 'Idempotency-Key': idempotencyKey },
    }, 'required', isAgentActionResult, 90_000)
  }

  stopAgentSession(sessionId: string, reasonCode?: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentActionResult> {
    const hasReason = typeof reasonCode === 'string' && reasonCode.length > 0
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/stop`, {
      method: 'POST',
      headers: hasReason
        ? { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey }
        : { 'Idempotency-Key': idempotencyKey },
      ...(hasReason ? { body: JSON.stringify({ reasonCode }) } : {}),
    }, 'required', isAgentActionResult)
  }

  compactAgentSession(sessionId: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentRolloutEntryView> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/compact`, {
      method: 'POST',
      headers: { 'Idempotency-Key': idempotencyKey },
    }, 'required', isAgentRolloutEntryView)
  }

  forkAgentSession(
    sessionId: string,
    req: ZbaAgentForkRequest = {},
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaAgentSessionSummary> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/fork`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(req),
    }, 'required', isAgentSessionSummary)
  }

  archiveAgentSession(sessionId: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentSessionSummary> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/archive`, {
      method: 'POST',
      headers: { 'Idempotency-Key': idempotencyKey },
    }, 'required', isAgentSessionSummary)
  }

  restoreAgentSession(sessionId: string, idempotencyKey = `ag-${newNonce()}`): Promise<ZbaAgentSessionSummary> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/restore`, {
      method: 'POST',
      headers: { 'Idempotency-Key': idempotencyKey },
    }, 'required', isAgentSessionSummary)
  }

  updateAgentSessionApprovalMode(
    sessionId: string,
    approvalMode: ZbaWorkspaceApprovalMode | string,
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaAgentSessionSummary> {
    const body: ZbaAgentApprovalModeRequest = { approvalMode }
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/approval-mode`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(body),
    }, 'required', isAgentSessionSummary)
  }

  updateWorkspaceDefaultApprovalMode(
    approvalMode: ZbaWorkspaceApprovalMode | string,
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaWorkspaceApprovalDefaultResponse> {
    const body: ZbaAgentApprovalModeRequest = { approvalMode }
    return this.request('/agent/sessions/default-approval-mode', {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(body),
    }, 'required', isWorkspaceApprovalDefaultResponse)
  }

  readAgentRollout(
    sessionId: string,
    opts: { epoch?: number; beforeSeq?: number; limit?: number } = {}
  ): Promise<ZbaAgentRolloutPage> {
    const params = new URLSearchParams()
    if (opts.epoch !== undefined) params.set('epoch', String(opts.epoch))
    if (opts.beforeSeq !== undefined) params.set('beforeSeq', String(opts.beforeSeq))
    if (opts.limit !== undefined) params.set('limit', String(opts.limit))
    const suffix = params.size > 0 ? `?${params.toString()}` : ''
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/rollout${suffix}`, { method: 'GET' }, 'required', isAgentRolloutPage)
  }

  listAgentAttempts(sessionId: string, limit = 50): Promise<ZbaAgentAttemptPage> {
    const params = new URLSearchParams({ limit: String(limit) })
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/attempts?${params.toString()}`, { method: 'GET' }, 'required', isAgentAttemptPage)
  }

  listAgentSubagents(sessionId: string, includeArchived = false): Promise<ZbaSubagentListResponse> {
    const params = new URLSearchParams({ includeArchived: String(includeArchived) })
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/subagents?${params.toString()}`, { method: 'GET' }, 'required', isSubagentListResponse)
  }

  controlAgentSubagent(
    sessionId: string,
    childId: string,
    req: ZbaSubagentControlRequest,
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaSubagentControlResult> {
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/subagents/${encodeURIComponent(childId)}/control`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(req),
    }, 'required', isSubagentControlResult)
  }

  listAgentDirectories(targetId?: string, path?: string): Promise<ZbaAgentDirectoryListResponse> {
    const params = new URLSearchParams()
    const trimmedTarget = typeof targetId === 'string' ? targetId.trim() : ''
    const trimmedPath = typeof path === 'string' ? path.trim() : ''
    if (trimmedTarget.length > 0) params.set('targetId', trimmedTarget)
    if (trimmedPath.length > 0) params.set('path', trimmedPath)
    const suffix = params.size > 0 ? `?${params.toString()}` : ''
    return this.request(`/agent/directories${suffix}`, { method: 'GET' }, 'required', isAgentDirectoryListResponse)
  }

  updateAgentSessionTarget(
    sessionId: string,
    req: { targetId: string; cwd?: string | null },
    idempotencyKey = `ag-${newNonce()}`
  ): Promise<ZbaAgentSessionSummary> {
    const body: ZbaAgentSessionTargetRequest = {
      targetId: req.targetId,
      cwd: req.cwd ?? '',
    }
    return this.request(`/agent/sessions/${encodeURIComponent(sessionId)}/target`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(body),
    }, 'required', isAgentSessionSummary)
  }

  /**
   * 通过 Bearer 请求头建立 Agent 实时流 SSE 响应，严禁把令牌放进 URL Query 或使用 EventSource。
   */
  openAgentSessionStreamResponse(
    sessionId: string,
    afterSeq: number,
    signal: AbortSignal,
    streamEpoch?: string | null
  ): Promise<Response> {
    const safeAfter = Number.isFinite(afterSeq) && afterSeq > 0 ? Math.floor(afterSeq) : 0
    const headers = new Headers({ Accept: 'text/event-stream' })
    if (this.token.length > 0) {
      headers.set('Authorization', `Bearer ${this.token}`)
    }
    const epochQuery = safeAfter > 0 && typeof streamEpoch === 'string' && streamEpoch.length > 0
      ? `&epoch=${encodeURIComponent(streamEpoch)}`
      : ''
    const url = `${this.baseUrl}/agent/sessions/${encodeURIComponent(sessionId)}/stream?afterSeq=${safeAfter}${epochQuery}`
    return this.fetchImpl(url, {
      method: 'GET',
      headers,
      signal,
      cache: 'no-store',
    })
  }

  /** ZbaScope.Read：只读态也可安全获取总特性开关与节点在线摘要。 */
  listExecutionNodes(): Promise<ZbaExecutionNodeListResponse> {
    return this.request('/execution-nodes', { method: 'GET' }, 'required', isExecutionNodeListResponse)
  }

  createExecutionNodePairing(
    req: ZbaExecutionNodePairingRequest,
    idempotencyKey = `en-${newNonce()}`
  ): Promise<ZbaExecutionNodePairingResponse> {
    return this.request('/execution-nodes/pairings', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ ...req, idempotencyKey: req.idempotencyKey ?? idempotencyKey }),
    }, 'required', isExecutionNodePairingResponse)
  }

  updateExecutionNode(
    nodeId: string,
    req: ZbaExecutionNodePatchRequest,
    idempotencyKey = `en-${newNonce()}`
  ): Promise<ZbaExecutionNodeSummary> {
    return this.request(`/execution-nodes/${encodeURIComponent(nodeId)}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ ...req, idempotencyKey: req.idempotencyKey ?? idempotencyKey }),
    }, 'required', isExecutionNodeSummary)
  }

  killExecutionNode(
    nodeId: string,
    reasonCode?: string,
    idempotencyKey = `en-${newNonce()}`
  ): Promise<ZbaExecutionNodeKillResponse> {
    const hasReason = typeof reasonCode === 'string' && reasonCode.length > 0
    return this.request(`/execution-nodes/${encodeURIComponent(nodeId)}/kill`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(hasReason ? { reasonCode, idempotencyKey } : { idempotencyKey }),
    }, 'required', isExecutionNodeKillResponse)
  }

  killAllExecutionNodes(
    reasonCode?: string,
    idempotencyKey = `en-${newNonce()}`
  ): Promise<ZbaExecutionNodeKillResponse> {
    const hasReason = typeof reasonCode === 'string' && reasonCode.length > 0
    return this.request('/execution-nodes/kill-all', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify(hasReason ? { reasonCode, idempotencyKey } : { idempotencyKey }),
    }, 'required', isExecutionNodeKillResponse)
  }

  /** ZbaScope.Admin：只读态严禁调用，以免触发 403 并污染错误处理流程。 */
  listWakes(targetSessionId?: string): Promise<ZbaWakeListResponse> {
    const trimmed = typeof targetSessionId === 'string' ? targetSessionId.trim() : ''
    const suffix = trimmed.length > 0 ? `?${new URLSearchParams({ targetSessionId: trimmed }).toString()}` : ''
    return this.request(`/wakes${suffix}`, { method: 'GET' }, 'required', isWakeListResponse)
  }

  createWake(
    req: ZbaWakeCreateRequest,
    idempotencyKey = `wk-${newNonce()}`
  ): Promise<ZbaWakeCreateResponse> {
    return this.request('/wakes', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ ...req, idempotencyKey: req.idempotencyKey ?? idempotencyKey }),
    }, 'required', isWakeCreateResponse)
  }

  updateWake(
    endpointId: string,
    req: ZbaWakeUpdateRequest,
    idempotencyKey = `wk-${newNonce()}`
  ): Promise<ZbaWakeEndpointSummary> {
    return this.request(`/wakes/${encodeURIComponent(endpointId)}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ ...req, idempotencyKey: req.idempotencyKey ?? idempotencyKey }),
    }, 'required', isWakeEndpointSummary)
  }

  deleteWake(
    endpointId: string,
    idempotencyKey = `wk-${newNonce()}`
  ): Promise<ZbaWakeDeleteResponse> {
    return this.request(`/wakes/${encodeURIComponent(endpointId)}`, {
      method: 'DELETE',
      headers: { 'Idempotency-Key': idempotencyKey },
    }, 'required', isWakeDeleteResponse)
  }

  rotateWakeSecret(
    endpointId: string,
    idempotencyKey = `wk-${newNonce()}`
  ): Promise<ZbaWakeRotateSecretResponse> {
    return this.request(`/wakes/${encodeURIComponent(endpointId)}/rotate-secret`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey },
      body: JSON.stringify({ idempotencyKey }),
    }, 'required', isWakeRotateSecretResponse)
  }

  /**
   * 只读地确认当前 Bearer 是否具备 admin 角色：

   * GET /tasks/{id}/result 是 admin 路由；admin 对不存在的 id 得到 404 task_not_found，
   * read 得到 403 forbidden。不使用任何写请求试探权限。
   *
   * 404 必须带 task_not_found 才算“路由可达且已授权”；代理误配/旧版本返回的
   * 其它 404 不能把只读令牌误显示为管理员。
   */
  async checkAdmin(useControlRecovery = false): Promise<boolean> {
    if (useControlRecovery) {
      try {
        await this.findOperation('control.permission-check', 'control-permission-check')
        return true
      } catch (cause) {
        if (cause instanceof ZbaRequestError && cause.status === 403) return false
        throw cause
      }
    }
    const response = await this.fetchJson('/tasks/s1-permission-check/result', { method: 'GET' })
    if (response.status === 403) return false

    if (response.status === 200) {
      if (isRecord(response.data) && typeof response.data.id === 'string' && typeof response.data.state === 'number') {
        return true
      }
      throw this.invalidResponse(response)
    }

    if (response.status === 404 && isTaskNotFound(response.data)) return true
    throw this.errorFrom(response)
  }

  private async request<T>(
    path: string,
    init: RequestInit,
    auth: AuthMode,
    decode: (value: unknown) => value is T,
    timeoutMs?: number
  ): Promise<T> {
    const response = await this.fetchJson(path, init, auth, timeoutMs)
    if (!response.ok) throw this.errorFrom(response)
    if (!decode(response.data)) throw this.invalidResponse(response)
    return response.data
  }

  /**
   * 一个 deadline 覆盖「等响应头 + 读完整响应体」。
   *
   * fetch 返回 Response 只代表 headers 已到；慢速/截断 body 仍然可以让
   * response.text() 无限挂起。这里用同一个 AbortController 和 Promise.race
   * 兜住两段，并在 finally 里清 timer。deadline 先赢时 work 仍可能稍后拒绝，
   * 用 catch 吞掉，避免未处理拒绝。
   */
  private async fetchJson(
    path: string,
    init: RequestInit,
    auth: AuthMode = 'required',
    timeoutMs?: number
  ): Promise<ZbaResponse> {
    const headers = new Headers(init.headers)
    headers.set('Accept', 'application/json')
    if (auth === 'required' && this.token.length > 0) {
      headers.set('Authorization', `Bearer ${this.token}`)
    }

    const controller = new AbortController()
    const callerSignal = init.signal
    if (callerSignal?.aborted) throw new ZbaNetworkError('aborted')
    let cancelRequest: (() => void) | undefined
    const cancelled = new Promise<never>((_, reject) => {
      cancelRequest = () => {
        controller.abort(callerSignal?.reason)
        reject(new ZbaNetworkError('aborted'))
      }
      callerSignal?.addEventListener('abort', cancelRequest, { once: true })
    })
    let timer: ReturnType<typeof setTimeout> | undefined
    const effectiveTimeoutMs = timeoutMs ?? this.timeoutMs
    const deadline = new Promise<never>((_, reject) => {
      timer = setTimeout(() => {
        controller.abort()
        reject(new ZbaNetworkError('timeout'))
      }, effectiveTimeoutMs)
    })

    const work = (async (): Promise<ZbaResponse> => {
      const response = await this.fetchImpl(`${this.baseUrl}${path}`, {
        ...init,
        headers,
        signal: controller.signal
      })
      let text: string
      try {
        text = await response.text()
      } catch (error) {
        throw new ZbaNetworkError(error)
      }
      return {
        status: response.status,
        ok: response.ok,
        headers: response.headers,
        data: parseJson(text)
      }
    })()

    try {
      return await Promise.race([work, deadline, cancelled])
    } catch (error) {
      if (error instanceof ZbaNetworkError) throw error
      throw new ZbaNetworkError(error)
    } finally {
      if (timer !== undefined) clearTimeout(timer)
      if (cancelRequest) callerSignal?.removeEventListener('abort', cancelRequest)
      work.catch(() => undefined)
    }
  }

  private invalidResponse(response: ZbaResponse): ZbaRequestError {
    return new ZbaRequestError(
      response.status,
      'invalid_json',
      'ZBA 响应格式无效。',
      undefined,
      response.headers.get('X-Request-Id') ?? undefined
    )
  }

  private errorFrom(response: ZbaResponse): ZbaRequestError {
    const error = isRecord(response.data) && isRecord(response.data.error) ? response.data.error : null
    const code = typeof error?.code === 'string' ? error.code : 'http_error'
    const message = typeof error?.message === 'string'
      ? error.message
      : `ZBA 返回 HTTP ${response.status}。`
    const reason = typeof error?.reason === 'string' ? error.reason : undefined
    const requestId = response.headers.get('X-Request-Id') ?? undefined
    return new ZbaRequestError(response.status, code, message, reason, requestId)
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

/**
 * 令牌 → 本地身份标签。
 *
 * FNV-1a 32 位双通道：不是密码学哈希，也不需要是——它只在本机内存里做
 * 「这两个会话是不是同一个身份」的判断，从不外发、从不落盘。空令牌得到固定
 * 标签，未连接时不会误配到任何真实会话。
 */
function digest(value: string): string {
  if (value.length === 0) return 'anonymous'
  let h1 = 0x811c9dc5
  let h2 = 0x01000193
  for (let index = 0; index < value.length; index += 1) {
    const code = value.charCodeAt(index)
    h1 ^= code
    h1 = Math.imul(h1, 0x01000193) >>> 0
    h2 = (Math.imul(h2 ^ code, 0x85ebca6b) + index) >>> 0
  }
  return h1.toString(16).padStart(8, '0') + h2.toString(16).padStart(8, '0')
}

function isTaskNotFound(value: unknown): boolean {
  return isRecord(value)
    && isRecord(value.error)
    && value.error.code === 'task_not_found'
}

function isSessionSummary(value: unknown): value is ZbaSessionSummary {
  return isRecord(value)
    && typeof value.id === 'string'
    && typeof value.name === 'string'
    && typeof value.backend === 'string'
    && typeof value.current === 'boolean'
    && typeof value.turns === 'number'
    && typeof value.historyChars === 'number'
    && typeof value.createdAt === 'string'
    && typeof value.updatedAt === 'string'
}

function isSessionPage(value: unknown): value is ZbaSessionPage {
  return isRecord(value)
    && Array.isArray(value.items)
    && value.items.every(isSessionSummary)
    && isOptionalString(value.nextCursor)
}

/** 末页游标被服务端整段省略：undefined / null / string 都是合法 wire。 */
function isOptionalString(value: unknown): boolean {
  return value === undefined || value === null || typeof value === 'string'
}

/** 可选字段出现就必须是对的类型；缺失/null 都算「没有」。 */
function isOptionalResultString(value: unknown): boolean {
  return value === undefined || typeof value === 'string'
}

function isOptionalNonNegativeFiniteNumber(value: unknown): boolean {
  return value === undefined || (typeof value === 'number' && Number.isFinite(value) && value >= 0)
}

function isOptionalNonEmptyString(value: unknown): value is string | undefined | null {
  return value === undefined || value === null || (typeof value === 'string' && value.length > 0)
}

function isSessionEnsureResult(value: unknown): value is ZbaSessionEnsureResult {
  return isRecord(value) && isSessionSummary(value.session) && typeof value.created === 'boolean'
}

function isTaskSummary(value: unknown): value is ZbaTaskSummary {
  return isRecord(value)
    && typeof value.id === 'string'
    && typeof value.state === 'number'
    && typeof value.target === 'string'
    && typeof value.sessionId === 'string'
    && typeof value.createdAt === 'string'
    && typeof value.updatedAt === 'string'
    && typeof value.cancellationRequested === 'boolean'
}

function isTaskPage(value: unknown): value is ZbaTaskPage {
  return isRecord(value)
    && Array.isArray(value.items)
    && value.items.every(isTaskSummary)
    && isOptionalString(value.nextCursor)
}

/**
 * 受理回执的运行时校验（R5）。
 *
 * 计划 §9.1 第 226 行：**返回稳定 id 才跟踪为已受理**。只检查
 * `typeof id === 'string'` 会让 `{id:"",state:0,acceptedAt:...}` 这种 202
 * 被当成受理成功——没有稳定任务 id 就无从查询/取消/核对，关联却已被"解决"。
 * 空 id 判为非法响应：submitTask 抛出 invalid_json，页面保持结果未知并保留原键。
 */
function isTaskAccepted(value: unknown): value is ZbaTaskAccepted {
  return isRecord(value)
    && typeof value.id === 'string'
    && value.id.length > 0
    && typeof value.state === 'number'
    && typeof value.acceptedAt === 'string'
}

function isTaskResult(value: unknown): value is ZbaTaskResult {
  return isRecord(value)
    && typeof value.id === 'string'
    && typeof value.state === 'number'
    && typeof value.updatedAt === 'string'
    && typeof value.available === 'boolean'
    && typeof value.summaryTruncated === 'boolean'
    && typeof value.summaryChars === 'number' && Number.isFinite(value.summaryChars) && value.summaryChars >= 0
    && isOptionalResultString(value.reasonCode)
    && isOptionalResultString(value.summary)
    && isOptionalResultString(value.errorCode)
    && isOptionalNonNegativeFiniteNumber(value.toolCalls)
    && isOptionalNonNegativeFiniteNumber(value.durationMs)
}

/**
 * `/tasks/find` 的运行时校验。
 *
 * 只检查 code + instanceId 会让 `{code:'found',task:{id:42}}` 这种畸形回包
 * 把未决关联升级成「已受理」（S3-08）。这里按 code 分别要求配套身份：
 * - `found`：必须带**完整**的任务摘要，且 id 是稳定字符串；
 * - `expired` / `accepted_unknown`：持久回执存在，必须给受理时的 taskId；
 * - `unknown`：不给身份（但「查不到」不等于「没执行」。）
 */
function isTaskFindResult(value: unknown): value is ZbaTaskFindResult {
  if (!isRecord(value)) return false
  if (typeof value.code !== 'string' || !TASK_FIND_CODES.includes(value.code as ZbaTaskFindCode)) return false
  if (typeof value.instanceId !== 'string' || value.instanceId.length === 0) return false
  if (!isOptionalNonEmptyString(value.taskId)) return false
  if (value.acceptedAt !== undefined && value.acceptedAt !== null && typeof value.acceptedAt !== 'string') return false
  switch (value.code) {
    case 'found':
      return isTaskSummary(value.task) && typeof (value.task as ZbaTaskSummary).id === 'string'
        && (value.task as ZbaTaskSummary).id.length > 0
        && (value.taskId === undefined || value.taskId === null || value.taskId === (value.task as ZbaTaskSummary).id)
    case 'expired':
    case 'accepted_unknown':
      return (value.task === undefined || value.task === null) && typeof value.taskId === 'string'
    default:
      return value.task === undefined || value.task === null
  }
}

function isEvent(value: unknown): value is ZbaEvent {
  return isRecord(value)
    && typeof value.sequence === 'number'
    && Number.isSafeInteger(value.sequence)
    && value.sequence >= 0
    && typeof value.type === 'string'
    && value.type.length > 0
    && typeof value.at === 'string'
    && isOptionalNonEmptyString(value.taskId)
    && isOptionalNonEmptyString(value.state)
    && isOptionalNonEmptyString(value.version)
    && isOptionalNonEmptyString(value.reasonCode)
}

function isEventPage(value: unknown): value is ZbaEventPage {
  return isRecord(value)
    && Array.isArray(value.items)
    && value.items.every(isEvent)
    && typeof value.nextSequence === 'number'
    && Number.isSafeInteger(value.nextSequence)
    && value.nextSequence >= 0
    && typeof value.resyncRequired === 'boolean'
    && typeof value.generatedAt === 'string'
}

/** 缓存用量字段可能整段省略（ZbaJson 的 WhenWritingNull），也可能显式 null：都按「没报」处理。 */
function isOptionalTokenCount(value: unknown): boolean {
  return value === undefined || value === null || (isInteger(value) && value >= 0)
}

function isTraceNode(value: unknown): value is ZbaTraceNode {
  return isRecord(value)
    && typeof value.kind === 'string'
    && typeof value.status === 'string'
    && isInteger(value.durationMs) && value.durationMs >= 0
    && isOptionalString(value.toolId)
    && isOptionalString(value.reasonCode)
    && (value.count === undefined || value.count === null || isInteger(value.count))
}

function isTraceSummary(value: unknown): value is ZbaTraceSummary {
  return isRecord(value)
    && typeof value.runId === 'string' && value.runId.length > 0
    && typeof value.outcome === 'string'
    && typeof value.startedAt === 'string'
    && isInteger(value.totalMs) && value.totalMs >= 0
    && isInteger(value.promptTokens) && value.promptTokens >= 0
    && isInteger(value.completionTokens) && value.completionTokens >= 0
    && isInteger(value.fallbackHops) && value.fallbackHops >= 0
    && isOptionalTokenCount(value.cachedPromptTokens)
    && isOptionalTokenCount(value.cacheWriteTokens)
    && typeof value.cacheUsageUnknown === 'boolean'
    && Array.isArray(value.nodes)
    && value.nodes.every(isTraceNode)
}

function isTraceCacheUsage(value: unknown): value is ZbaTraceCacheUsage {
  return isRecord(value)
    && isInteger(value.doneTurns) && value.doneTurns >= 0
    && isInteger(value.activeTurns) && value.activeTurns >= 0
    && isInteger(value.capacity) && value.capacity >= 0
    && isOptionalTokenCount(value.cachedPromptTokens)
    && isOptionalTokenCount(value.cacheWriteTokens)
    && isInteger(value.cacheUnknownTurns) && value.cacheUnknownTurns >= 0
}

function isTracePage(value: unknown): value is ZbaTracePage {
  return isRecord(value)
    && Array.isArray(value.items)
    && value.items.every(isTraceSummary)
    && isTraceCacheUsage(value.cache)
}

function isRuntimeLogFeed(value: unknown): value is ZbaRuntimeLogFeed {
  if (!isRecord(value) || value.capacity !== 600 || !Array.isArray(value.items)
    || value.items.length > 200 || typeof value.cursor !== 'string'
    || value.cursor.length === 0 || value.cursor.length > 55 || typeof value.hasMore !== 'boolean'
    || (value.hasMore && value.items.length === 0)
    || (value.resetReason != null && !['expired', 'restart', 'ahead'].includes(String(value.resetReason)))
    || (value.omittedCount !== undefined && (!Number.isSafeInteger(value.omittedCount) || Number(value.omittedCount) < 0))) return false
  const ids = new Set<string>()
  let epoch: string | undefined
  let previous = 0n
  return value.items.every(item => {
    if (!isRuntimeLogEntry(item) || !isRecord(item) || typeof item.sequence !== 'string'
      || !/^[1-9]\d{0,19}$/.test(item.sequence) || typeof item.id !== 'string'
      || !/^[a-f0-9]{32}:[1-9]\d{0,19}$/.test(item.id)
      || !item.id.endsWith(':' + item.sequence) || ids.has(item.id)) return false
    const itemEpoch = item.id.slice(0, 32)
    if (epoch !== undefined && epoch !== itemEpoch) return false
    epoch = itemEpoch
    const sequence = BigInt(item.sequence)
    if (sequence <= previous) return false
    previous = sequence
    ids.add(item.id)
    return true
  })
}

function isRuntimeLogEntry(item: unknown): item is ZbaRuntimeLogEntry {
  return isRecord(item)
    && typeof item.time === 'number' && Number.isSafeInteger(item.time)
    && item.time >= 0 && item.time <= 8.64e15
    && (item.level === 'info' || item.level === 'warn' || item.level === 'error')
    && typeof item.source === 'string' && item.source.length <= 64
    && typeof item.message === 'string' && item.message.length <= 512
    && typeof item.redacted === 'boolean'
}
function isRuntimeLogPage(value: unknown): value is ZbaRuntimeLogPage {
  return isRecord(value) && value.capacity === 600
    && Array.isArray(value.items) && value.items.length <= value.capacity
    && value.items.every(isRuntimeLogEntry)
}

function isTaskCancelResult(value: unknown): value is ZbaTaskCancelResult {
  return isRecord(value)
    && typeof value.state === 'number'
    && typeof value.cancellationRequested === 'boolean'
    && typeof value.outcome === 'string'
}

function isApprovalSummary(value: unknown): value is ZbaApprovalSummary {
  return isRecord(value)
    && typeof value.id === 'string'
    && typeof value.toolId === 'string'
    && typeof value.summary === 'string'
    && typeof value.session === 'string'
    && typeof value.expiresAt === 'string'
    && typeof value.policyVersion === 'number'
    && (value.parentSessionId === undefined || value.parentSessionId === null || typeof value.parentSessionId === 'string')
}

/**
 * 审批队列的真实 wire 是**裸数组**（ZbaEndpoint.Approvals.cs 直接 Json(IReadOnlyList)）。
 *
 * 之前只认 `{items:[]}`，真实 HTTP 200 数组被判成 invalid_json，队列显示成空
 * ——把「读取失败」伪装成「确认没有审批」（S3-03）。这里以裸数组为准，
 * 同时容忍带 `items` 的分页信封，但两种形态都必须逐条通过身份校验；
 * 都不是就抛错，让 UI 显示读取失败而不是空队列。
 */
function isApprovalList(value: unknown): value is { items: ZbaApprovalSummary[] } {
  if (Array.isArray(value)) return value.every(isApprovalSummary)
  return isRecord(value) && Array.isArray(value.items) && value.items.every(isApprovalSummary)
}

function isApprovalDecisionResult(value: unknown): value is ZbaApprovalDecisionResult {
  return isRecord(value)
    && typeof value.ok === 'boolean'
    && typeof value.decision === 'string'
    && typeof value.reasonCode === 'string'
}

function isHealth(value: unknown): value is ZbaHealth {
  return isRecord(value)
    && typeof value.status === 'string'
    && typeof value.ready === 'boolean'
    && typeof value.configured === 'boolean'
    && typeof value.contractVersion === 'string'
    && typeof value.checkedAt === 'string'
}

/**
 * 运行时 wire 解码，而不只是 TypeScript 断言。
 *
 * 策略：S1 已冻结的必需字段、类型和嵌套数组必须全部有效；缺字段、null、
 * 错误类型或错误嵌套都算 `invalid_json`。未知的附加字段被忽略，以便后端
 * 追加字段时保持向后兼容；这些字段不会进入 UI。
 */
function isStringArray(value: unknown): value is string[] {
  return Array.isArray(value) && value.every((item) => typeof item === 'string')
}

function isMeta(value: unknown): value is ZbaMeta {
  return isRecord(value)
    && typeof value.contractVersion === 'string'
    && typeof value.serverVersion === 'string'
    && typeof value.authentication === 'string'
    && isStringArray(value.scopes)
    && typeof value.sse === 'boolean'
    && typeof value.mcpManagement === 'boolean'
    && typeof value.dockerManagement === 'boolean'
    && typeof value.maxBodyBytes === 'number'
    && Number.isFinite(value.maxBodyBytes)
    && typeof value.instanceId === 'string'
    && isStringArray(value.features)
}

function isComponent(value: unknown): value is ZbaComponent {
  return isRecord(value)
    && typeof value.id === 'string'
    && typeof value.kind === 'string'
    && typeof value.displayName === 'string'
    && typeof value.state === 'string'
    && typeof value.available === 'boolean'
    && (value.reasonCode === undefined || typeof value.reasonCode === 'string')
    && (value.updatedAt === undefined || typeof value.updatedAt === 'string')
}

function isErrorSummary(value: unknown): value is ZbaErrorSummary {
  return isRecord(value)
    && typeof value.at === 'string'
    && typeof value.scope === 'string'
    && typeof value.code === 'string'
}

function isStatus(value: unknown): value is ZbaStatus {
  return isRecord(value)
    && typeof value.state === 'string'
    && typeof value.ready === 'boolean'
    && typeof value.version === 'string'
    && typeof value.startedAt === 'string'
    && typeof value.updatedAt === 'string'
    && (value.configurationVersion === undefined || typeof value.configurationVersion === 'string')
    && typeof value.configurationApplyState === 'string'
    && Array.isArray(value.components)
    && value.components.every(isComponent)
    && Array.isArray(value.recentErrors)
    && value.recentErrors.every(isErrorSummary)
}

const CONFIGURATION_SECTIONS = ['behavior', 'model', 'agent', 'platform', 'voice', 'music', 'reporting'] as const

function isInteger(value: unknown): value is number {
  return typeof value === 'number' && Number.isInteger(value)
}

function isFieldDescriptor(value: unknown): value is ZbaFieldDescriptor {
  return isRecord(value)
    && isInteger(value.id)
    && isInteger(value.effect)
    && typeof value.canClear === 'boolean'
    && typeof value.editable === 'boolean'
    && typeof value.legacyNeedsReview === 'boolean'
}

/**
 * ReadField 的运行时约束：`visibility` 决定携带哪个值字段。
 * 隐藏字段带值、可见字段缺值、改名变体用 `value` 都按 `invalid_json` 拒绝，
 * 避免 S2 把契约漂移当成可编辑原始值。
 */
function isReadField(value: unknown): value is ZbaReadField {
  if (!isRecord(value)) return false
  const visibility = value.visibility
  if (visibility !== 0 && visibility !== 1 && visibility !== 2) return false
  if (typeof value.display !== 'string'
    || !isInteger(value.userMode)
    || !isInteger(value.effectiveSource)
    || !isInteger(value.applyState)
    || !isFieldDescriptor(value.rule)) return false
  const hasValue = Object.prototype.hasOwnProperty.call(value, 'value')
  const hasNameRaw = Object.prototype.hasOwnProperty.call(value, 'nameRaw')
  if (visibility === 0) return !hasValue && !hasNameRaw
  if (visibility === 1) return hasValue && value.value !== null
  return typeof value.nameRaw === 'string' && !hasValue
}

function isConfigurationSection(value: unknown): boolean {
  return isRecord(value) && Object.values(value).every(isReadField)
}

function isProviderModels(value: unknown): value is ZbaProviderModels {
  return isRecord(value) && Array.isArray(value.models) && value.models.length <= 5000
    && value.models.every((model) => typeof model === 'string' && model.length > 0 && model.length <= 1024)
    && (value.errorCode === undefined || typeof value.errorCode === 'string')
}

function isProviderOptions(value: unknown): value is ZbaProviderOptions {
  return isRecord(value)
    && (value.azureDeployment === undefined || value.azureDeployment === null || typeof value.azureDeployment === 'string')
    && (value.azureApiVersion === undefined || typeof value.azureApiVersion === 'string')
    && (value.anthropicVersion === undefined || typeof value.anthropicVersion === 'string')
    && (value.timeoutSeconds === undefined || value.timeoutSeconds === null || (isInteger(value.timeoutSeconds) && value.timeoutSeconds > 0))
    && (value.promptCache === undefined || typeof value.promptCache === 'boolean')
}

function isRegisteredView(value: unknown): value is ZbaRegisteredConfigurationView {
  if (!isRecord(value) || !Array.isArray(value.plugins) || !Array.isArray(value.providers)) return false
  const pluginsValid = value.plugins.every((plugin) =>
    isRecord(plugin) && typeof plugin.key === 'string' && typeof plugin.desiredEnabled === 'boolean')
  const providersValid = value.providers.every((provider) =>
    isRecord(provider)
    && typeof provider.key === 'string'
    && isReadField(provider.name)
    && isReadField(provider.baseUrl)
    && isReadField(provider.modelName)
    && isInteger(provider.priority)
    && typeof provider.desiredEnabled === 'boolean'
    && isInteger(provider.credential)
    && isInteger(provider.runtimeApplyState)
    && (provider.protocol === undefined || (isInteger(provider.protocol) && provider.protocol >= 0 && provider.protocol <= 5))
    && (provider.options === undefined || provider.options === null || isProviderOptions(provider.options))
    && (provider.credentialKey === undefined || provider.credentialKey === null || typeof provider.credentialKey === 'string')
    && (provider.credentialConfigured === undefined || typeof provider.credentialConfigured === 'boolean'))
  const credentialsValid = value.modelCredentials === undefined || (Array.isArray(value.modelCredentials) && value.modelCredentials.every((item) =>
    isRecord(item) && typeof item.key === 'string' && typeof item.configured === 'boolean' && typeof item.keyUsable === 'boolean'))
  const profilesValid = value.conversationProfiles === undefined || (Array.isArray(value.conversationProfiles) && value.conversationProfiles.every(isConversationProfileView))
  return pluginsValid && providersValid && credentialsValid && profilesValid
}

function isConfigurationView(value: unknown): value is ZbaConfigurationView {
  if (!isRecord(value)) return false
  for (const section of CONFIGURATION_SECTIONS) {
    if (!isConfigurationSection(value[section])) return false
  }
  return isRegisteredView(value.registered)
}

function isSecretMetadata(value: unknown): value is ZbaSecretMetadata {
  return isRecord(value)
    && isInteger(value.slot)
    && typeof value.configured === 'boolean'
    && isInteger(value.source)
}

/** 可选运行态元数据不能破坏旧服务端的读取；未知状态必须降级为未确认。 */
function parseRuntimeEffects(value: unknown): ZbaConfigurationRuntimeEffect[] | undefined {
  if (!Array.isArray(value)) return undefined
  return value.flatMap(item => {
    if (!isRecord(item) || !isRecord(item.field) || !isInteger(item.field.field)) return []
    // ZbaJson omits null properties; absent object is the scalar address, normalized below.
    const address = item.field.object
    let object: ZbaFieldAddress['object'] = null
    if (address != null) {
      if (!isRecord(address)) return []
      const profileAddress = parseConversationProfileAddress(address)
      if (profileAddress !== null) {
        object = profileAddress
      } else {
        if (address.kind !== 'policy' || !isRecord(address.target)) return []
        const target = address.target
        if (target.kind === 'accountDefault' && typeof target.platformId === 'string' && typeof target.accountScope === 'string') {
          object = { kind: 'policy', target: { kind: 'accountDefault', platformId: target.platformId, accountScope: target.accountScope } }
        } else if (target.kind === 'instance' && isRecord(target.key) && typeof target.key.platformId === 'string'
          && typeof target.key.accountScope === 'string' && typeof target.key.instanceId === 'string') {
          object = { kind: 'policy', target: { kind: 'instance', key: { platformId: target.key.platformId, accountScope: target.key.accountScope, instanceId: target.key.instanceId } } }
        } else return []
      }
    }
    const state: ZbaConfigurationRuntimeEffect['state'] = item.state === 'current' || item.state === 'restartRequired' || item.state === 'applyFailed'
      ? item.state : 'unknown'
    const field: ZbaFieldAddress = { field: item.field.field, object }
    return [{ field, state, ...(state === 'restartRequired' && item.restartTarget === 'botAgent'
      ? { restartTarget: 'botAgent' as const } : {}) }]
  })
}

function isConfigurationReadResult(value: unknown): value is ZbaConfigurationReadResult {
  if (!isRecord(value)) return false
  if (!isInteger(value.code)
    || typeof value.version !== 'string'
    || typeof value.generation !== 'string'
    || typeof value.contractRevision !== 'string'
    || typeof value.serverUnixSeconds !== 'number'
    || !Number.isFinite(value.serverUnixSeconds)
    || !Array.isArray(value.secrets)
    || !value.secrets.every(isSecretMetadata)
    || !Array.isArray(value.fields)
    || !value.fields.every(isFieldDescriptor)
    || !isInteger(value.latestApplyState)) return false
  if (value.view !== undefined && !isConfigurationView(value.view)) return false
  return true
}

function isFieldError(value: unknown): value is ZbaFieldError {
  return isRecord(value)
    && isRecord(value.address)
    && isInteger(value.address.field)
    && typeof value.code === 'string'
}

function isApplyStepReport(value: unknown): value is ZbaApplyStepReport {
  return isRecord(value)
    && isInteger(value.step)
    && isInteger(value.state)
    && (value.errorCode === undefined || typeof value.errorCode === 'string')
}

function isDeviceKeyAssignment(value: unknown): value is ZbaDeviceKeyAssignment {
  return isRecord(value)
    && isInteger(value.inputOrdinal)
    && typeof value.key === 'string'
}

function isConfigurationReceipt(value: unknown): value is ZbaConfigurationReceipt {
  return isRecord(value)
    && typeof value.key === 'string'
    && typeof value.contractRevision === 'string'
    && isInteger(value.decision)
    && typeof value.observedVersion === 'string'
    && (value.committedVersion === undefined || typeof value.committedVersion === 'string')
    && isInteger(value.commitState)
    && isInteger(value.applyState)
    && Array.isArray(value.steps)
    && value.steps.every(isApplyStepReport)
    && Array.isArray(value.deviceKeyAssignments)
    && value.deviceKeyAssignments.every(isDeviceKeyAssignment)
}

function isManagedObjectKey(value: unknown): value is ZbaManagedObjectKey {
  if (!isRecord(value) || typeof value.kind !== 'string') return false
  switch (value.kind) {
    case 'driver':
      return isRecord(value.key)
        && typeof value.key.platformId === 'string'
        && typeof value.key.accountScope === 'string'
        && typeof value.key.instanceId === 'string'
    case 'device':
      return isRecord(value.key) && typeof value.key.deviceId === 'string'
    case 'plugin':
    case 'provider':
    case 'mcp':
      return typeof value.key === 'string'
    default:
      return false
  }
}

function isActionCapability(value: unknown): value is ZbaActionCapability {
  return isRecord(value)
    && isInteger(value.action)
    && typeof value.supported === 'boolean'
    && typeof value.reasonCode === 'string'
}

function isManagedDescriptor(value: unknown): value is ZbaManagedDescriptor {
  return isRecord(value)
    && isManagedObjectKey(value.key)
    && typeof value.displayName === 'string'
    && (value.desiredEnabled === undefined || value.desiredEnabled === null || typeof value.desiredEnabled === 'boolean')
    && isInteger(value.runtimeState)
    && Array.isArray(value.actions)
    && value.actions.every(isActionCapability)
    && typeof value.credentialConfigured === 'boolean'
    && (value.errorCode === undefined || typeof value.errorCode === 'string')
    && typeof value.descriptorRevision === 'string'
}

function isManagedPage(value: unknown): value is ZbaManagedPage {
  return isRecord(value)
    && isInteger(value.code)
    && Array.isArray(value.items)
    && value.items.every(isManagedDescriptor)
    && (value.nextCursor === undefined || value.nextCursor === null || typeof value.nextCursor === 'string')
    && typeof value.descriptorRevision === 'string'
}

function isManagedInspectResult(value: unknown): value is ZbaManagedInspectResult {
  return isRecord(value)
    && isInteger(value.code)
    && (value.descriptor === undefined || isManagedDescriptor(value.descriptor))
    && (value.messaging === undefined || value.messaging === null || isMessagingSnapshot(value.messaging))
}

function isManagedReceipt(value: unknown): value is ZbaManagedReceipt {
  return isRecord(value)
    && typeof value.key === 'string'
    && isManagedObjectKey(value.target)
    && isInteger(value.action)
    && typeof value.descriptorRevision === 'string'
    && isInteger(value.state)
    && (value.errorCode === undefined || typeof value.errorCode === 'string')
}

function isManagedOperationResult(value: unknown): value is ZbaManagedOperationResult {
  return isRecord(value)
    && isInteger(value.code)
    && typeof value.replayed === 'boolean'
    && (value.receipt === undefined || isManagedReceipt(value.receipt))
}

function isManagedCancellationResult(value: unknown): value is ZbaManagedCancellationResult {
  return isRecord(value) && isInteger(value.code) && isInteger(value.state)
}

/**
 * 管理面结果码 → 后端返回的 HTTP 状态（ZbaEndpoint.Status(ManagedResultCode)）。
 * 只有配对成立才把 body 当成权威结果，避免"成功码搭错误状态"被误读。
 */
function managedResultStatus(code: ZbaManagedResultCode): number {
  switch (code) {
    case 0:
      return 200
    case 1:
      return 403
    case 2:
      return 404
    case 4:
      return 422
    case 3:
    case 5:
    case 7:
    case 9:
    case 11:
    case 15:
      return 409
    case 6:
    case 8:
    case 16:
      return 400
    case 10:
      return 410
    case 12:
      return 429
    case 13:
      return 503
    case 14:
      return 502
  }
}

function configurationResultStatus(code: ZbaConfigurationResultCode): number {
  switch (code) {
    case 0:
    case 13:
      return 200
    case 1:
      return 403
    case 14:
      return 404
    case 2:
    case 16:
      return 400
    case 3:
    case 4:
    case 6:
    case 8:
    case 11:
    case 15:
      return 409
    case 5:
      return 410
    case 7:
      return 429
    case 9:
    case 10:
    case 12:
      return 503
  }
}

function isConfigurationSaveResult(value: unknown): value is ZbaConfigurationSaveResult {
  if (!isRecord(value)
    || !isInteger(value.code)
    || typeof value.replayed !== 'boolean'
    || typeof value.currentVersion !== 'string'
    || !Array.isArray(value.errors)
    || !value.errors.every(isFieldError)) return false
  return value.receipt === undefined || isConfigurationReceipt(value.receipt)
}

function isConfigurationFindResult(value: unknown): value is ZbaConfigurationFindResult {
  if (!isRecord(value) || !isInteger(value.code)) return false
  if (value.receipt === undefined || value.receipt === null) return true
  return isConfigurationReceipt(value.receipt)
}

function isManagedValidationResult(value: unknown): value is ZbaManagedValidationResult {
  return isRecord(value)
    && isInteger(value.code)
    && Array.isArray(value.errors)
    && value.errors.every(isFieldError)
}

/**
 * 插件市场的运行时解码。
 *
 * 与配置面同一策略：冻结字段一个都不能少、类型不能漂移；展示元数据
 * （name/summary/category/author/tags/repository）是可选的，缺失就由页面回落。
 * `id`/`version` 为空串按非法响应拒绝——没有稳定 id 的条目不能进 UI，
 * 否则「读取失败」会被显示成「插件不存在」。
 */
function isPluginSettingDefinition(value: unknown): value is ZbaPluginSettingDefinition {
  return isRecord(value)
    && typeof value.key === 'string'
    && value.key.length > 0
    && value.key.length <= 80
    && typeof value.label === 'string'
    && (value.type === 'string' || value.type === 'boolean' || value.type === 'number'
      || value.type === 'secret' || value.type === 'select')
    && (value.defaultValue === undefined || value.defaultValue === null || typeof value.defaultValue === 'string')
    && (value.required === undefined || typeof value.required === 'boolean')
    && (value.choices === undefined || value.choices === null || isStringArray(value.choices))
    && hasValidSettingNumberConstraints(value)
}

function isPluginDependency(value: unknown): value is ZbaPluginDependency {
  return isRecord(value)
    && typeof value.id === 'string' && value.id.length > 0
    && typeof value.version === 'string' && value.version.length > 0
}

function isPluginPackageManifest(value: unknown): value is ZbaPluginPackageManifest {
  if (!isRecord(value)
    || typeof value.id !== 'string' || value.id.length === 0
    || typeof value.version !== 'string' || value.version.length === 0
    || !hasValidPluginRuntime(value)
    || !hasValidSharedContracts(value)
    || !hasValidPluginData(value)
    || !hasValidPluginConfiguration(value)
    || !hasValidPluginUi(value)
    || typeof value.sha256 !== 'string' || !/^[a-fA-F0-9]{64}$/.test(value.sha256)
    || typeof value.downloadUrl !== 'string'
    || !isInteger(value.apiVersion)) return false
  if (value.minimumHostVersion !== undefined && value.minimumHostVersion !== null && typeof value.minimumHostVersion !== 'string') return false
  if (value.permissions !== undefined && value.permissions !== null && !isStringArray(value.permissions)) return false
  if (value.dependencies !== undefined && value.dependencies !== null
    && (!Array.isArray(value.dependencies) || !value.dependencies.every(isPluginDependency))) return false
  if (value.settings === undefined || value.settings === null) return true
  if (!Array.isArray(value.settings) || !value.settings.every(isPluginSettingDefinition)) return false
  // 声明键是设置的唯一身份：重复键会让「保存哪一项」没有确定答案。
  const keys = new Set<string>()
  for (const setting of value.settings) {
    if (keys.has(setting.key)) return false
    keys.add(setting.key)
  }
  return true
}

function isPluginCatalogItem(value: unknown): value is ZbaPluginCatalogItem {
  return isRecord(value)
    && (value.isCompatible === undefined || typeof value.isCompatible === 'boolean')
    && (value.compatibilityMessage === undefined || value.compatibilityMessage === null || typeof value.compatibilityMessage === 'string')
    && isPluginPackageManifest(value.manifest)
    && (value.previousManifest === undefined || value.previousManifest === null || (isPluginPackageManifest(value.previousManifest) && value.previousManifest.id === value.manifest.id))
    && (value.pendingManifest === undefined || value.pendingManifest === null || (isPluginPackageManifest(value.pendingManifest) && value.pendingManifest.id === value.manifest.id))
    && (value.installedVersion === undefined || value.installedVersion === null || typeof value.installedVersion === 'string')
    && typeof value.enabled === 'boolean'
    && typeof value.status === 'string'
    && typeof value.restartRequired === 'boolean'
    && (value.name === undefined || typeof value.name === 'string')
    && (value.summary === undefined || typeof value.summary === 'string')
    && (value.category === undefined || typeof value.category === 'string')
    && (value.author === undefined || typeof value.author === 'string')
    && (value.tags === undefined || value.tags === null || isStringArray(value.tags))
    && (value.repository === undefined || typeof value.repository === 'string')
    && (value.metadata === undefined || isPluginPresentation(value.metadata))
    && (value.governance === undefined || isPluginGovernance(value.governance))
    && (value.installedGovernance === undefined || isPluginGovernance(value.installedGovernance))
}

function isPluginCatalog(value: unknown): value is ZbaPluginCatalog {
  return isRecord(value)
    && typeof value.revision === 'string'
    && typeof value.source === 'string'
    && (value.metadataNotice === undefined || typeof value.metadataNotice === 'string')
    && typeof value.trustNotice === 'string'
    && isStringArray(value.categories)
    && Array.isArray(value.plugins)
    && value.plugins.length <= 5000
    && value.plugins.every(isPluginCatalogItem)
    && isBuiltinPluginList(value.builtinPlugins)
    && isPluginMetadataFailures(value.metadataFailures)
    && (value.governanceSource === undefined || isPluginGovernanceSource(value.governanceSource))
}

function isPluginSourceResolution(value: unknown): value is ZbaPluginSourceResolution {
  return isRecord(value)
    && isPluginPackageManifest(value.manifest)
    && typeof value.trustNotice === 'string'
}

function isInstalledPlugins(value: unknown): value is ZbaInstalledPlugins {
  return isRecord(value)
    && typeof value.revision === 'string'
    && Array.isArray(value.plugins)
    && value.plugins.length <= 5000
    && value.plugins.every(isPluginCatalogItem)
    && isBuiltinPluginList(value.builtinPlugins)
    && isPluginMetadataFailures(value.metadataFailures)
    && (value.governanceSource === undefined || isPluginGovernanceSource(value.governanceSource))
}

function isPluginOperation(value: unknown): value is ZbaPluginOperation {
  return isRecord(value)
    && typeof value.id === 'string' && value.id.length > 0
    && typeof value.pluginId === 'string' && value.pluginId.length > 0
    && (value.kind === 'install' || value.kind === 'update' || value.kind === 'rollback' || value.kind === 'uninstall')
    && (value.status === 'staged' || value.status === 'restart_required' || value.status === 'installed' || value.status === 'not_installed' || value.status === 'reload_required' || value.status === 'failed')
    && typeof value.restartRequired === 'boolean'
    && (value.errorCode === undefined || typeof value.errorCode === 'string')
}

function isPluginOperationResult(value: unknown): value is ZbaPluginOperationResult {
  return isRecord(value) && isPluginOperation(value.operation) && typeof value.revision === 'string'
}

function isStringRecord(value: unknown): value is Record<string, string> {
  return isRecord(value) && Object.values(value).every((item) => typeof item === 'string')
}

function isBooleanRecord(value: unknown): value is Record<string, boolean> {
  return isRecord(value) && Object.values(value).every((item) => typeof item === 'boolean')
}

function isPluginSettings(value: unknown): value is ZbaPluginSettings {
  return isRecord(value)
    && typeof value.revision === 'string'
    && Array.isArray(value.schema)
    && value.schema.every(isPluginSettingDefinition)
    && isStringRecord(value.values)
    && isBooleanRecord(value.configuredSecrets)
    && typeof value.restartRequired === 'boolean'
}

function isOptionalNullableString(value: unknown): value is string | null | undefined {
  return value === undefined || value === null || typeof value === 'string'
}

function isWorkspaceRoleValue(value: unknown): value is WorkspaceRoleValue {
  return isInteger(value) && value >= 0 && value <= 4
}

function isMcpServerView(value: unknown): value is ZbaMcpServerView {
  return isRecord(value)
    && typeof value.id === 'string'
    && typeof value.enabled === 'boolean'
    && typeof value.source === 'string'
    && typeof value.readOnlyLocked === 'boolean'
    && typeof value.endpoint === 'string'
    && isStringArray(value.allowedTools)
    && isStringArray(value.readOnlyTools)
    && isInteger(value.callTimeoutSeconds)
    && isInteger(value.maxResultBytes)
    && typeof value.hasAuthToken === 'boolean'
}

function isMcpDiscoveredToolView(value: unknown): value is ZbaMcpDiscoveredToolView {
  return isRecord(value)
    && typeof value.name === 'string'
    && typeof value.qualifiedName === 'string'
    && typeof value.serverId === 'string'
    && typeof value.description === 'string'
    && typeof value.readOnlyHint === 'boolean'
    && typeof value.readOnlyConfirmed === 'boolean'
}

function isMcpServersResponse(value: unknown): value is ZbaMcpServersResponse {
  return isRecord(value)
    && isInteger(value.revision)
    && typeof value.allowPrivate === 'boolean'
    && Array.isArray(value.servers)
    && value.servers.every(isMcpServerView)
    && Array.isArray(value.discoveredTools)
    && value.discoveredTools.every(isMcpDiscoveredToolView)
}

function isMcpServerWriteResult(value: unknown): value is ZbaMcpServerWriteResult {
  return isRecord(value)
    && typeof value.ok === 'boolean'
    && typeof value.replayed === 'boolean'
    && isOptionalNullableString(value.reasonCode)
    && isMcpServersResponse(value.snapshot)
}

function isMcpProbeToolView(value: unknown): value is ZbaMcpProbeToolView {
  return isRecord(value)
    && typeof value.name === 'string'
    && typeof value.description === 'string'
    && typeof value.readOnlyHint === 'boolean'
}

function isMcpServerTestResult(value: unknown): value is ZbaMcpServerTestResult {
  return isRecord(value)
    && typeof value.ok === 'boolean'
    && typeof value.reasonCode === 'string'
    && Array.isArray(value.tools)
    && value.tools.every(isMcpProbeToolView)
}

function isMcpReloadResult(value: unknown): value is ZbaMcpReloadResult {
  return isRecord(value)
    && typeof value.ok === 'boolean'
    && isInteger(value.toolCount)
    && isMcpServersResponse(value.snapshot)
}

function isAccessRoleItem(value: unknown): value is ZbaAccessRoleItem {
  return isRecord(value)
    && typeof value.platformId === 'string'
    && typeof value.accountScope === 'string'
    && typeof value.instanceId === 'string'
    && isOptionalNullableString(value.scopeConversationKey)
    && isOptionalNullableString(value.scopeConversationKeyRaw)
    && typeof value.nativeUserId === 'string'
    && isOptionalNullableString(value.nativeUserIdRaw)
    && isWorkspaceRoleValue(value.role)
    && isOptionalNullableString(value.note)
    && isOptionalNullableString(value.noteRaw)
}

function isAccessRolesResponse(value: unknown): value is ZbaAccessRolesResponse {
  return isRecord(value)
    && isInteger(value.revision)
    && typeof value.masked === 'boolean'
    && Array.isArray(value.items)
    && value.items.every(isAccessRoleItem)
}

function isAccessRolesSaveResult(value: unknown): value is ZbaAccessRolesSaveResult {
  return isRecord(value)
    && typeof value.ok === 'boolean'
    && typeof value.replayed === 'boolean'
    && isOptionalNullableString(value.reasonCode)
    && isAccessRolesResponse(value.snapshot)
}

function parseJson(text: string): unknown {
  if (text.length === 0) return null
  try {
    return JSON.parse(text) as unknown
  } catch {
    return null
  }
}
