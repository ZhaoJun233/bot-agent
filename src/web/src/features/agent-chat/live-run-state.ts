import type { ZbaAgentStreamFrame } from '../../api/zba-agent-sessions'

export type LiveToolStatus = 'building' | 'running' | 'waiting_approval' | 'completed' | 'failed'

export interface LiveToolCallState {
  toolCallId: string
  toolName: string
  argumentsJson: string
  outputText: string
  status: LiveToolStatus
  ok: boolean | null
  durationMs: number | null
  autoApproved: boolean
  reasonCode: string | null
  startedAtMs: number
  truncated: boolean
}

export interface LiveRunStepState {
  stepIndex: number
  reasoningText: string
  reasoningActive: boolean
  reasoningStartedAtMs: number | null
  reasoningDurationMs: number | null
  assistantText: string
  assistantActive: boolean
  tools: readonly LiveToolCallState[]
}

export interface LiveRunState {
  sessionId: string
  runId: string
  status: 'running' | 'completed' | 'failed' | 'cancelled'
  reasonCode: string | null
  startedAtMs: number
  lastSeq: number
  hasRunStart: boolean
  steps: readonly LiveRunStepState[]
  awaitingPersistence: boolean
}

const MAX_LIVE_OUTPUT_CHARS = 65_536

function appendBounded(prev: string, delta: string, limit: number): { text: string; truncated: boolean } {
  if (!delta) return { text: prev, truncated: prev.length >= limit }
  if (prev.length >= limit) return { text: prev, truncated: true }
  const remaining = limit - prev.length
  if (delta.length <= remaining) {
    return { text: prev + delta, truncated: false }
  }
  return { text: prev + delta.slice(0, remaining), truncated: true }
}

function parseTimestampMs(timestamp: string, fallbackMs: number): number {
  const ms = Date.parse(timestamp)
  return Number.isFinite(ms) ? ms : fallbackMs
}

function createEmptyStep(stepIndex: number): LiveRunStepState {
  return {
    stepIndex,
    reasoningText: '',
    reasoningActive: false,
    reasoningStartedAtMs: null,
    reasoningDurationMs: null,
    assistantText: '',
    assistantActive: false,
    tools: [],
  }
}

function ensureStep(steps: readonly LiveRunStepState[], stepIndex: number): LiveRunStepState[] {
  const normalized = stepIndex >= 1 ? stepIndex : 1
  if (steps.some((step) => step.stepIndex === normalized)) {
    return [...steps]
  }
  return [...steps, createEmptyStep(normalized)].sort((a, b) => a.stepIndex - b.stepIndex)
}

function updateStep(
  steps: readonly LiveRunStepState[],
  stepIndex: number,
  updater: (step: LiveRunStepState) => LiveRunStepState
): LiveRunStepState[] {
  const normalized = stepIndex >= 1 ? stepIndex : 1
  const ensured = ensureStep(steps, normalized)
  return ensured.map((step) => (step.stepIndex === normalized ? updater(step) : step))
}

function closeReasoningInStep(step: LiveRunStepState, nowMs: number, explicitDurationMs?: number | null): LiveRunStepState {
  if (!step.reasoningActive && explicitDurationMs == null) return step
  const computedMs = explicitDurationMs != null
    ? explicitDurationMs
    : step.reasoningDurationMs != null
      ? step.reasoningDurationMs
      : step.reasoningStartedAtMs !== null
        ? Math.max(0, nowMs - step.reasoningStartedAtMs)
        : 0
  return {
    ...step,
    reasoningActive: false,
    reasoningDurationMs: computedMs,
  }
}

function upsertTool(
  tools: readonly LiveToolCallState[],
  toolCallId: string,
  toolName: string,
  nowMs: number,
  updater: (prev: LiveToolCallState) => LiveToolCallState
): LiveToolCallState[] {
  const key = toolCallId || toolName || `tool-${tools.length + 1}`
  const idx = tools.findIndex((t) => t.toolCallId === key)
  const existing: LiveToolCallState = idx >= 0
    ? tools[idx]!
    : {
        toolCallId: key,
        toolName: toolName || 'tool',
        argumentsJson: '',
        outputText: '',
        status: 'building',
        ok: null,
        durationMs: null,
        autoApproved: false,
        reasonCode: null,
        startedAtMs: nowMs,
        truncated: false,
      }
  const updated = updater({
    ...existing,
    toolName: toolName || existing.toolName,
  })
  if (idx >= 0) {
    const copy = [...tools]
    copy[idx] = updated
    return copy
  }
  return [...tools, updated]
}

/**
 * 纯状态归约器：将实时 AgentStreamFrame 归并为按 step 组织的 LiveRunState，
 * 支持断线重连跳过 run_started 直接从中间帧恢复。
 */
