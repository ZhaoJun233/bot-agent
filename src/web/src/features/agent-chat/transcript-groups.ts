import type { ZbaAgentRolloutEntryView } from '../../api/zba'

export type TranscriptBlock =
  | { type: 'entry'; id: string; entry: ZbaAgentRolloutEntryView }
  | {
      type: 'activity'
      id: string
      entries: ZbaAgentRolloutEntryView[]
      seqStart: number
      seqEnd: number
      toolNames: string[]
      truncatedCount: number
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
 * 对话正文（user_input / assistant_message）、压缩摘要与子代理汇报保持独立卡片。
 */
export function groupRolloutEntries(entries: readonly ZbaAgentRolloutEntryView[]): TranscriptBlock[] {
  const blocks: TranscriptBlock[] = []
  let buffer: ZbaAgentRolloutEntryView[] = []

  const flushActivity = (): void => {
    if (buffer.length === 0) return
    const tools = new Set<string>()
    let truncatedCount = 0
    for (const item of buffer) {
      if (item.toolName) tools.add(item.toolName)
      else if (item.kind === 'env_snapshot') tools.add('环境快照')
      else if (item.kind === 'passive_context') tools.add('被动上下文')
      if (item.truncated) truncatedCount += 1
    }
    const first = buffer[0]!
    const last = buffer[buffer.length - 1]!
    blocks.push({
      type: 'activity',
      id: `act-${first.seq}-${last.seq}`,
      entries: buffer,
      seqStart: first.seq,
      seqEnd: last.seq,
      toolNames: [...tools],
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
    case 'prompt': return 'Prompt'
    case 'steer': return 'Steer（优先插队）'
    case 'followup': return 'FollowUp（收尾续跑）'
    case 'context': return 'Context'
    default: return kind
  }
}
