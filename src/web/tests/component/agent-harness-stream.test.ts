import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ZbaRequestError, type ZbaAgentDirectoryListResponse, type ZbaAgentRolloutEntryView, type ZbaAgentSessionSummary, type ZbaClient } from '../../src/api/zba'
import AgentWorkspaceView from '../../src/features/agent-chat/AgentWorkspaceView.vue'
import ReasoningBlock from '../../src/features/agent-chat/ReasoningBlock.vue'
import ToolCallCard from '../../src/features/agent-chat/ToolCallCard.vue'

const mounted: Array<{ unmount: () => void }> = []
afterEach(() => {
  for (const wrapper of mounted.splice(0)) wrapper.unmount()
  vi.useRealTimers()
})

function makeHarnessClient(opts: {
  sessions?: ZbaAgentSessionSummary[]
  rollout?: ZbaAgentRolloutEntryView[]
  directories?: Record<string, ZbaAgentDirectoryListResponse>
  streamController?: { push: (sseText: string) => void; close: () => void }
  updateTargetError?: unknown
} = {}): ZbaClient {
  const sessions: ZbaAgentSessionSummary[] = opts.sessions ?? [
    {
      sessionId: 'ws-stream',
      scopeKind: 'workspace_owner',
      scopeKey: 'workspace:owner',
      title: '流式工作台会话',
      status: 'active',
      isCurrent: true,
      activeRunId: null,
      headSeq: 1,
      compactionEpoch: 0,
      rolloutBytes: 512,
      softLimitWarning: false,
      targetId: 'local.container',
      updatedAt: '2026-12-07T12:00:00Z',
      cwd: 'E:\\bot',
    },
  ]

  let rolloutItems: ZbaAgentRolloutEntryView[] = opts.rollout ?? [
    {
      entryId: 'e-u1',
      seq: 1,
      kind: 'user_input',
      role: 'user',
      runId: 'run-live-1',
      contentText: '分析目录并执行只读测试',
      payloadJson: '{}',
      contentBytes: 30,
      truncated: false,
      compactionEpoch: 0,
      sourceSessionId: 'ws-stream',
      createdAt: '2026-12-07T12:00:00Z',
    },
  ]

  const encoder = new TextEncoder()
  let activeStreamAbort: AbortSignal | null = null

  const client = {
    baseUrl: '/zba/v1',
    listEvents: vi.fn(async () => ({ items: [], nextSequence: 0, resyncRequired: false, generatedAt: '2026-12-07T12:00:00Z' })),
    listExecutionNodes: vi.fn(async () => ({
      enabled: true,
      serverPinSha256: 'pin',
      items: [
        {
          nodeId: 'node-alpha',
          targetId: 'node:node-alpha',
          connected: true,
          targetEpoch: 1,
          apiEnabled: true,
          os: 'linux',
          arch: 'x64',
          shell: '/bin/sh',
          agentHome: '/srv/node',
          activeGrants: 0,
        },
      ],
    })),
    listApprovals: vi.fn(async () => []),
    listAgentSessions: vi.fn(async () => ({
      items: sessions.map((s) => ({ ...s })),
      workspaceTotalBytes: 512,
      softLimitWarning: false,
      defaultApprovalMode: 'tool_level',
    })),
    readAgentRollout: vi.fn(async () => ({
      sessionId: 'ws-stream',
      headSeq: rolloutItems.length,
      compactionEpoch: 0,
      nextBeforeSeq: null,
      items: [...rolloutItems],
    })),
    listAgentInputs: vi.fn(async () => ({ sessionId: 'ws-stream', items: [] })),
    listAgentSubagents: vi.fn(async () => ({ parentSessionId: 'ws-stream', items: [] })),
    listAgentAttempts: vi.fn(async () => ({ sessionId: 'ws-stream', items: [] })),
    listAgentDirectories: vi.fn(async (targetId = 'local.container', path = '') => {
      const key = `${targetId}|${path}`
      if (opts.directories?.[key]) return opts.directories[key]!
      if (targetId === 'node:node-alpha') {
        return {
          ok: false,
          targetId,
          currentPath: '/srv/node',
          parentPath: null,
          suggestedRoots: ['/srv/node'],
          directories: [],
          errorCode: 'dir_probe_unsupported',
        }
      }
      if (path === 'E:\\bot\\repos') {
        return {
          ok: true,
          targetId,
          currentPath: 'E:\\bot\\repos',
          parentPath: 'E:\\bot',
          suggestedRoots: ['E:\\bot', 'E:\\bot\\repos'],
          directories: [
            { name: 'bot-agent', fullPath: 'E:\\bot\\repos\\bot-agent', hasWorkspaceMarker: true },
          ],
          errorCode: null,
        }
      }
      return {
        ok: true,
        targetId,
        currentPath: 'E:\\bot',
        parentPath: 'E:\\',
        suggestedRoots: ['E:\\bot', 'E:\\bot\\repos'],
        directories: [
          { name: 'repos', fullPath: 'E:\\bot\\repos', hasWorkspaceMarker: true },
          { name: 'ops', fullPath: 'E:\\bot\\ops', hasWorkspaceMarker: false },
        ],
        errorCode: null,
      }
    }),
    updateAgentSessionTarget: vi.fn(async (sessionId: string, req: { targetId: string; cwd?: string | null }) => {
      if (opts.updateTargetError) throw opts.updateTargetError
      const target = sessions.find((s) => s.sessionId === sessionId)!
      target.targetId = req.targetId
      target.cwd = req.cwd ?? ''
      return { ...target }
    }),
    openAgentSessionStreamResponse: vi.fn(async (_sessionId: string, _afterSeq: number, signal: AbortSignal) => {
      activeStreamAbort = signal
      const stream = new ReadableStream<Uint8Array>({
        start(controller) {
          controller.enqueue(encoder.encode('event: ready\ndata: {"ok":true}\n\n'))
          if (opts.streamController) {
            opts.streamController.push = (text: string) => {
              controller.enqueue(encoder.encode(text))
            }
            opts.streamController.close = () => {
              controller.close()
            }
          }
        },
      })
      return new Response(stream, { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
    }),
    __setRollout(items: ZbaAgentRolloutEntryView[]) {
      rolloutItems = items
    },
    __isStreamAborted() {
      return activeStreamAbort?.aborted ?? false
    },
  }

  return client as unknown as ZbaClient & {
    __setRollout: (items: ZbaAgentRolloutEntryView[]) => void
    __isStreamAborted: () => boolean
  }
}

describe('Phase 4 Harness streaming UI components', () => {
  it('ReasoningBlock auto-expands with timer while streaming, auto-collapses when done, and respects manual pin', async () => {
    vi.useFakeTimers()
    const wrapper = mount(ReasoningBlock, {
      props: {
        text: '正在排查日志路径…',
        streaming: true,
        startedAtMs: Date.now() - 1200,
      },
    })
    mounted.push(wrapper)

    expect(wrapper.find('[data-testid="wc-reasoning-body"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="wc-reasoning-toggle"]').text()).toContain('正在思考')

    // Stops streaming -> auto-collapses to summary capsule
    await wrapper.setProps({ streaming: false, durationMs: 1800 })
    expect(wrapper.find('[data-testid="wc-reasoning-body"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="wc-reasoning-toggle"]').text()).toContain('1.8s')

    // User pins open -> stays open even when streaming restarts & ends again
    await wrapper.get('[data-testid="wc-reasoning-toggle"]').trigger('click')
    expect(wrapper.find('[data-testid="wc-reasoning-body"]').exists()).toBe(true)
    await wrapper.setProps({ streaming: true })
    await wrapper.setProps({ streaming: false, durationMs: 2100 })
    expect(wrapper.find('[data-testid="wc-reasoning-body"]').exists()).toBe(true)
  })

  it('ToolCallCard shows argsSummary, auto-approved badge, truncated note, and split args/output details', async () => {
    const wrapper = mount(ToolCallCard, {
      props: {
        toolCallId: 'tc-99',
        toolName: 'shell_exec',
        argumentsText: '{"command":"npm run test:unit"}',
        outputText: '1411 tests passed',
        argsSummary: 'npm run test:unit',
        status: 'completed',
        durationMs: 1450,
        autoApproved: true,
        truncated: true,
        defaultExpanded: false,
      },
    })
    mounted.push(wrapper)

    const toggle = wrapper.get('[data-testid="wc-tool-toggle-tc-99"]')
    expect(toggle.text()).toContain('shell_exec')
    expect(toggle.text()).toContain('npm run test:unit')
    expect(toggle.text()).toContain('免审批')
    expect(toggle.text()).toContain('已完成')
    expect(toggle.text()).toContain('1.5s')
    expect(wrapper.find('[data-testid="wc-tool-detail-tc-99"]').exists()).toBe(false)

    await toggle.trigger('click')
    const detail = wrapper.get('[data-testid="wc-tool-detail-tc-99"]')
    expect(detail.text()).toContain('"command": "npm run test:unit"')
    expect(detail.text()).toContain('1411 tests passed')
    expect(wrapper.find('[data-testid="wc-tool-truncated"]').exists()).toBe(true)
  })

  it('reconciles live streaming run into persisted rollout cleanly with zero duplicate bubbles & honors session lock abort', async () => {
    const ctrl = { push: (_s: string) => undefined, close: () => undefined }
    const client = makeHarnessClient({ streamController: ctrl }) as ReturnType<typeof makeHarnessClient> & {
      __setRollout: (items: ZbaAgentRolloutEntryView[]) => void
      __isStreamAborted: () => boolean
    }

    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
        meta: {
          contractVersion: 'zba-1.0',
          serverVersion: '2.0.0',
          authentication: 'bearer',
          scopes: ['admin'],
          sse: true,
          mcpManagement: true,
          dockerManagement: true,
          maxBodyBytes: 65536,
          instanceId: 'inst-1',
          features: ['agent.sessions.stream'],
        },
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Live reasoning + live tool card stream in real time
    ctrl.push(`id: 1\nevent: run_started\ndata: ${JSON.stringify({
      seq: 1, sessionId: 'ws-stream', runId: 'run-live-1', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-07T12:00:01Z',
    })}\n\n`)
    ctrl.push(`id: 2\nevent: reasoning_delta\ndata: ${JSON.stringify({
      seq: 2, sessionId: 'ws-stream', runId: 'run-live-1', stepIndex: 1, kind: 'reasoning_delta', timestamp: '2026-12-07T12:00:02Z', text: '检查工作区目录结构',
    })}\n\n`)
    await flushPromises()

    expect(wrapper.get('[data-testid="wc-reasoning-body"]').text()).toContain('检查工作区目录结构')

    ctrl.push(`id: 3\nevent: tool_call_started\ndata: ${JSON.stringify({
      seq: 3, sessionId: 'ws-stream', runId: 'run-live-1', stepIndex: 1, kind: 'tool_call_started', timestamp: '2026-12-07T12:00:03Z',
      toolCallId: 'tc-live-1', toolName: 'read_file', argumentsJson: '{"path":"AGENTS.md"}', autoApproved: true,
    })}\n\n`)
    ctrl.push(`id: 4\nevent: tool_call_completed\ndata: ${JSON.stringify({
      seq: 4, sessionId: 'ws-stream', runId: 'run-live-1', stepIndex: 1, kind: 'tool_call_completed', timestamp: '2026-12-07T12:00:04Z',
      toolCallId: 'tc-live-1', toolName: 'read_file', ok: true, durationMs: 85, autoApproved: true,
    })}\n\n`)
    ctrl.push(`id: 5\nevent: assistant_delta\ndata: ${JSON.stringify({
      seq: 5, sessionId: 'ws-stream', runId: 'run-live-1', stepIndex: 2, kind: 'assistant_delta', timestamp: '2026-12-07T12:00:05Z', text: '已完成工作区核查。',
    })}\n\n`)
    await flushPromises()

    // Live reasoning auto-collapsed on tool/assistant transition; live tool expanded inline; live assistant visible
    expect(wrapper.find('[data-testid="wc-reasoning-body"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wc-tool-detail-tc-live-1"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="wc-live-assistant"]').text()).toContain('已完成工作区核查。')

    // Persist rollout entries and emit run_completed -> atomic reconciliation removes wc-live-run with zero duplicate assistant bubbles
    client.__setRollout([
      {
        entryId: 'e-u1',
        seq: 1,
        kind: 'user_input',
        role: 'user',
        runId: 'run-live-1',
        contentText: '分析目录并执行只读测试',
        payloadJson: '{}',
        contentBytes: 30,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-stream',
        createdAt: '2026-12-07T12:00:00Z',
      },
      {
        entryId: 'e-r1',
        seq: 2,
        kind: 'reasoning',
        role: 'assistant',
        runId: 'run-live-1',
        contentText: '检查工作区目录结构',
        payloadJson: '{}',
        contentBytes: 24,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-stream',
        createdAt: '2026-12-07T12:00:02Z',
      },
      {
        entryId: 'e-tc1',
        seq: 3,
        kind: 'tool_call',
        role: 'assistant',
        runId: 'run-live-1',
        toolCallId: 'tc-live-1',
        toolName: 'read_file',
        contentText: '{"path":"AGENTS.md"}',
        payloadJson: '{"autoApproved":true}',
        contentBytes: 20,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-stream',
        createdAt: '2026-12-07T12:00:03Z',
      },
      {
        entryId: 'e-tr1',
        seq: 4,
        kind: 'tool_result',
        role: 'tool',
        runId: 'run-live-1',
        toolCallId: 'tc-live-1',
        toolName: 'read_file',
        contentText: 'AGENTS ok',
        payloadJson: '{"ok":true,"durationMs":85,"autoApproved":true}',
        contentBytes: 9,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-stream',
        createdAt: '2026-12-07T12:00:04Z',
      },
      {
        entryId: 'e-a1',
        seq: 5,
        kind: 'assistant_message',
        role: 'assistant',
        runId: 'run-live-1',
        contentText: '已完成工作区核查。',
        payloadJson: '{}',
        contentBytes: 24,
        truncated: false,
        compactionEpoch: 0,
        sourceSessionId: 'ws-stream',
        createdAt: '2026-12-07T12:00:05Z',
      },
    ])

    ctrl.push(`id: 6\nevent: run_completed\ndata: ${JSON.stringify({
      seq: 6, sessionId: 'ws-stream', runId: 'run-live-1', stepIndex: 2, kind: 'run_completed', timestamp: '2026-12-07T12:00:06Z',
    })}\n\n`)
    await flushPromises()

    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.findAll('.agw-assistant-turn')).toHaveLength(1)
    expect(wrapper.get('[data-testid="wc-entry-5"]').text()).toContain('已完成工作区核查。')
    // Q5: completed activity timeline auto-collapses to single summary line
    expect(wrapper.get('[data-testid="wc-activity-toggle-act-3-4"]').text()).toContain('1 个工具')
    expect(wrapper.find('[data-testid="wc-activity-details-act-3-4"]').exists()).toBe(false)

    // Downgrade / lock immediately aborts live stream controller
    await wrapper.setProps({ mode: 'read', writesEnabled: false })
    await flushPromises()
    expect(client.__isStreamAborted()).toBe(true)
  })

  it('supports AgentCwdPicker directory drill-down, legacy node fallback, idle hot-switch, and running lock', async () => {
    const client = makeHarnessClient({
      sessions: [
        {
          sessionId: 'ws-stream',
          scopeKind: 'workspace_owner',
          scopeKey: 'workspace:owner',
          title: '空闲可切换会话',
          status: 'active',
          isCurrent: true,
          activeRunId: null,
          headSeq: 1,
          compactionEpoch: 0,
          rolloutBytes: 512,
          softLimitWarning: false,
          targetId: 'local.container',
          updatedAt: '2026-12-07T12:00:00Z',
          cwd: 'E:\\bot',
        },
        {
          sessionId: 'ws-busy',
          scopeKind: 'workspace_owner',
          scopeKey: 'workspace:owner',
          title: '运行中锁定会话',
          status: 'active',
          isCurrent: false,
          activeRunId: 'run-busy',
          headSeq: 2,
          compactionEpoch: 0,
          rolloutBytes: 256,
          softLimitWarning: false,
          targetId: 'local.container',
          updatedAt: '2026-12-07T11:50:00Z',
          cwd: 'E:\\bot',
        },
      ],
    })

    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Open CwdPicker via sidebar row
    await wrapper.get('[data-testid="agent-sidebar-cwd-trigger"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="agent-cwd-picker"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="cwd-suggested-roots"]').text()).toContain('E:\\bot\\repos')

    // Drill into 'repos' subdirectory -> lists 'bot-agent' with workspace marker
    await wrapper.get('[data-testid="cwd-dir-entry-repos"] .agw-cwd-dir-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="cwd-dir-entry-bot-agent"]').text()).toContain('工作区')

    // Switch target to legacy remote node -> shows dir_probe_unsupported fallback while keeping manual input usable
    await wrapper.get('[data-testid="cwd-picker-target"]').setValue('node:node-alpha')
    await flushPromises()
    expect(wrapper.find('[data-testid="cwd-probe-fallback-notice"]').exists()).toBe(true)
    await wrapper.get('[data-testid="cwd-picker-input"]').setValue('/srv/node/app')
    await wrapper.get('[data-testid="cwd-picker-apply-manual"]').trigger('click')
    await flushPromises()

    expect(client.updateAgentSessionTarget).toHaveBeenCalledWith('ws-stream', {
      targetId: 'node:node-alpha',
      cwd: '/srv/node/app',
    })
    expect(wrapper.find('[data-testid="agent-cwd-picker"]').exists()).toBe(false)

    // Running session disables target/cwd switching
    await wrapper.get('[data-testid="agent-thread-item-ws-busy"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="agent-composer-cwd-trigger"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-testid="agent-sidebar-cwd-trigger"]').attributes('title')).toContain('会话运行中禁止切换节点/目录以防执行漂移')
  })

  it('handles 409 session_busy error explicitly on updateAgentSessionTarget race', async () => {
    const busyErr = new ZbaRequestError(409, 'session_busy', 'running')
    const client = makeHarnessClient({ updateTargetError: busyErr })

    const wrapper = mount(AgentWorkspaceView, {
      props: {
        client,
        mode: 'admin',
        writesEnabled: true,
        active: true,
      },
    })
    mounted.push(wrapper)
    await flushPromises()

    await wrapper.get('[data-testid="agent-sidebar-target-node:node-alpha"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="error-notice"]').text()).toContain('会话运行中禁止切换节点/目录以防执行漂移')
  })

  it('guards liveRun cross-session leak, missed terminal convergence, transient rollout failure retention, A->B->A recovery, idle historical replay, pin parity, and zero-session target', async () => {
    vi.useFakeTimers()

    // 1. Archive active sess-A -> refresh switches to sess-B and clears liveRun cleanly without leaking
    const sessA: ZbaAgentSessionSummary = {
      sessionId: 'sess-A', scopeKind: 'workspace_owner', scopeKey: 'workspace:owner',
      title: '运行会话A', status: 'active', isCurrent: true, activeRunId: 'run-a1',
      headSeq: 2, compactionEpoch: 0, rolloutBytes: 200, softLimitWarning: false,
      targetId: 'local.container', updatedAt: '2026-12-08T01:00:00Z', cwd: 'E:\\bot',
    }
    const sessB: ZbaAgentSessionSummary = {
      sessionId: 'sess-B', scopeKind: 'workspace_owner', scopeKey: 'workspace:owner',
      title: '空闲会话B', status: 'active', isCurrent: false, activeRunId: null,
      headSeq: 1, compactionEpoch: 0, rolloutBytes: 100, softLimitWarning: false,
      targetId: 'local.container', updatedAt: '2026-12-08T00:50:00Z', cwd: 'E:\\bot',
    }

    let currentSessions: ZbaAgentSessionSummary[] = [sessA, sessB]
    let failRolloutReads = 0
    let rolloutBySession: Record<string, ZbaAgentRolloutEntryView[]> = {
      'sess-A': [],
      'sess-B': [],
    }
    const streamSeenAfterSeq: Array<{ sessionId: string; afterSeq: number }> = []
    let readyMetaForSession: Record<string, Record<string, unknown>> = {
      'sess-A': { ok: true, streamEpoch: 'h1:a', latestSeq: 0, oldestSeq: null, replayGap: false, seqReset: false, activeRunId: 'run-a1' },
      'sess-B': { ok: true, streamEpoch: 'h1:b', latestSeq: 0, oldestSeq: null, replayGap: false, seqReset: false, activeRunId: null },
    }
    const pushBySession = new Map<string, (text: string) => void>()

    const dynamicClient = {
      baseUrl: '/zba/v1',
      listEvents: vi.fn(async () => ({ items: [], nextSequence: 0, resyncRequired: false, generatedAt: '2026-12-08T01:00:00Z' })),
      listExecutionNodes: vi.fn(async () => ({
        enabled: true,
        serverPinSha256: 'pin',
        items: [{
          nodeId: 'node-alpha', targetId: 'node:node-alpha', connected: true, targetEpoch: 1,
          apiEnabled: true, os: 'linux', arch: 'x64', shell: '/bin/sh', agentHome: '/srv/node', activeGrants: 0,
        }],
      })),
      listApprovals: vi.fn(async () => []),
      listAgentSessions: vi.fn(async () => ({
        items: currentSessions.map((s) => ({ ...s })),
        workspaceTotalBytes: 300,
        softLimitWarning: false,
        defaultApprovalMode: 'tool_level',
      })),
      readAgentRollout: vi.fn(async (sid: string) => {
        if (failRolloutReads > 0) {
          failRolloutReads -= 1
          throw new Error('transient_rollout_error')
        }
        return {
          sessionId: sid,
          headSeq: (rolloutBySession[sid] ?? []).length,
          compactionEpoch: 0,
          nextBeforeSeq: null,
          items: [...(rolloutBySession[sid] ?? [])],
        }
      }),
      listAgentInputs: vi.fn(async (sid: string) => ({ sessionId: sid, items: [] })),
      listAgentSubagents: vi.fn(async (sid: string) => ({ parentSessionId: sid, items: [] })),
      listAgentAttempts: vi.fn(async (sid: string) => ({ sessionId: sid, items: [] })),
      archiveAgentSession: vi.fn(async (sid: string) => {
        currentSessions = currentSessions.filter((s) => s.sessionId !== sid)
        return { ...sessA, status: 'archived' as const }
      }),
      openAgentSessionStreamResponse: vi.fn(async (sid: string, afterSeq: number) => {
        streamSeenAfterSeq.push({ sessionId: sid, afterSeq })
        const encoder = new TextEncoder()
        const meta = readyMetaForSession[sid] ?? { ok: true }
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            controller.enqueue(encoder.encode(`event: ready\ndata: ${JSON.stringify(meta)}\n\n`))
            pushBySession.set(sid, (raw: string) => controller.enqueue(encoder.encode(raw)))
          },
        })
        return new Response(stream, { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
      }),
    } as unknown as ZbaClient

    const wrapper = mount(AgentWorkspaceView, {
      props: { client: dynamicClient, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    pushBySession.get('sess-A')?.(
      `id: 1\nevent: run_started\ndata: ${JSON.stringify({ seq: 1, sessionId: 'sess-A', runId: 'run-a1', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T01:00:01Z' })}\n\n`
      + `id: 2\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 2, sessionId: 'sess-A', runId: 'run-a1', stepIndex: 1, kind: 'assistant_delta', text: '正在回复A', timestamp: '2026-12-08T01:00:02Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)

    // Switch A -> B -> A mid-run: reconnects with afterSeq=0 so running frames restore completely
    await wrapper.get('[data-testid="agent-thread-item-sess-B"] .agw-thread-main').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="agent-thread-item-sess-A"] .agw-thread-main').trigger('click')
    await flushPromises()
    const sessASubscriptions = streamSeenAfterSeq.filter((s) => s.sessionId === 'sess-A')
    expect(sessASubscriptions[sessASubscriptions.length - 1]?.afterSeq).toBe(0)

    // Re-emit live stream frames with Step 1 tool card (no step 1 reasoning) + Step 2 reasoning & pinned tool card
    pushBySession.get('sess-A')?.(
      `id: 3\nevent: tool_call_started\ndata: ${JSON.stringify({ seq: 3, sessionId: 'sess-A', runId: 'run-a1', stepIndex: 1, kind: 'tool_call_started', toolCallId: 'tc-keep', toolName: 'read_file', argumentsJson: '{"path":"a.ts"}', timestamp: '2026-12-08T01:00:03Z' })}\n\n`
      + `id: 4\nevent: reasoning_delta\ndata: ${JSON.stringify({ seq: 4, sessionId: 'sess-A', runId: 'run-a1', stepIndex: 2, kind: 'reasoning_delta', text: '第二步推理过程', timestamp: '2026-12-08T01:00:04Z' })}\n\n`
      + `id: 5\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 5, sessionId: 'sess-A', runId: 'run-a1', stepIndex: 2, kind: 'assistant_delta', text: '完整回答A', timestamp: '2026-12-08T01:00:05Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()

    // FE P2-1: collapse then re-expand tool card to pin open = true; pin Step 2 reasoning open = true
    await wrapper.get('[data-testid="wc-live-run"] [data-testid="wc-tool-toggle-tc-keep"]').trigger('click')
    await wrapper.get('[data-testid="wc-live-run"] [data-testid="wc-tool-toggle-tc-keep"]').trigger('click')
    await wrapper.get('[data-testid="wc-live-run"] [data-testid="wc-reasoning-toggle"]').trigger('click')
    await flushPromises()

    // Mid-run refresh while activeRunId is still run-a1 (with Step 1 persisted): liveRun MUST NOT be wiped prematurely
    rolloutBySession['sess-A'] = [{
      entryId: 'e-tc1', seq: 1, kind: 'tool_call', role: 'assistant', runId: 'run-a1',
      toolCallId: 'tc-keep', toolName: 'read_file', contentText: '{"path":"a.ts"}', payloadJson: '{}',
      contentBytes: 15, truncated: false, compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T01:00:03Z',
    }]
    await wrapper.get('[data-testid="agent-session-more"]').trigger('click')
    await wrapper.get('[data-testid="wc-refresh"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)

    // FE P1-1.3: run_completed + transient rollout failures twice -> liveRun answer MUST stay visible (>250ms), then settle when healthy
    sessA.activeRunId = null
    failRolloutReads = 2
    pushBySession.get('sess-A')?.(
      `id: 6\nevent: run_completed\ndata: ${JSON.stringify({ seq: 6, sessionId: 'sess-A', runId: 'run-a1', stepIndex: 2, kind: 'run_completed', timestamp: '2026-12-08T01:00:06Z' })}\n\n`
    )
    await flushPromises()
    await vi.advanceTimersByTimeAsync(600)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="wc-live-assistant"]').text()).toContain('完整回答A')

    // Next attempt succeeds with persisted rollout -> settles cleanly and preserves FE P2-1 pinned reasoning & tool card open!
    rolloutBySession['sess-A'] = [
      ...rolloutBySession['sess-A']!,
      {
        entryId: 'e-tr1', seq: 2, kind: 'tool_result', role: 'tool', runId: 'run-a1',
        toolCallId: 'tc-keep', toolName: 'read_file', contentText: 'ok', payloadJson: '{"ok":true}',
        contentBytes: 2, truncated: false, compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T01:00:04Z',
      },
      {
        entryId: 'e-r2', seq: 3, kind: 'reasoning', role: 'assistant', runId: 'run-a1',
        contentText: '第二步推理过程', payloadJson: '{}',
        contentBytes: 18, truncated: false, compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T01:00:05Z',
      },
      {
        entryId: 'e-a2', seq: 4, kind: 'assistant_message', role: 'assistant', runId: 'run-a1',
        contentText: '完整回答A', payloadJson: '{}',
        contentBytes: 12, truncated: false, compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T01:00:06Z',
      },
    ]
    await vi.advanceTimersByTimeAsync(1100)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wc-reasoning-body"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="wc-tool-detail-tc-keep"]').exists()).toBe(true)

    // FE P1-2.2: Opening idle sess-B with ready.activeRunId=null + historical ring replay ignores stale frames cleanly
    readyMetaForSession['sess-B'] = {
      ok: true, streamEpoch: 'h1:b', latestSeq: 10, oldestSeq: 8, replayGap: false, seqReset: false, activeRunId: null,
    }
    await wrapper.get('[data-testid="agent-thread-item-sess-B"] .agw-thread-main').trigger('click')
    await flushPromises()
    const approvalCallsBeforeIdleReplay = (dynamicClient.listApprovals as ReturnType<typeof vi.fn>).mock.calls.length
    pushBySession.get('sess-B')?.(
      `id: 8\nevent: run_started\ndata: ${JSON.stringify({ seq: 8, sessionId: 'sess-B', runId: 'run-old', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T00:10:00Z' })}\n\n`
      + `id: 9\nevent: approval_waiting\ndata: ${JSON.stringify({ seq: 9, sessionId: 'sess-B', runId: 'run-old', stepIndex: 1, kind: 'approval_waiting', toolCallId: 'tc-old', toolName: 'bash', timestamp: '2026-12-08T00:10:01Z' })}\n\n`
      + `id: 10\nevent: run_completed\ndata: ${JSON.stringify({ seq: 10, sessionId: 'sess-B', runId: 'run-old', stepIndex: 1, kind: 'run_completed', timestamp: '2026-12-08T00:10:02Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wc-stop"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="agent-composer-stop"]').exists()).toBe(false)
    expect((dynamicClient.listApprovals as ReturnType<typeof vi.fn>).mock.calls.length).toBe(approvalCallsBeforeIdleReplay)

    // FE P1-1.2: SSE fatal drop (missed terminal frame) triggers refresh -> activeRunId=null converges liveRun without getting stuck
    await wrapper.get('[data-testid="agent-thread-item-sess-A"] .agw-thread-main').trigger('click')
    await flushPromises()
    sessA.activeRunId = 'run-a-miss'
    pushBySession.get('sess-A')?.(
      `id: 6\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 6, sessionId: 'sess-A', runId: 'run-a-miss', stepIndex: 1, kind: 'assistant_delta', text: '缺终态运行', timestamp: '2026-12-08T01:02:00Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)

    sessA.activeRunId = null
    rolloutBySession['sess-A'] = [{
      entryId: 'e-miss-fin', seq: 5, kind: 'assistant_message', role: 'assistant', runId: 'run-a-miss',
      contentText: '缺终态已落盘恢复', payloadJson: '{}', contentBytes: 24, truncated: false,
      compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T01:02:05Z',
    }]
    await wrapper.get('[data-testid="agent-session-more"]').trigger('click')
    await wrapper.get('[data-testid="wc-refresh"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="wc-entry-5"]').text()).toContain('缺终态已落盘恢复')

    // FE P1-1.1: Archive sess-A while it has active liveRun -> refresh auto-switches to sess-B and clears liveRun
    sessA.activeRunId = 'run-a2'
    pushBySession.get('sess-A')?.(
      `id: 7\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 7, sessionId: 'sess-A', runId: 'run-a2', stepIndex: 1, kind: 'assistant_delta', text: '不该串到B', timestamp: '2026-12-08T01:05:00Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)

    await wrapper.get('[data-testid="agent-thread-archive-sess-A"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="wc-transcript"]').text()).not.toContain('不该串到B')

    // FE P2-2: Archive last session sess-B -> 0 sessions state -> select remote node -> stays active on sidebar & CwdPicker
    await wrapper.get('[data-testid="agent-thread-archive-sess-B"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="agent-sidebar-target-node:node-alpha"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-testid="agent-sidebar-target-node:node-alpha"]').classes()).toContain('is-selected')
    await wrapper.get('[data-testid="agent-composer-cwd-trigger"]').trigger('click')
    await flushPromises()
    expect((wrapper.get('[data-testid="cwd-picker-target"]').element as HTMLSelectElement).value).toBe('node:node-alpha')
  })

  it('NEW-P1-1: repeat selecting active session preserves liveRun, SSE responsiveness, subsequent runs, and auth error handling', async () => {
    vi.useFakeTimers()

    const sessA: ZbaAgentSessionSummary = {
      sessionId: 'sess-A', scopeKind: 'workspace_owner', scopeKey: 'workspace:owner',
      title: '重复点击会话A', status: 'active', isCurrent: true, activeRunId: 'run-p1-1',
      headSeq: 1, compactionEpoch: 0, rolloutBytes: 100, softLimitWarning: false,
      targetId: 'local.container', updatedAt: '2026-12-08T02:00:00Z', cwd: 'E:\\bot',
    }
    let rolloutItems: ZbaAgentRolloutEntryView[] = []
    let failAuthOnStream = false
    const pushBySession = new Map<string, (text: string) => void>()
    const closeBySession = new Map<string, () => void>()

    const client = {
      baseUrl: '/zba/v1',
      listEvents: vi.fn(async () => ({ items: [], nextSequence: 0, resyncRequired: false, generatedAt: '2026-12-08T02:00:00Z' })),
      listExecutionNodes: vi.fn(async () => ({ enabled: false, serverPinSha256: 'pin', items: [] })),
      listApprovals: vi.fn(async () => []),
      listAgentSessions: vi.fn(async () => ({
        items: [{ ...sessA }], workspaceTotalBytes: 100, softLimitWarning: false, defaultApprovalMode: 'tool_level',
      })),
      readAgentRollout: vi.fn(async (sid: string) => ({
        sessionId: sid, headSeq: rolloutItems.length, compactionEpoch: 0, nextBeforeSeq: null, items: [...rolloutItems],
      })),
      listAgentInputs: vi.fn(async (sid: string) => ({ sessionId: sid, items: [] })),
      listAgentSubagents: vi.fn(async (sid: string) => ({ parentSessionId: sid, items: [] })),
      listAgentAttempts: vi.fn(async (sid: string) => ({ sessionId: sid, items: [] })),
      searchAgentSessions: vi.fn(async () => ({
        query: '重复',
        hits: [{ entryId: 'hit-a1', sessionId: 'sess-A', seq: 1, kind: 'assistant_message', snippet: '重复点击', createdAt: '2026-12-08T02:00:00Z' }],
      })),
      openAgentSessionStreamResponse: vi.fn(async (sid: string) => {
        if (failAuthOnStream) {
          return new Response(JSON.stringify({ error: { code: 'unauthorized' } }), {
            status: 401,
            headers: { 'Content-Type': 'application/json' },
          })
        }
        const encoder = new TextEncoder()
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            controller.enqueue(encoder.encode(
              `event: ready\ndata: ${JSON.stringify({ ok: true, streamEpoch: 'h-p1', latestSeq: 0, oldestSeq: null, replayGap: false, seqReset: false, activeRunId: sessA.activeRunId })}\n\n`
            ))
            pushBySession.set(sid, (raw: string) => controller.enqueue(encoder.encode(raw)))
            closeBySession.set(sid, () => controller.close())
          },
        })
        return new Response(stream, { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
      }),
    } as unknown as ZbaClient

    const wrapper = mount(AgentWorkspaceView, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    pushBySession.get('sess-A')?.(
      `id: 1\nevent: run_started\ndata: ${JSON.stringify({ seq: 1, sessionId: 'sess-A', runId: 'run-p1-1', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T02:00:01Z' })}\n\n`
      + `id: 2\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 2, sessionId: 'sess-A', runId: 'run-p1-1', stepIndex: 1, kind: 'assistant_delta', text: '半途实时输出', timestamp: '2026-12-08T02:00:02Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-live-assistant"]').text()).toContain('半途实时输出')

    // 1. Repeat click active thread in sidebar + repeat select via search modal -> must NOT wipe liveRun or deafen SSE
    await wrapper.get('[data-testid="agent-thread-item-sess-A"] .agw-thread-main').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="wc-live-assistant"]').text()).toContain('半途实时输出')

    await wrapper.get('[data-testid="agent-search-trigger"]').trigger('click')
    await wrapper.get('[data-testid="wc-search-input"]').setValue('重复')
    await wrapper.get('[data-testid="wc-search-submit"]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-testid="wc-search-hit-hit-a1"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)

    // 2. Subsequent frames on the SAME stream continue arriving and converge cleanly
    sessA.activeRunId = null
    rolloutItems = [{
      entryId: 'e-p1-1', seq: 1, kind: 'assistant_message', role: 'assistant', runId: 'run-p1-1',
      contentText: '半途实时输出+完整收口', payloadJson: '{}', contentBytes: 28, truncated: false,
      compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T02:00:05Z',
    }]
    pushBySession.get('sess-A')?.(
      `id: 3\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 3, sessionId: 'sess-A', runId: 'run-p1-1', stepIndex: 1, kind: 'assistant_delta', text: '+完整收口', timestamp: '2026-12-08T02:00:04Z' })}\n\n`
      + `id: 4\nevent: run_completed\ndata: ${JSON.stringify({ seq: 4, sessionId: 'sess-A', runId: 'run-p1-1', stepIndex: 1, kind: 'run_completed', timestamp: '2026-12-08T02:00:05Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(30)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="wc-entry-1"]').text()).toContain('半途实时输出+完整收口')

    // 3. A brand-new run after repeat-selecting still streams reasoning and auth errors still emit auth-expired
    sessA.activeRunId = 'run-p1-2'
    pushBySession.get('sess-A')?.(
      `id: 5\nevent: run_started\ndata: ${JSON.stringify({ seq: 5, sessionId: 'sess-A', runId: 'run-p1-2', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T02:01:00Z' })}\n\n`
      + `id: 6\nevent: reasoning_delta\ndata: ${JSON.stringify({ seq: 6, sessionId: 'sess-A', runId: 'run-p1-2', stepIndex: 1, kind: 'reasoning_delta', text: '新一轮推理', timestamp: '2026-12-08T02:01:01Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(true)
    expect(wrapper.get('[data-testid="wc-reasoning-body"]').text()).toContain('新一轮推理')

    failAuthOnStream = true
    closeBySession.get('sess-A')?.()
    await vi.advanceTimersByTimeAsync(1100)
    await flushPromises()
    expect(wrapper.emitted('auth-expired')?.length).toBeGreaterThanOrEqual(1)
  })

  it('NEW-P2-1: reconnect crossing run_completed or followup handoff preserves current liveRun tail frames and settles', async () => {
    vi.useFakeTimers()

    const sessA: ZbaAgentSessionSummary = {
      sessionId: 'sess-A', scopeKind: 'workspace_owner', scopeKey: 'workspace:owner',
      title: '跨完成重连会话', status: 'active', isCurrent: true, activeRunId: 'run-reconn',
      headSeq: 0, compactionEpoch: 0, rolloutBytes: 100, softLimitWarning: false,
      targetId: 'local.container', updatedAt: '2026-12-08T03:00:00Z', cwd: 'E:\\bot',
    }
    let rolloutItems: ZbaAgentRolloutEntryView[] = []
    let streamCall = 0
    const pushQueue: Array<(raw: string) => void> = []
    const closeQueue: Array<() => void> = []

    const client = {
      baseUrl: '/zba/v1',
      listEvents: vi.fn(async () => ({ items: [], nextSequence: 0, resyncRequired: false, generatedAt: '2026-12-08T03:00:00Z' })),
      listExecutionNodes: vi.fn(async () => ({ enabled: false, serverPinSha256: 'pin', items: [] })),
      listApprovals: vi.fn(async () => []),
      listAgentSessions: vi.fn(async () => ({
        items: [{ ...sessA }], workspaceTotalBytes: 100, softLimitWarning: false, defaultApprovalMode: 'tool_level',
      })),
      readAgentRollout: vi.fn(async (sid: string) => ({
        sessionId: sid, headSeq: rolloutItems.length, compactionEpoch: 0, nextBeforeSeq: null, items: [...rolloutItems],
      })),
      listAgentInputs: vi.fn(async (sid: string) => ({ sessionId: sid, items: [] })),
      listAgentSubagents: vi.fn(async (sid: string) => ({ parentSessionId: sid, items: [] })),
      listAgentAttempts: vi.fn(async (sid: string) => ({ sessionId: sid, items: [] })),
      openAgentSessionStreamResponse: vi.fn(async () => {
        streamCall += 1
        const encoder = new TextEncoder()
        const meta = streamCall === 1
          ? { ok: true, streamEpoch: 'h1:a', latestSeq: 0, oldestSeq: null, replayGap: false, seqReset: false, activeRunId: 'run-reconn' }
          : streamCall === 2
            ? { ok: true, streamEpoch: 'h1:a', latestSeq: 4, oldestSeq: 1, replayGap: false, seqReset: false, activeRunId: null }
            : { ok: true, streamEpoch: 'h1:a', latestSeq: 8, oldestSeq: 1, replayGap: false, seqReset: false, activeRunId: 'run-followup' }
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            controller.enqueue(encoder.encode(`event: ready\ndata: ${JSON.stringify(meta)}\n\n`))
            pushQueue.push((raw: string) => controller.enqueue(encoder.encode(raw)))
            closeQueue.push(() => controller.close())
          },
        })
        return new Response(stream, { status: 200, headers: { 'Content-Type': 'text/event-stream' } })
      }),
    } as unknown as ZbaClient

    const wrapper = mount(AgentWorkspaceView, {
      props: { client, mode: 'admin', writesEnabled: true, active: true },
    })
    mounted.push(wrapper)
    await flushPromises()

    // Initial live stream gets seq 1..2 of run-reconn
    pushQueue[0]?.(
      `id: 1\nevent: run_started\ndata: ${JSON.stringify({ seq: 1, sessionId: 'sess-A', runId: 'run-reconn', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T03:00:01Z' })}\n\n`
      + `id: 2\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 2, sessionId: 'sess-A', runId: 'run-reconn', stepIndex: 1, kind: 'assistant_delta', text: '前半句', timestamp: '2026-12-08T03:00:02Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()

    // Transient disconnect -> run completes during 1s backoff -> ready returns activeRunId: null, latestSeq: 4
    sessA.activeRunId = null
    rolloutItems = [{
      entryId: 'e-reconn-1', seq: 1, kind: 'assistant_message', role: 'assistant', runId: 'run-reconn',
      contentText: '前半句+尾部补齐', payloadJson: '{}', contentBytes: 24, truncated: false,
      compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T03:00:04Z',
    }]
    closeQueue[0]?.()
    await vi.advanceTimersByTimeAsync(1000)
    await flushPromises()

    pushQueue[1]?.(
      `id: 3\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 3, sessionId: 'sess-A', runId: 'run-reconn', stepIndex: 1, kind: 'assistant_delta', text: '+尾部补齐', timestamp: '2026-12-08T03:00:03Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-live-assistant"]').text()).toContain('前半句+尾部补齐')

    pushQueue[1]?.(
      `id: 4\nevent: run_completed\ndata: ${JSON.stringify({ seq: 4, sessionId: 'sess-A', runId: 'run-reconn', stepIndex: 1, kind: 'run_completed', timestamp: '2026-12-08T03:00:04Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()
    expect(wrapper.find('[data-testid="wc-live-run"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="wc-entry-1"]').text()).toContain('前半句+尾部补齐')

    // Case B: activeRunId switches to run-followup while run-2 finishes during backoff
    sessA.activeRunId = 'run-2'
    pushQueue[1]?.(
      `id: 5\nevent: run_started\ndata: ${JSON.stringify({ seq: 5, sessionId: 'sess-A', runId: 'run-2', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T03:01:00Z' })}\n\n`
      + `id: 6\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 6, sessionId: 'sess-A', runId: 'run-2', stepIndex: 1, kind: 'assistant_delta', text: '第二轮完成态', timestamp: '2026-12-08T03:01:01Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(20)
    await flushPromises()

    sessA.activeRunId = 'run-followup'
    rolloutItems = [
      ...rolloutItems,
      {
        entryId: 'e-reconn-2', seq: 2, kind: 'assistant_message', role: 'assistant', runId: 'run-2',
        contentText: '第二轮完成态', payloadJson: '{}', contentBytes: 18, truncated: false,
        compactionEpoch: 0, sourceSessionId: 'sess-A', createdAt: '2026-12-08T03:01:02Z',
      },
    ]
    closeQueue[1]?.()
    await vi.advanceTimersByTimeAsync(1000)
    await flushPromises()

    pushQueue[2]?.(
      `id: 7\nevent: run_completed\ndata: ${JSON.stringify({ seq: 7, sessionId: 'sess-A', runId: 'run-2', stepIndex: 1, kind: 'run_completed', timestamp: '2026-12-08T03:01:02Z' })}\n\n`
      + `id: 8\nevent: run_started\ndata: ${JSON.stringify({ seq: 8, sessionId: 'sess-A', runId: 'run-followup', stepIndex: 1, kind: 'run_started', timestamp: '2026-12-08T03:01:03Z' })}\n\n`
      + `id: 9\nevent: assistant_delta\ndata: ${JSON.stringify({ seq: 9, sessionId: 'sess-A', runId: 'run-followup', stepIndex: 1, kind: 'assistant_delta', text: '队列后续运行中', timestamp: '2026-12-08T03:01:04Z' })}\n\n`
    )
    await vi.advanceTimersByTimeAsync(30)
    await flushPromises()
    expect(wrapper.get('[data-testid="wc-entry-2"]').text()).toContain('第二轮完成态')
    expect(wrapper.get('[data-testid="wc-live-assistant"]').text()).toContain('队列后续运行中')
  })
})