export function applyStreamFrame(
  current: LiveRunState | null,
  frame: ZbaAgentStreamFrame,
  nowMs = Date.now()
): LiveRunState {
  const frameMs = parseTimestampMs(frame.timestamp, nowMs)
  const isNewRun = !current
    || current.sessionId !== frame.sessionId
    || current.runId !== frame.runId

  const base: LiveRunState = isNewRun
    ? {
        sessionId: frame.sessionId,
        runId: frame.runId,
        status: 'running',
        reasonCode: null,
        startedAtMs: frameMs,
        lastSeq: frame.seq,
        hasRunStart: frame.kind === 'run_started',
        steps: [],
        awaitingPersistence: false,
      }
    : {
        ...current,
        lastSeq: Math.max(current.lastSeq, frame.seq),
      }

  switch (frame.kind) {
    case 'run_started':
      return {
        ...base,
        status: 'running',
        startedAtMs: frameMs,
        hasRunStart: true,
        awaitingPersistence: false,
      }

    case 'step_started':
      return {
        ...base,
        steps: ensureStep(base.steps, frame.stepIndex),
      }

    case 'reasoning_delta': {
      const delta = frame.text ?? ''
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => ({
          ...step,
          reasoningText: step.reasoningText + delta,
          reasoningActive: true,
          reasoningStartedAtMs: step.reasoningStartedAtMs ?? frameMs,
        })),
      }
    }

    case 'reasoning_done':
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) =>
          closeReasoningInStep(step, frameMs, frame.durationMs ?? null)
        ),
      }

    case 'assistant_delta': {
      const delta = frame.text ?? ''
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => {
          const closed = closeReasoningInStep(step, frameMs)
          return {
            ...closed,
            assistantText: closed.assistantText + delta,
            assistantActive: true,
          }
        }),
      }
    }

    case 'assistant_done':
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => {
          const closed = closeReasoningInStep(step, frameMs)
          return {
            ...closed,
            assistantActive: false,
          }
        }),
      }

    case 'tool_call_delta': {
      const callId = frame.toolCallId ?? ''
      const toolName = frame.toolName ?? ''
      const argsDelta = frame.argumentsJson ?? ''
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => {
          const closed = closeReasoningInStep(step, frameMs)
          return {
            ...closed,
            assistantActive: false,
            tools: upsertTool(closed.tools, callId, toolName, frameMs, (tool) => ({
              ...tool,
              argumentsJson: tool.argumentsJson + argsDelta,
              status: tool.status === 'completed' || tool.status === 'failed' ? tool.status : 'building',
            })),
          }
        }),
      }
    }

    case 'tool_call_started': {
      const callId = frame.toolCallId ?? ''
      const toolName = frame.toolName ?? ''
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => {
          const closed = closeReasoningInStep(step, frameMs)
          return {
            ...closed,
            assistantActive: false,
            tools: upsertTool(closed.tools, callId, toolName, frameMs, (tool) => ({
              ...tool,
              argumentsJson: frame.argumentsJson ?? tool.argumentsJson,
              status: 'running',
              autoApproved: Boolean(frame.autoApproved ?? tool.autoApproved),
              startedAtMs: frameMs,
            })),
          }
        }),
      }
    }

    case 'approval_waiting': {
      const callId = frame.toolCallId ?? ''
      const toolName = frame.toolName ?? ''
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => ({
          ...step,
          tools: upsertTool(step.tools, callId, toolName, frameMs, (tool) => ({
            ...tool,
            argumentsJson: frame.argumentsJson ?? tool.argumentsJson,
            status: 'waiting_approval',
            reasonCode: frame.reasonCode ?? tool.reasonCode,
          })),
        })),
      }
    }

    case 'tool_call_output_delta': {
      const callId = frame.toolCallId ?? ''
      const toolName = frame.toolName ?? ''
      const chunk = frame.text ?? ''
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => ({
          ...step,
          tools: upsertTool(step.tools, callId, toolName, frameMs, (tool) => {
            const appended = appendBounded(tool.outputText, chunk, MAX_LIVE_OUTPUT_CHARS)
            return {
              ...tool,
              status: tool.status === 'completed' || tool.status === 'failed' ? tool.status : 'running',
              outputText: appended.text,
              truncated: tool.truncated || appended.truncated,
            }
          }),
        })),
      }
    }

    case 'tool_call_completed': {
      const callId = frame.toolCallId ?? ''
      const toolName = frame.toolName ?? ''
      const succeeded = frame.ok !== false
      return {
        ...base,
        steps: updateStep(base.steps, frame.stepIndex, (step) => ({
          ...step,
          tools: upsertTool(step.tools, callId, toolName, frameMs, (tool) => ({
            ...tool,
            status: succeeded ? 'completed' : 'failed',
            ok: succeeded,
            durationMs: frame.durationMs ?? Math.max(0, frameMs - tool.startedAtMs),
            autoApproved: Boolean(frame.autoApproved ?? tool.autoApproved),
            reasonCode: frame.reasonCode ?? tool.reasonCode,
          })),
        })),
      }
    }

    case 'run_completed':
    case 'run_failed':
    case 'run_cancelled': {
      const terminalStatus = frame.kind === 'run_completed'
        ? 'completed'
        : frame.kind === 'run_failed'
          ? 'failed'
          : 'cancelled'
      return {
        ...base,
        status: terminalStatus,
        reasonCode: frame.reasonCode ?? null,
        awaitingPersistence: true,
        steps: base.steps.map((step) => ({
          ...closeReasoningInStep(step, frameMs),
          assistantActive: false,
        })),
      }
    }
  }
}
