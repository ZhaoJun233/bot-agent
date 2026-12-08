import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ZbaClient, type ZbaAgentStreamFrame } from '../../src/api/zba'
import {
  connectAgentSessionStream,
  SseFrameParser,
  SSE_RECONNECT_DELAYS_MS,
} from '../../src/api/zba-agent-stream'
import { applyStreamFrame } from '../../src/features/agent-chat/live-run-state'

function sseStreamFromChunks(chunks: string[], holdOpen = false): ReadableStream<Uint8Array> {
  const encoder = new TextEncoder()
  return new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) {
        controller.enqueue(encoder.encode(chunk))
      }
      if (!holdOpen) {
        controller.close()
      }
    },
  })
}

function makeFrame(overrides: Partial<ZbaAgentStreamFrame>): ZbaAgentStreamFrame {
  return {
    seq: 1,
    sessionId: 'sess-1',
    runId: 'run-1',
    stepIndex: 1,
    kind: 'step_started',
    timestamp: '2026-12-07T12:00:00.000Z',
    ...overrides,
  }
}

describe('SseFrameParser & Bearer-SSE client', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('parses chunked CRLF SSE frames, heartbeat comments, and multiline data', () => {
    const parser = new SseFrameParser()
    const e1 = parser.feed(': heartbeat\r\nevent: ready\r')
    expect(e1).toEqual([])

    const e2 = parser.feed('\ndata: {"ok":true}\r\n\r\nid: 7\nevent: reasoning_delta\ndata: {"a":\ndata: 1}\n\n')
    expect(e2).toEqual([
      { id: null, event: 'ready', data: '{"ok":true}' },
      { id: '7', event: 'reasoning_delta', data: '{"a":\n1}' },
    ])
  })

  it('sends Authorization Bearer header (never URL query token), dedups seq, guards sessionId, and reconnects with afterSeq & 1s/2s/4s/8s backoff', async () => {
    const seenUrls: string[] = []
    const seenAuths: Array<string | null> = []
    let callCount = 0

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      seenUrls.push(url)
      const headers = new Headers(init?.headers)
      seenAuths.push(headers.get('Authorization'))
      callCount += 1

      if (callCount === 1) {
        // First connection emits ready + seq 1 + cross-session frame + duplicate seq 1, then closes (simulating drop)
        const f1 = makeFrame({ seq: 1, sessionId: 'sess-1', kind: 'reasoning_delta', text: '分析' })
        const foreign = makeFrame({ seq: 2, sessionId: 'sess-other', kind: 'assistant_delta', text: 'leak' })
        const dup = makeFrame({ seq: 1, sessionId: 'sess-1', kind: 'reasoning_delta', text: '重复' })
        return new Response(sseStreamFromChunks([
          'event: ready\ndata: {"ok":true}\n\n',
          `id: 1\nevent: reasoning_delta\ndata: ${JSON.stringify(f1)}\n\n`,
          `id: 2\nevent: assistant_delta\ndata: ${JSON.stringify(foreign)}\n\n`,
          `id: 1\nevent: reasoning_delta\ndata: ${JSON.stringify(dup)}\n\n`,
        ]), { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
      }

      if (callCount === 2) {
        // Second connection fails with 503 -> triggers next backoff (1s on first drop, 2s on 2nd failure)
        return new Response('busy', { status: 503 })
      }

      const f3 = makeFrame({ seq: 3, sessionId: 'sess-1', kind: 'assistant_delta', text: '恢复正文' })
      return new Response(sseStreamFromChunks([
        'event: ready\ndata: {"ok":true}\n\n',
        `id: 3\nevent: assistant_delta\ndata: ${JSON.stringify(f3)}\n\n`,
      ], true), { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
    })

    const client = new ZbaClient({
      baseUrl: '/zba/v1',
      token: 'secret-admin-tok',
      fetchImpl: fetchMock as unknown as typeof fetch,
    })

    const frames: ZbaAgentStreamFrame[] = []
    const states: string[] = []
    const handle = connectAgentSessionStream({
      client,
      sessionId: 'sess-1',
      onFrame: (frame) => frames.push(frame),
      onStateChange: (state) => states.push(state),
    })

    expect(SSE_RECONNECT_DELAYS_MS).toEqual([1000, 2000, 4000, 8000])

    // Flush initial stream read & close
    await vi.advanceTimersByTimeAsync(10)
    expect(frames.map((f) => f.text)).toEqual(['分析'])
    expect(seenUrls[0]).toBe('/zba/v1/agent/sessions/sess-1/stream?afterSeq=0')
    expect(seenUrls[0]).not.toContain('secret-admin-tok')
    expect(seenAuths[0]).toBe('Bearer secret-admin-tok')
    expect(states).toContain('reconnecting')

    // First reconnect after 1000ms (with afterSeq=1)
    await vi.advanceTimersByTimeAsync(1000)
    expect(callCount).toBe(2)
    expect(seenUrls[1]).toBe('/zba/v1/agent/sessions/sess-1/stream?afterSeq=1')

    // Second reconnect waits 2000ms (still afterSeq=1), verify before 2000ms it hasn't fired
    await vi.advanceTimersByTimeAsync(1900)
    expect(callCount).toBe(2)
    await vi.advanceTimersByTimeAsync(150)
    expect(callCount).toBe(3)
    expect(frames.map((f) => `${f.seq}:${f.text}`)).toEqual(['1:分析', '3:恢复正文'])

    // close() aborts active request and prevents any post-close reconnect
    handle.close()
    expect(handle.closed).toBe(true)
    await vi.advanceTimersByTimeAsync(10_000)
    expect(callCount).toBe(3)
  })

  it('stops permanently on 401/403 auth errors and aborts immediately on close', async () => {
    let capturedSignal: AbortSignal | null | undefined
    let callCount = 0

    const client = new ZbaClient({
      baseUrl: '/zba/v1',
      token: 'read-tok',
      fetchImpl: vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
        capturedSignal = init?.signal
        callCount += 1
        return new Response(JSON.stringify({ error: { code: 'forbidden' } }), {
          status: 403,
          headers: { 'Content-Type': 'application/json' },
        })
      }) as unknown as typeof fetch,
    })

    const authErrors: Array<{ status: number; code: string }> = []
    const handle = connectAgentSessionStream({
      client,
      sessionId: 'sess-1',
      onFrame: () => undefined,
      onAuthError: (status, code) => authErrors.push({ status, code }),
    })

    await vi.advanceTimersByTimeAsync(20)
    expect(authErrors).toEqual([{ status: 403, code: 'forbidden' }])
    expect(handle.closed).toBe(true)
    expect(capturedSignal).toBeDefined()

    await vi.advanceTimersByTimeAsync(10_000)
    expect(callCount).toBe(1)
  })

  it('sends epoch on reconnect for seqReset and aborts+re-pulls afterSeq=0 immediately if epochChanged arrives with seqReset=false', async () => {
    let callCount = 0
    const seenUrls: string[] = []
    const resyncEvents: Array<{ reason: string; streamEpoch: string | null }> = []
    const receivedFrames: Array<{ seq: number; text?: string | null }> = []

    const client = new ZbaClient({
      baseUrl: '/zba/v1',
      token: 'secret-admin-tok',
      fetchImpl: vi.fn(async (url: RequestInfo | URL) => {
        seenUrls.push(String(url))
        callCount += 1
        if (callCount === 1) {
          // Server sees stale afterSeq=80 -> reports seqReset=true and emits fresh seq=1..10
          const f1 = makeFrame({ seq: 1, sessionId: 'sess-1', kind: 'assistant_delta', text: '重启首帧' })
          const f10 = makeFrame({ seq: 10, sessionId: 'sess-1', kind: 'assistant_delta', text: '第十帧' })
          return new Response(sseStreamFromChunks([
            'event: ready\ndata: {"ok":true,"streamEpoch":"hub2:ep1","latestSeq":10,"oldestSeq":1,"replayGap":false,"seqReset":true,"activeRunId":"r-new"}\n\n',
            `id: 1\nevent: assistant_delta\ndata: ${JSON.stringify(f1)}\n\n`,
            `id: 10\nevent: assistant_delta\ndata: ${JSON.stringify(f10)}\n\n`,
          ]), { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
        }
        if (callCount === 2) {
          // Client sends ?afterSeq=10&epoch=hub2%3Aep1; simulate a stub where server still answers seqReset=false & latestSeq=15 (>= 10), returning only 11..15
          const f11 = makeFrame({ seq: 11, sessionId: 'sess-1', kind: 'assistant_delta', text: '不该先吃11' })
          return new Response(sseStreamFromChunks([
            'event: ready\ndata: {"ok":true,"streamEpoch":"hub3:ep2","latestSeq":15,"oldestSeq":1,"replayGap":false,"seqReset":false,"activeRunId":"r-new2"}\n\n',
            `id: 11\nevent: assistant_delta\ndata: ${JSON.stringify(f11)}\n\n`,
          ]), { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
        }
        if (callCount === 3) {
          // Immediate zero-delay fallback reconnect with afterSeq=0 recovers frames 1..15
          const f1 = makeFrame({ seq: 1, sessionId: 'sess-1', kind: 'assistant_delta', text: '新纪元1' })
          const f15 = makeFrame({ seq: 15, sessionId: 'sess-1', kind: 'assistant_delta', text: '新纪元15' })
          return new Response(sseStreamFromChunks([
            'event: ready\ndata: {"ok":true,"streamEpoch":"hub3:ep2","latestSeq":15,"oldestSeq":1,"replayGap":false,"seqReset":false,"activeRunId":"r-new2"}\n\n',
            `id: 1\nevent: assistant_delta\ndata: ${JSON.stringify(f1)}\n\n`,
            `id: 15\nevent: assistant_delta\ndata: ${JSON.stringify(f15)}\n\n`,
          ]), { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
        }
        // Fourth call sends ?afterSeq=15&epoch=hub3%3Aep2; server reports replayGap and server-inferred seqReset=true
        const f1New = makeFrame({ seq: 1, sessionId: 'sess-1', kind: 'assistant_delta', text: '服务端纪元重置1' })
        return new Response(sseStreamFromChunks([
          'event: ready\ndata: {"ok":true,"streamEpoch":"hub3:ep2","latestSeq":600,"oldestSeq":89,"replayGap":true,"seqReset":false,"activeRunId":"r-new2"}\n\n',
          'event: ready\ndata: {"ok":true,"streamEpoch":"hub4:ep3","latestSeq":20,"oldestSeq":1,"replayGap":false,"seqReset":true,"activeRunId":"r-new3"}\n\n',
          `id: 1\nevent: assistant_delta\ndata: ${JSON.stringify(f1New)}\n\n`,
        ], true), { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
      }) as unknown as typeof fetch,
    })

    const handle = connectAgentSessionStream({
      client,
      sessionId: 'sess-1',
      afterSeq: 80,
      onResync: (reason, meta) => resyncEvents.push({ reason, streamEpoch: meta.streamEpoch }),
      onFrame: (frame) => receivedFrames.push({ seq: frame.seq, text: frame.text }),
    })

    await vi.advanceTimersByTimeAsync(20)
    expect(seenUrls[0]).toBe('/zba/v1/agent/sessions/sess-1/stream?afterSeq=80')
    expect(receivedFrames.map((f) => `${f.seq}:${f.text}`)).toEqual(['1:重启首帧', '10:第十帧'])
    expect(handle.lastSeq).toBe(10)

    // After 1000ms reconnect backoff, call 2 sends &epoch=hub2%3Aep1, detects epochChanged+seqReset=false -> immediate zero-delay call 3 (?afterSeq=0)!
    await vi.advanceTimersByTimeAsync(1000)
    expect(seenUrls[1]).toBe('/zba/v1/agent/sessions/sess-1/stream?afterSeq=10&epoch=hub2%3Aep1')
    expect(seenUrls[2]).toBe('/zba/v1/agent/sessions/sess-1/stream?afterSeq=0')
    expect(receivedFrames.map((f) => `${f.seq}:${f.text}`)).toEqual([
      '1:重启首帧',
      '10:第十帧',
      '1:新纪元1',
      '15:新纪元15',
    ])

    // Next reconnect sends &epoch=hub3%3Aep2 -> replayGap + server seqReset=true delivers 1..20 without extra reconnect
    await vi.advanceTimersByTimeAsync(1000)
    expect(seenUrls[3]).toBe('/zba/v1/agent/sessions/sess-1/stream?afterSeq=15&epoch=hub3%3Aep2')
    expect(receivedFrames.map((f) => `${f.seq}:${f.text}`)).toEqual([
      '1:重启首帧',
      '10:第十帧',
      '1:新纪元1',
      '15:新纪元15',
      '1:服务端纪元重置1',
    ])
    expect(resyncEvents).toEqual([
      { reason: 'seq_reset', streamEpoch: 'hub2:ep1' },
      { reason: 'seq_reset', streamEpoch: 'hub3:ep2' },
      { reason: 'replay_gap', streamEpoch: 'hub3:ep2' },
      { reason: 'seq_reset', streamEpoch: 'hub4:ep3' },
    ])
    handle.close()
  })
})

describe('applyStreamFrame reducer', () => {
  it('reduces reasoning, tool execution lifecycle, output capping, and assistant streaming', () => {
    let state = applyStreamFrame(null, makeFrame({ seq: 1, kind: 'run_started' }), 1000)
    state = applyStreamFrame(state, makeFrame({ seq: 2, kind: 'reasoning_delta', text: '先检查文件' }), 1100)
    expect(state.steps[0]?.reasoningActive).toBe(true)

    state = applyStreamFrame(state, makeFrame({ seq: 3, kind: 'reasoning_done', durationMs: 420 }), 1520)
    expect(state.steps[0]?.reasoningActive).toBe(false)
    expect(state.steps[0]?.reasoningDurationMs).toBe(420)

    state = applyStreamFrame(state, makeFrame({
      seq: 4,
      kind: 'tool_call_delta',
      toolCallId: 'tc-1',
      toolName: 'read_file',
      argumentsJson: '{"path":"pack',
    }), 1600)
    expect(state.steps[0]?.tools[0]?.status).toBe('building')

    state = applyStreamFrame(state, makeFrame({
      seq: 5,
      kind: 'tool_call_started',
      toolCallId: 'tc-1',
      toolName: 'read_file',
      argumentsJson: '{"path":"package.json"}',
      autoApproved: true,
    }), 1650)
    expect(state.steps[0]?.tools[0]?.status).toBe('running')
    expect(state.steps[0]?.tools[0]?.autoApproved).toBe(true)

    state = applyStreamFrame(state, makeFrame({
      seq: 6,
      kind: 'approval_waiting',
      toolCallId: 'tc-1',
      toolName: 'read_file',
      reasonCode: 'apr-1',
    }), 1700)
    expect(state.steps[0]?.tools[0]?.status).toBe('waiting_approval')

    state = applyStreamFrame(state, makeFrame({
      seq: 7,
      kind: 'tool_call_output_delta',
      toolCallId: 'tc-1',
      toolName: 'read_file',
      text: '{"name":"botagent-web"}',
    }), 1800)
    expect(state.steps[0]?.tools[0]?.outputText).toBe('{"name":"botagent-web"}')

    state = applyStreamFrame(state, makeFrame({
      seq: 8,
      kind: 'tool_call_completed',
      toolCallId: 'tc-1',
      toolName: 'read_file',
      ok: true,
      durationMs: 190,
      autoApproved: true,
    }), 1890)
    expect(state.steps[0]?.tools[0]?.status).toBe('completed')
    expect(state.steps[0]?.tools[0]?.durationMs).toBe(190)

    state = applyStreamFrame(state, makeFrame({
      seq: 9,
      stepIndex: 2,
      kind: 'assistant_delta',
      text: '已完成检查。',
    }), 2000)
    expect(state.steps).toHaveLength(2)
    expect(state.steps[1]?.assistantActive).toBe(true)

    state = applyStreamFrame(state, makeFrame({
      seq: 10,
      stepIndex: 2,
      kind: 'run_completed',
    }), 2200)
    expect(state.status).toBe('completed')
    expect(state.awaitingPersistence).toBe(true)
    expect(state.steps[1]?.assistantActive).toBe(false)
  })
})
