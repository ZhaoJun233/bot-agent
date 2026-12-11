import type { ZbaClient } from './zba'
import { isAgentStreamFrame, type ZbaAgentStreamFrame } from './zba-agent-sessions'

export const SSE_RECONNECT_DELAYS_MS = [1000, 2000, 4000, 8000] as const

export type AgentSessionStreamState = 'connecting' | 'open' | 'reconnecting' | 'closed'

export interface ParsedSseEvent {
  id: string | null
  event: string
  data: string
}

/**
 * 增量 SSE 帧解析器：兼容 LF / CRLF / CR、跨 chunk 切片、多行 data 拼接与 `: heartbeat` 注释行。
 */
export class SseFrameParser {
  private buffer = ''
  private eventId: string | null = null
  private eventType = ''
  private dataLines: string[] = []

  feed(chunk: string): ParsedSseEvent[] {
    if (!chunk) return []
    // 统一行尾，保留末尾孤立 \r 到下一 chunk，避免 \r\n 被切开误判双空行
    const combined = this.buffer + chunk
    let processLen = combined.length
    if (combined.endsWith('\r')) {
      processLen -= 1
      this.buffer = '\r'
    } else {
      this.buffer = ''
    }

    const slice = combined.slice(0, processLen).replace(/\r\n/g, '\n').replace(/\r/g, '\n')
    const full = slice
    const events: ParsedSseEvent[] = []
    let lineStart = 0

    for (let i = 0; i < full.length; i += 1) {
      if (full.charCodeAt(i) !== 10) continue
      const line = full.slice(lineStart, i)
      lineStart = i + 1
      const dispatched = this.processLine(line)
      if (dispatched) events.push(dispatched)
    }

    if (lineStart < full.length) {
      this.buffer = full.slice(lineStart) + this.buffer
    }
    return events
  }

  private processLine(line: string): ParsedSseEvent | null {
    if (line.length === 0) {
      if (this.dataLines.length === 0 && this.eventType.length === 0 && this.eventId === null) {
        return null
      }
      const ev: ParsedSseEvent = {
        id: this.eventId,
        event: this.eventType || 'message',
        data: this.dataLines.join('\n'),
      }
      this.eventId = null
      this.eventType = ''
      this.dataLines = []
      return ev
    }

    if (line.startsWith(':')) {
      return null
    }

    const colonIdx = line.indexOf(':')
    const field = colonIdx === -1 ? line : line.slice(0, colonIdx)
    let value = colonIdx === -1 ? '' : line.slice(colonIdx + 1)
    if (value.startsWith(' ')) value = value.slice(1)

    if (field === 'event') {
      this.eventType = value
    } else if (field === 'data') {
      this.dataLines.push(value)
    } else if (field === 'id' && !value.includes('\0')) {
      this.eventId = value
    }
    return null
  }
}

export interface AgentSessionStreamReadyMeta {
  streamEpoch: string | null
  latestSeq: number | null
  oldestSeq: number | null
  replayGap: boolean
  seqReset: boolean
  activeRunId: string | null
}

export interface AgentSessionStreamOptions {
  client: Pick<ZbaClient, 'openAgentSessionStreamResponse'>
  sessionId: string
  afterSeq?: number
  onFrame: (frame: ZbaAgentStreamFrame) => void
  onReady?: (meta: AgentSessionStreamReadyMeta) => void
  onResync?: (reason: 'seq_reset' | 'replay_gap', meta: AgentSessionStreamReadyMeta) => void
  onStateChange?: (state: AgentSessionStreamState) => void
  onAuthError?: (status: number, code: string) => void
  onFatalError?: (status: number, code: string) => void
  reconnectDelaysMs?: readonly number[]
}

export interface AgentSessionStreamHandle {
  close: () => void
  readonly lastSeq: number
  readonly closed: boolean
}

