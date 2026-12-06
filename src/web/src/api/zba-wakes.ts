export const WAKE_AUTH_MODES = ['bearer', 'hmac_sha256'] as const

export type ZbaWakeAuthMode = (typeof WAKE_AUTH_MODES)[number]

/** HMAC 签名重放防护时间窗（与后端 WakePolicy 对齐）。 */
export const WAKE_HMAC_REPLAY_WINDOW_SECONDS = 300

export const WAKE_TRIGGER_HEADERS = Object.freeze({
  eventId: 'X-Wake-Event-Id',
  timestamp: 'X-Wake-Timestamp',
  signature: 'X-Wake-Signature',
  secret: 'X-Wake-Secret',
})

export interface ZbaWakeEndpointSummary {
  endpointId: string
  targetSessionId: string
  displayName: string
  authMode: ZbaWakeAuthMode
  secretMasked: string
  enabled: boolean
  rateLimitPerMin: number
  coalesceWindowMs: number
  maxBufferEvents: number
  lastTriggeredAt?: string | null
  droppedEventsTotal: number
  createdAt: string
  updatedAt: string
}

export interface ZbaWakeListResponse {
  items: ZbaWakeEndpointSummary[]
}

export interface ZbaWakeCreateRequest {
  targetSessionId: string
  displayName: string
  authMode: ZbaWakeAuthMode
  rateLimitPerMin?: number
  coalesceWindowMs?: number
  maxBufferEvents?: number
  idempotencyKey?: string | null
}

export interface ZbaWakeCreateResponse {
  endpoint: ZbaWakeEndpointSummary
  secret: string
}

export interface ZbaWakeUpdateRequest {
  displayName?: string | null
  authMode?: ZbaWakeAuthMode | null
  enabled?: boolean | null
  rateLimitPerMin?: number | null
  coalesceWindowMs?: number | null
  maxBufferEvents?: number | null
  idempotencyKey?: string | null
}

export interface ZbaWakeRotateSecretResponse {
  endpoint: ZbaWakeEndpointSummary
  secret: string
}

export interface ZbaWakeDeleteResponse {
  deleted: boolean
  endpointId: string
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

export function isWakeAuthMode(value: unknown): value is ZbaWakeAuthMode {
  return value === 'bearer' || value === 'hmac_sha256'
}

export function isWakeEndpointSummary(value: unknown): value is ZbaWakeEndpointSummary {
  return isObj(value)
    && typeof value.endpointId === 'string' && value.endpointId.length > 0
    && typeof value.targetSessionId === 'string' && value.targetSessionId.length > 0
    && typeof value.displayName === 'string'
    && isWakeAuthMode(value.authMode)
    && typeof value.secretMasked === 'string'
    && typeof value.enabled === 'boolean'
    && isInt(value.rateLimitPerMin) && value.rateLimitPerMin >= 0
    && isInt(value.coalesceWindowMs) && value.coalesceWindowMs >= 0
    && isInt(value.maxBufferEvents) && value.maxBufferEvents >= 0
    && isOptNullStr(value.lastTriggeredAt)
    && isInt(value.droppedEventsTotal) && value.droppedEventsTotal >= 0
    && typeof value.createdAt === 'string'
    && typeof value.updatedAt === 'string'
}

export function isWakeListResponse(value: unknown): value is ZbaWakeListResponse {
  return isObj(value)
    && Array.isArray(value.items) && value.items.every(isWakeEndpointSummary)
}

export function isWakeCreateResponse(value: unknown): value is ZbaWakeCreateResponse {
  return isObj(value)
    && isWakeEndpointSummary(value.endpoint)
    && typeof value.secret === 'string' && value.secret.length > 0
}

export function isWakeRotateSecretResponse(value: unknown): value is ZbaWakeRotateSecretResponse {
  return isObj(value)
    && isWakeEndpointSummary(value.endpoint)
    && typeof value.secret === 'string' && value.secret.length > 0
}

export function isWakeDeleteResponse(value: unknown): value is ZbaWakeDeleteResponse {
  return isObj(value)
    && typeof value.deleted === 'boolean'
    && typeof value.endpointId === 'string' && value.endpointId.length > 0
}
