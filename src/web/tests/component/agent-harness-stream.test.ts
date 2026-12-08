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
})
