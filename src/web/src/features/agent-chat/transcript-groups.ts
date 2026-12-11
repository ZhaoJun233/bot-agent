import type { ZbaAgentRolloutEntryView } from '../../api/zba'

export type TranscriptBlock =
  | { type: 'entry'; id: string; entry: ZbaAgentRolloutEntryView }
  | {
      type: 'activity'
      id: string
      runId: string
      entries: ZbaAgentRolloutEntryView[]
      seqStart: number
      seqEnd: number
      toolNames: string[]
      toolCount: number
      truncatedCount: number
    }

export type ActivityTimelineItem =
  | {
      type: 'tool'
      id: string
      toolCallId: string
      toolName: string
      argsSummary: string
      argumentsText: string
      outputText: string
      status: 'running' | 'completed' | 'failed'
      durationMs: number | null
      autoApproved: boolean
      truncated: boolean
      seqLabel: string
    }
  | {
      type: 'misc'
      id: string
      entry: ZbaAgentRolloutEntryView
    }

const ACTIVITY_KINDS = new Set([
  'tool_call',
  'tool_result',
  'env_snapshot',
  'passive_context',
])

export function isActivityRolloutKind(kind: string): boolean {
  return ACTIVITY_KINDS.has(kind)
}

/**
 * 将连续的工具调用、工具输出、环境快照与被动上下文折叠为一个 Activity Line。
 * 对话正文（user_input / assistant_message / reasoning）、压缩摘要与子代理汇报保持独立带。
 */
export function groupRolloutEntries(entries: readonly ZbaAgentRolloutEntryView[]): TranscriptBlock[] {
  const blocks: TranscriptBlock[] = []
  let buffer: ZbaAgentRolloutEntryView[] = []

  const flushActivity = (): void => {
    if (buffer.length === 0) return
    const tools = new Set<string>()
    const pairedIds = new Set<string>()
    let fallbackToolCount = 0
    let truncatedCount = 0
    let runId = ''

    for (const item of buffer) {
      if (!runId && item.runId) runId = item.runId
      if (item.toolName) tools.add(item.toolName)
      else if (item.kind === 'env_snapshot') tools.add('环境快照')
      else if (item.kind === 'passive_context') tools.add('被动上下文')

      if (item.kind === 'tool_call' || item.kind === 'tool_result') {
        if (item.toolCallId) {
          pairedIds.add(item.toolCallId)
        } else if (item.kind === 'tool_call') {
          fallbackToolCount += 1
        }
      }
      if (item.truncated) truncatedCount += 1
    }
    const first = buffer[0]!
    const last = buffer[buffer.length - 1]!
    blocks.push({
      type: 'activity',
      id: `act-${first.seq}-${last.seq}`,
      runId,
      entries: buffer,
      seqStart: first.seq,
      seqEnd: last.seq,
      toolNames: [...tools],
      toolCount: pairedIds.size + fallbackToolCount,
      truncatedCount,
    })
    buffer = []
  }

  for (const entry of entries) {
    if (isActivityRolloutKind(entry.kind)) {
      buffer.push(entry)
    } else {
      flushActivity()
      blocks.push({
        type: 'entry',
        id: entry.entryId,
        entry,
      })
    }
  }
  flushActivity()
  return blocks
}

function safeParseJsonObject(raw: string): Record<string, unknown> | null {
  const trimmed = raw.trim()
  if (!trimmed || (trimmed[0] !== '{' && trimmed[0] !== '[')) return null
  try {
    const parsed = JSON.parse(trimmed) as unknown
    if (typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed)) {
      return parsed as Record<string, unknown>
    }
  } catch {
    // 非 JSON 忽略
  }
  return null
}

function extractFirstString(obj: Record<string, unknown> | null, keys: readonly string[]): string {
  if (!obj) return ''
  for (const key of keys) {
    const val = obj[key]
    if (typeof val === 'string' && val.trim().length > 0) {
      return val.trim()
    }
  }
  return ''
}

export function summarizeToolArguments(argumentsText: string, fallbackText = ''): string {
  const parsed = safeParseJsonObject(argumentsText)
  const keyVal = extractFirstString(parsed, ['path', 'cwd', 'command', 'cmd', 'query', 'pattern', 'url', 'sessionId', 'targetId', 'name'])
  const raw = keyVal || fallbackText.trim() || argumentsText.trim()
  if (!raw || raw === '{}') return ''
  const singleLine = raw.replace(/\s+/g, ' ').trim()
  return singleLine.length > 72 ? `${singleLine.slice(0, 71)}…` : singleLine
}