async function readErrorCode(response: Response): Promise<string> {
  try {
    const text = await response.text()
    if (!text) return 'http_error'
    const parsed = JSON.parse(text) as { error?: { code?: unknown } } | null
    if (parsed && typeof parsed.error?.code === 'string' && parsed.error.code.length > 0) {
      return parsed.error.code
    }
  } catch {
    // 非 JSON 错误正文按默认码处理
  }
  return response.status === 401 ? 'unauthorized' : response.status === 403 ? 'forbidden' : 'http_error'
}

/**
 * 基于 fetch + Authorization: Bearer + ReadableStream 建立断线重连 SSE 流。
 * 禁用原生 EventSource，切会话/锁屏/降级时可立即 abort。
 */
export function connectAgentSessionStream(options: AgentSessionStreamOptions): AgentSessionStreamHandle {
  const delays = options.reconnectDelaysMs && options.reconnectDelaysMs.length > 0
    ? options.reconnectDelaysMs
    : SSE_RECONNECT_DELAYS_MS

  let lastSeq = Number.isFinite(options.afterSeq) && (options.afterSeq ?? 0) > 0
    ? Math.floor(options.afterSeq ?? 0)
    : 0
  let currentStreamEpoch: string | null = null
  let closed = false
  let attempt = 0
  let activeController: AbortController | null = null
  let activeReader: ReadableStreamDefaultReader<Uint8Array> | null = null
  let reconnectTimer: ReturnType<typeof setTimeout> | null = null

  const cleanupAttemptResources = (): void => {
    const reader = activeReader
    activeReader = null
    if (reader) {
      void reader.cancel().catch(() => undefined)
    }
    const ctrl = activeController
    activeController = null
    if (ctrl && !ctrl.signal.aborted) {
      ctrl.abort()
    }
  }

  const scheduleReconnect = (): void => {
    if (closed) return
    const delayMs = delays[Math.min(attempt, delays.length - 1)] ?? 8000
    attempt += 1
    options.onStateChange?.('reconnecting')
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null
      if (!closed) {
        void runLoop()
      }
    }, delayMs)
  }

  const parseReadyMeta = (raw: string): AgentSessionStreamReadyMeta => {
    try {
      const obj = JSON.parse(raw) as Record<string, unknown> | null
      const latestRaw = obj?.latestSeq
      const oldestRaw = obj?.oldestSeq
      return {
        streamEpoch: typeof obj?.streamEpoch === 'string' && obj.streamEpoch.length > 0 ? obj.streamEpoch : null,
        latestSeq: typeof latestRaw === 'number' && Number.isFinite(latestRaw) ? Math.floor(latestRaw) : null,
        oldestSeq: typeof oldestRaw === 'number' && Number.isFinite(oldestRaw) ? Math.floor(oldestRaw) : null,
        replayGap: obj?.replayGap === true,
        seqReset: obj?.seqReset === true,
        activeRunId: typeof obj?.activeRunId === 'string' && obj.activeRunId.length > 0 ? obj.activeRunId : null,
      }
    } catch {
      return {
        streamEpoch: null,
        latestSeq: null,
        oldestSeq: null,
        replayGap: false,
        seqReset: false,
        activeRunId: null,
      }
    }
  }

  const handleParsedEvent = (
    ev: ParsedSseEvent,
    requestedAfterSeq: number,
    onEpochReconnectRequired: () => void
  ): void => {
    if (closed) return
    if (ev.event === 'ready') {
      attempt = 0
      const meta = parseReadyMeta(ev.data)
      const epochChanged = meta.streamEpoch !== null
        && currentStreamEpoch !== null
        && meta.streamEpoch !== currentStreamEpoch
      const seqRegressed = meta.latestSeq !== null && lastSeq > 0 && meta.latestSeq < lastSeq

      // New epoch reached >= old lastSeq before client reconnected: server could not infer seqReset without matching epoch, so abort & re-pull from 0.
      if (epochChanged && !meta.seqReset && requestedAfterSeq > 0) {
        lastSeq = 0
        if (meta.streamEpoch !== null) {
          currentStreamEpoch = meta.streamEpoch
        }
        options.onResync?.('seq_reset', meta)
        onEpochReconnectRequired()
        return
      }

      if (meta.seqReset || epochChanged || seqRegressed) {
        lastSeq = 0
        options.onResync?.('seq_reset', meta)
      } else if (meta.replayGap) {
        options.onResync?.('replay_gap', meta)
      }

      if (meta.streamEpoch !== null) {
        currentStreamEpoch = meta.streamEpoch
      }
      options.onStateChange?.('open')
      options.onReady?.(meta)
      return
    }
    if (!ev.data) return
    let parsed: unknown
    try {
      parsed = JSON.parse(ev.data)
    } catch {
      return
    }
    if (!isAgentStreamFrame(parsed)) return
    // 严格防止跨会话串帧或重连回放重复帧
    if (parsed.sessionId !== options.sessionId) return
    if (parsed.seq <= lastSeq) return
    lastSeq = parsed.seq
    options.onFrame(parsed)
  }

  const runLoop = async (): Promise<void> => {
    if (closed) return
    const requestedAfterSeq = lastSeq
    const requestedEpoch = requestedAfterSeq > 0 ? currentStreamEpoch : null
    options.onStateChange?.(attempt === 0 ? 'connecting' : 'reconnecting')
    const controller = new AbortController()
    activeController = controller

    let response: Response
    try {
      response = await options.client.openAgentSessionStreamResponse(
        options.sessionId,
        requestedAfterSeq,
        controller.signal,
        requestedEpoch
      )
    } catch {
      if (closed || controller.signal.aborted) return
      cleanupAttemptResources()
      scheduleReconnect()
      return
    }

    if (closed || controller.signal.aborted) {
      cleanupAttemptResources()
      return
    }

    if (!response.ok) {
      const code = await readErrorCode(response)
      cleanupAttemptResources()
      if (closed) return
      if (response.status === 401 || response.status === 403) {
        closed = true
        options.onStateChange?.('closed')
        options.onAuthError?.(response.status, code)
        return
      }
      if (response.status === 400 || response.status === 404 || response.status === 405) {
        closed = true
        options.onStateChange?.('closed')
        options.onFatalError?.(response.status, code)
        return
      }
      scheduleReconnect()
      return
    }

    const body = response.body
    if (!body) {
      cleanupAttemptResources()
      if (!closed) scheduleReconnect()
      return
    }

    attempt = 0
    options.onStateChange?.('open')
    const parser = new SseFrameParser()
    const decoder = new TextDecoder('utf-8', { fatal: false })
    const reader = body.getReader()
    activeReader = reader
    let forceImmediateReconnect = false
    const triggerImmediateEpochReconnect = (): void => {
      forceImmediateReconnect = true
      cleanupAttemptResources()
    }

    try {
      while (!closed && !forceImmediateReconnect && !controller.signal.aborted) {
        const { value, done } = await reader.read()
        if (done) break
        if (!value || value.byteLength === 0) continue
        const text = decoder.decode(value, { stream: true })
        for (const ev of parser.feed(text)) {
          handleParsedEvent(ev, requestedAfterSeq, triggerImmediateEpochReconnect)
          if (closed || forceImmediateReconnect || controller.signal.aborted) break
        }
      }
      if (!closed && !forceImmediateReconnect && !controller.signal.aborted) {
        const tail = decoder.decode()
        if (tail) {
          for (const ev of parser.feed(tail)) {
            handleParsedEvent(ev, requestedAfterSeq, triggerImmediateEpochReconnect)
            if (closed || forceImmediateReconnect || controller.signal.aborted) break
          }
        }
      }
    } catch {
      // 网络中断或 abort
    } finally {
      cleanupAttemptResources()
    }

    if (!closed) {
      if (forceImmediateReconnect) {
        void runLoop()
      } else {
        scheduleReconnect()
      }
    }
  }

  void runLoop()

  return {
    get lastSeq() {
      return lastSeq
    },
    get closed() {
      return closed
    },
    close() {
      if (closed) return
      closed = true
      if (reconnectTimer !== null) {
        clearTimeout(reconnectTimer)
        reconnectTimer = null
      }
      cleanupAttemptResources()
      options.onStateChange?.('closed')
    },
  }
}
