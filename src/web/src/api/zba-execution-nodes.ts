export interface ZbaExecutionNodeSummary {
  nodeId: string
  targetId: string
  connected: boolean
  targetEpoch: number
  apiEnabled: boolean
  os: string
  arch: string
  shell: string
  agentHome: string
  activeGrants: number
  connectedAt?: string | null
  lastActivity?: string | null
}

export interface ZbaExecutionNodeListResponse {
  enabled: boolean
  serverPinSha256: string
  items: ZbaExecutionNodeSummary[]
}

export interface ZbaExecutionNodePairingRequest {
  nodeId: string
  ttlSeconds?: number
  idempotencyKey?: string | null
}

export interface ZbaExecutionNodePairingResponse {
  pairingId: string
  nodeId: string
  pairingToken: string
  serverPinSha256: string
  expiresAt: string
}

export interface ZbaExecutionNodePatchRequest {
  apiEnabled?: boolean
  idempotencyKey?: string | null
}

export interface ZbaExecutionNodeKillResponse {
  ok: boolean
  killedCount: number
  revokedGrants: number
  nodeId?: string | null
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

export function isExecutionNodeSummary(value: unknown): value is ZbaExecutionNodeSummary {
  return isObj(value)
    && typeof value.nodeId === 'string' && value.nodeId.length > 0
    && typeof value.targetId === 'string' && value.targetId.length > 0
    && typeof value.connected === 'boolean'
    && isInt(value.targetEpoch) && value.targetEpoch >= 0
    && typeof value.apiEnabled === 'boolean'
    && typeof value.os === 'string'
    && typeof value.arch === 'string'
    && typeof value.shell === 'string'
    && typeof value.agentHome === 'string'
    && isInt(value.activeGrants) && value.activeGrants >= 0
    && isOptNullStr(value.connectedAt)
    && isOptNullStr(value.lastActivity)
}

export function isExecutionNodeListResponse(value: unknown): value is ZbaExecutionNodeListResponse {
  return isObj(value)
    && typeof value.enabled === 'boolean'
    && typeof value.serverPinSha256 === 'string'
    && Array.isArray(value.items) && value.items.every(isExecutionNodeSummary)
}

export function isExecutionNodePairingResponse(value: unknown): value is ZbaExecutionNodePairingResponse {
  return isObj(value)
    && typeof value.pairingId === 'string' && value.pairingId.length > 0
    && typeof value.nodeId === 'string' && value.nodeId.length > 0
    && typeof value.pairingToken === 'string' && value.pairingToken.length > 0
    && typeof value.serverPinSha256 === 'string'
    && typeof value.expiresAt === 'string'
}

export function isExecutionNodeKillResponse(value: unknown): value is ZbaExecutionNodeKillResponse {
  return isObj(value)
    && typeof value.ok === 'boolean'
    && isInt(value.killedCount) && value.killedCount >= 0
    && isInt(value.revokedGrants) && value.revokedGrants >= 0
    && isOptNullStr(value.nodeId)
}