export function formatMaybeJson(raw: string): string {
  const trimmed = raw.trim()
  if (!trimmed || trimmed === '{}') return raw
  if (trimmed[0] === '{' || trimmed[0] === '[') {
    try {
      return JSON.stringify(JSON.parse(trimmed), null, 2)
    } catch {
      return raw
    }
  }
  return raw
}

/**
 * 按 toolCallId 将 tool_call 与 tool_result 聚合成结构化工具卡片；保留 env_snapshot 等上下文记录。
 */
export function pairActivityItems(entries: readonly ZbaAgentRolloutEntryView[]): ActivityTimelineItem[] {
  const items: ActivityTimelineItem[] = []
  const byCallId = new Map<string, Extract<ActivityTimelineItem, { type: 'tool' }>>()

  for (const entry of entries) {
    if (entry.kind === 'tool_call' || entry.kind === 'tool_result') {
      const payload = safeParseJsonObject(entry.payloadJson)
      const callId = entry.toolCallId?.trim() ?? ''
      const existing = callId ? byCallId.get(callId) : undefined

      if (entry.kind === 'tool_call') {
        const rawArgs = entry.contentText.trim().length > 0 ? entry.contentText : entry.payloadJson
        const formattedArgs = formatMaybeJson(rawArgs)
        const argsSummary = summarizeToolArguments(rawArgs, entry.contentText)
        const autoApproved = payload?.autoApproved === true

        if (existing) {
          existing.toolName = entry.toolName || existing.toolName
          existing.argumentsText = formattedArgs || existing.argumentsText
          existing.argsSummary = argsSummary || existing.argsSummary
          existing.autoApproved = existing.autoApproved || autoApproved
          existing.truncated = existing.truncated || entry.truncated
          if (!existing.seqLabel.includes(String(entry.seq))) {
            existing.seqLabel = `第 ${entry.seq} 步 · ${existing.seqLabel}`
          }
          continue
        }

        const card: Extract<ActivityTimelineItem, { type: 'tool' }> = {
          type: 'tool',
          id: callId ? `pair-${callId}` : entry.entryId,
          toolCallId: callId,
          toolName: entry.toolName || 'tool',
          argsSummary,
          argumentsText: formattedArgs,
          outputText: '',
          status: 'running',
          durationMs: null,
          autoApproved,
          truncated: entry.truncated,
          seqLabel: `第 ${entry.seq} 步`,
        }
        if (callId) byCallId.set(callId, card)
        items.push(card)
        continue
      }

      // tool_result
      const okFlag = typeof payload?.ok === 'boolean' ? payload.ok : true
      const durationMs = typeof payload?.durationMs === 'number' && Number.isFinite(payload.durationMs)
        ? payload.durationMs
        : null
      const autoApproved = payload?.autoApproved === true
      const outputText = entry.contentText.trim().length > 0 ? entry.contentText : entry.payloadJson

      if (existing) {
        existing.outputText = outputText
        existing.status = okFlag ? 'completed' : 'failed'
        existing.durationMs = durationMs ?? existing.durationMs
        existing.autoApproved = existing.autoApproved || autoApproved
        existing.truncated = existing.truncated || entry.truncated
        existing.seqLabel = `${existing.seqLabel} → ${entry.seq}`
        continue
      }

      const orphanResult: Extract<ActivityTimelineItem, { type: 'tool' }> = {
        type: 'tool',
        id: callId ? `pair-${callId}-${entry.seq}` : entry.entryId,
        toolCallId: callId,
        toolName: entry.toolName || 'tool',
        argsSummary: '',
        argumentsText: '',
        outputText,
        status: okFlag ? 'completed' : 'failed',
        durationMs,
        autoApproved,
        truncated: entry.truncated,
        seqLabel: `第 ${entry.seq} 步`,
      }
      if (callId) byCallId.set(callId, orphanResult)
      items.push(orphanResult)
      continue
    }

    items.push({
      type: 'misc',
      id: entry.entryId,
      entry,
    })
  }

  return items
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`
  return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`
}

export function rolloutKindLabel(kind: string): string {
  switch (kind) {
    case 'user_input': return '用户输入'
    case 'assistant_message': return '助手回复'
    case 'reasoning': return '思考过程'
    case 'compaction_summary': return '压缩摘要'
    case 'subagent_report': return '子代理汇报'
    case 'system_notice': return '系统通知'
    case 'tool_call': return '工具调用'
    case 'tool_result': return '工具结果'
    case 'env_snapshot': return '环境快照'
    case 'passive_context': return '被动上下文'
    default: return kind
  }
}

export function inputKindLabel(kind: string): string {
  switch (kind) {
    case 'prompt': return '直接发送'
    case 'steer': return '优先插队 (Steer)'
    case 'followup': return '顺延排队'
    case 'context': return '上下文补充'
    default: return kind
  }
}
