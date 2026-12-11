import { expect, test, type Page } from '@playwright/test'
import fs from 'node:fs'
import path from 'node:path'
import { ADMIN_TOKEN, goToSettingsSection, openSettingsHub } from '../e2e/_helpers/navigation'

const THEMES = ['light', 'dark', 'paper', 'graphite'] as const
type ThemeName = (typeof THEMES)[number]

const VIEWPORTS = [
  { width: 1920, height: 1080 },
  { width: 1440, height: 900 },
  { width: 1180, height: 820 },
  { width: 768, height: 1000 },
  { width: 390, height: 844 },
] as const

const OUT = process.env.VISUAL_OUT ?? path.resolve('test-results/redesign/phase5')

async function saveShot(page: Page, name: string, fullPage = false): Promise<void> {
  fs.mkdirSync(OUT, { recursive: true })
  await page.screenshot({
    path: path.join(OUT, `${name}.png`),
    fullPage,
    animations: 'disabled',
  })
}

async function assertNoOverflow(page: Page): Promise<void> {
  const metrics = await page.evaluate(() => ({
    width: document.documentElement.clientWidth,
    scroll: document.documentElement.scrollWidth,
  }))
  expect(
    metrics.scroll,
    `horizontal overflow (${metrics.scroll} > ${metrics.width})`
  ).toBeLessThanOrEqual(metrics.width + 1)
}

async function auditThemeWcagContrast(page: Page, theme: ThemeName): Promise<void> {
  const result = await page.evaluate(() => {
    const css = getComputedStyle(document.documentElement)
    const parseHex = (raw: string): [number, number, number] => {
      let hex = raw.trim().replace(/^#/, '')
      if (hex.length === 3) {
        hex = [...hex].map((ch) => ch + ch).join('')
      }
      const r = parseInt(hex.slice(0, 2), 16) / 255
      const g = parseInt(hex.slice(2, 4), 16) / 255
      const b = parseInt(hex.slice(4, 6), 16) / 255
      return [r, g, b]
    }
    const luminance = (varName: string): number => {
      const [r, g, b] = parseHex(css.getPropertyValue(varName))
      const lin = [r, g, b].map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
      return 0.2126 * lin[0]! + 0.7152 * lin[1]! + 0.0722 * lin[2]!
    }
    const contrastOf = (fg: string, bg: string): number => {
      const a = luminance(fg)
      const b = luminance(bg)
      return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05)
    }

    const textPairs: ReadonlyArray<[string, string]> = [
      ['--text', '--surface'],
      ['--text-muted', '--surface'],
      ['--text-soft', '--bg'],
      ['--text', '--band-user'],
      ['--text', '--band-assistant'],
      ['--text-muted', '--band-assistant'],
      ['--text', '--code-bg'],
      ['--text', '--accent-wash'],
      ['--on-primary', '--primary'],
      ['--accent-deep', '--accent-soft'],
      ['--on-accent', '--accent'],
      ['--ok-text', '--ok-bg'],
      ['--warn-text', '--warn-bg'],
      ['--bad-text', '--bad-bg'],
      ['--on-signal-red', '--signal-red'],
      ['--on-signal-red', '--signal-red-hover'],
      ['--signal-red-text', '--signal-red-bg'],
      ['--signal-teal', '--signal-teal-bg'],
      ['--rail-text', '--rail-bg'],
      ['--rail-muted', '--rail-bg'],
      ['--rail-muted', '--rail-surface'],
      ['--rail-warn', '--rail-bg'],
      ['--rail-danger', '--rail-bg'],
    ]

    const pairs = textPairs.map(([fg, bg]) => ({
      fg,
      bg,
      ratio: Number(contrastOf(fg, bg).toFixed(2)),
    }))
    const borderStrongRatio = Number(contrastOf('--border-strong', '--surface').toFixed(2))
    return { pairs, borderStrongRatio }
  })

  for (const pair of result.pairs) {
    expect(pair.ratio, `[${theme}] ${pair.fg} on ${pair.bg} = ${pair.ratio}:1`).toBeGreaterThanOrEqual(4.5)
  }
  expect(
    result.borderStrongRatio,
    `[${theme}] --border-strong on --surface = ${result.borderStrongRatio}:1`
  ).toBeGreaterThanOrEqual(3.0)

  const minPair = result.pairs.reduce((min, cur) => (cur.ratio < min.ratio ? cur : min))
  const textBg = result.pairs[0]?.ratio ?? 0
  const mutedBg = result.pairs[1]?.ratio ?? 0
  const tealBadge = result.pairs.find((p) => p.fg === '--signal-teal')?.ratio ?? 0
  console.log(
    `[WCAG-AA] theme=${theme} text/surface=${textBg}:1 muted/surface=${mutedBg}:1 teal/badge=${tealBadge}:1 min=${minPair.ratio}:1 (${minPair.fg}/${minPair.bg}) borderStrong=${result.borderStrongRatio}:1`
  )
}

interface HarnessMockOptions {
  enableLiveSse?: boolean
}

function setupHarnessRoutes(page: Page, options: HarnessMockOptions = {}) {
  const sessionId = 'p5-sess-main'
  const secondSessionId = 'p5-sess-secondary'
  const completedRunId = 'p5-run-1'
  const liveRunId = 'p5-run-live-2'
  const now = '2026-12-07T13:30:00Z'

  let approvalMode: 'tool_level' | 'full_access' = 'tool_level'
  let sessionCwd = 'E:\\bot\\repos\\bot-agent-plugin-decoupling-plan-20261114'
  let sessionTargetId = 'local.container'
  let activeRunId: string | null = options.enableLiveSse ? liveRunId : null
  let liveCompleted = !options.enableLiveSse
  let streamCount = 0
  let releaseSecondSse: (() => void) | null = null
  const waitSecondSse = new Promise<void>((resolve) => {
    releaseSecondSse = resolve
  })

  const makeSessionSummary = (id: string, current: boolean) => ({
    sessionId: id,
    scopeKind: 'workspace_owner',
    scopeKey: 'workspace:owner',
    title: id === sessionId ? 'Agent Harness 流式与目录热切换' : '历史架构审查记录',
    status: 'active',
    isCurrent: current,
    activeRunId: id === sessionId ? activeRunId : null,
    headSeq: id === sessionId ? (liveCompleted ? 9 : 6) : 2,
    compactionEpoch: 0,
    rolloutBytes: id === sessionId ? 2480 : 512,
    softLimitWarning: false,
    targetId: sessionTargetId,
    updatedAt: now,
    approvalMode,
    cwd: id === sessionId ? sessionCwd : 'E:\\bot\\repos\\bot-agent',
  })

  const installRoutes = async () => {
    await page.route('**/zba/v1/**', async (route) => {
      const req = route.request()
      const url = new URL(req.url())
      const pathname = url.pathname

      if (pathname === '/zba/v1/meta') {
        const upstream = await route.fetch()
        const json = (await upstream.json()) as { features?: string[] }
        const features = Array.isArray(json.features) ? [...json.features] : []
        if (!features.includes('agent.sessions.stream')) {
          features.push('agent.sessions.stream')
        }
        await route.fulfill({ status: 200, json: { ...json, features } })
        return
      }

      if (pathname === '/zba/v1/approvals' && req.method() === 'GET') {
        await route.fulfill({
          json: [
            {
              id: 'apr-p5-1',
              toolId: 'exec_shell',
              summary: '确认在目标工作区运行只读架构基线校验命令',
              session: `session:${sessionId}`,
              sessionId,
              parentSessionId: sessionId,
              expiresAt: '2026-12-07T14:00:00Z',
              policyVersion: 1,
              granularity: 'tool_level',
            },
          ],
        })
        return
      }

      if (pathname === '/zba/v1/execution-nodes' && req.method() === 'GET') {
        await route.fulfill({
          json: {
            enabled: true,
            serverPinSha256: 'sha256:p5-synthetic-pin',
            items: [
              {
                nodeId: 'edge-win-01',
                targetId: 'node:edge-win-01',
                connected: true,
                targetEpoch: 2,
                apiEnabled: true,
                os: 'windows',
                arch: 'x64',
                shell: 'pwsh',
                agentHome: 'E:\\bot\\repos',
                activeGrants: 1,
                connectedAt: now,
                lastActivity: now,
              },
            ],
          },
        })
        return
      }

      if (pathname === '/zba/v1/agent/directories' && req.method() === 'GET') {
        const target = url.searchParams.get('targetId') || 'local.container'
        const reqPath = url.searchParams.get('path') || ''
        if (reqPath === 'E:\\bot\\repos') {
          await route.fulfill({
            json: {
              ok: true,
              targetId: target,
              currentPath: 'E:\\bot\\repos',
              parentPath: 'E:\\bot',
              suggestedRoots: ['E:\\bot\\repos\\bot-agent-plugin-decoupling-plan-20261114', 'E:\\bot\\repos'],
              directories: [
                {
                  name: 'bot-agent-plugin-decoupling-plan-20261114',
                  fullPath: 'E:\\bot\\repos\\bot-agent-plugin-decoupling-plan-20261114',
                  hasWorkspaceMarker: true,
                },
                {
                  name: 'bot-agent',
                  fullPath: 'E:\\bot\\repos\\bot-agent',
                  hasWorkspaceMarker: true,
                },
              ],
              errorCode: null,
            },
          })
          return
        }
        await route.fulfill({
          json: {
            ok: true,
            targetId: target,
            currentPath: 'E:\\bot',
            parentPath: 'E:\\',
            suggestedRoots: ['E:\\bot\\repos\\bot-agent-plugin-decoupling-plan-20261114', 'E:\\bot'],
            directories: [
              { name: 'repos', fullPath: 'E:\\bot\\repos', hasWorkspaceMarker: true },
              { name: 'agent-docs', fullPath: 'E:\\bot\\agent-docs', hasWorkspaceMarker: false },
              { name: 'archive', fullPath: 'E:\\bot\\archive', hasWorkspaceMarker: false },
            ],
            errorCode: null,
          },
        })
        return
      }

      if (pathname === '/zba/v1/agent/sessions' && req.method() === 'GET') {
        await route.fulfill({
          json: {
            items: [makeSessionSummary(sessionId, true), makeSessionSummary(secondSessionId, false)],
            workspaceTotalBytes: 2992,
            softLimitWarning: false,
            defaultApprovalMode: 'tool_level',
          },
        })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/approval-mode` && req.method() === 'PATCH') {
        const body = req.postDataJSON() as { approvalMode?: string }
        approvalMode = body.approvalMode === 'full_access' ? 'full_access' : 'tool_level'
        await route.fulfill({ json: makeSessionSummary(sessionId, true) })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/target` && req.method() === 'PATCH') {
        const body = req.postDataJSON() as { targetId?: string; cwd?: string }
        if (body.targetId) sessionTargetId = body.targetId
        sessionCwd = body.cwd ?? ''
        await route.fulfill({ json: makeSessionSummary(sessionId, true) })
        return
      }

      if (pathname.endsWith('/rollout') && req.method() === 'GET') {
        const baseItems = [
          {
            entryId: 'ent-1',
            seq: 1,
            kind: 'user_input',
            role: 'user',
            runId: completedRunId,
            contentText: '检查 ZbaRoutes.cs 的流式权限守卫，并给出回落处理路径。',
            payloadJson: '{}',
            contentBytes: 64,
            truncated: false,
            compactionEpoch: 0,
            sourceSessionId: sessionId,
            createdAt: now,
          },
          {
            entryId: 'ent-2',
            seq: 2,
            kind: 'reasoning',
            role: 'assistant',
            runId: completedRunId,
            contentText:
              '1. 核对 GET /zba/v1/agent/sessions/{id}/stream 的 Bearer 管理员鉴权边界；\n2. 确认 afterSeq 断线重连后对 512 帧有界内存队列的重放一致性。',
            payloadJson: '{}',
            contentBytes: 120,
            truncated: false,
            compactionEpoch: 0,
            sourceSessionId: sessionId,
            createdAt: now,
          },
          {
            entryId: 'ent-3',
            seq: 3,
            kind: 'tool_call',
            role: 'assistant',
            runId: completedRunId,
            toolCallId: 'tc-p5-1',
            toolName: 'read_file',
            contentText: '{"path":"src/BotAgent.Panel/ZbaRoutes.cs","lineRange":"1-60"}',
            payloadJson: '{"autoApproved":true}',
            contentBytes: 68,
            truncated: false,
            compactionEpoch: 0,
            sourceSessionId: sessionId,
            createdAt: now,
          },
          {
            entryId: 'ent-4',
            seq: 4,
            kind: 'tool_result',
            role: 'tool',
            runId: completedRunId,
            toolCallId: 'tc-p5-1',
            toolName: 'read_file',
            contentText: 'Route: GET /zba/v1/agent/sessions/{id}/stream -> ZbaScope.Admin, no query token fallback',
            payloadJson: '{"ok":true,"durationMs":84,"autoApproved":true}',
            contentBytes: 86,
            truncated: false,
            compactionEpoch: 0,
            sourceSessionId: sessionId,
            createdAt: now,
          },
          {
            entryId: 'ent-5',
            seq: 5,
            kind: 'assistant_message',
            role: 'assistant',
            runId: completedRunId,
            contentText:
              '已核验 `src/BotAgent.Panel/ZbaRoutes.cs` 路由守卫：\n\n- 仅接受请求头 `Authorization: Bearer <token>`，严格校验 `ZbaScope.Admin`；\n- 只读令牌与查询串令牌直接拒绝（Fail-Closed `403`）。',
            payloadJson: '{}',
            contentBytes: 140,
            truncated: false,
            compactionEpoch: 0,
            sourceSessionId: sessionId,
            createdAt: now,
          },
        ]

        if (options.enableLiveSse) {
          baseItems.push({
            entryId: 'ent-6',
            seq: 6,
            kind: 'user_input',
            role: 'user',
            runId: liveRunId,
            contentText: '接着验证实时 ReasoningBlock 展开计时与工具卡片收拢过渡。',
            payloadJson: '{}',
            contentBytes: 60,
            truncated: false,
            compactionEpoch: 0,
            sourceSessionId: sessionId,
            createdAt: now,
          })
          if (liveCompleted) {
            baseItems.push(
              {
                entryId: 'ent-7',
                seq: 7,
                kind: 'reasoning',
                role: 'assistant',
                runId: liveRunId,
                contentText: '实时流帧已完整归并，确认退出 liveRun 时无重复气泡与布局跳变。',
                payloadJson: '{}',
                contentBytes: 72,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'ent-8',
                seq: 8,
                kind: 'tool_call',
                role: 'assistant',
                runId: liveRunId,
                toolCallId: 'tc-live-1',
                toolName: 'grep_search',
                contentText: '{"pattern":"stream_completed","path":"src/web/src/"}',
                payloadJson: '{"autoApproved":true}',
                contentBytes: 58,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'ent-9',
                seq: 9,
                kind: 'tool_result',
                role: 'tool',
                runId: liveRunId,
                toolCallId: 'tc-live-1',
                toolName: 'grep_search',
                contentText: 'Matched reconcileTerminalRun in use-agent-session-store.ts',
                payloadJson: '{"ok":true,"durationMs":46,"autoApproved":true}',
                contentBytes: 56,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'ent-10',
                seq: 10,
                kind: 'assistant_message',
                role: 'assistant',
                runId: liveRunId,
                contentText: '实时流转已完成并收敛至持久化记录：`ReasoningBlock` 与 `ActivityTimelineBlock` 已自动折叠就位。',
                payloadJson: '{}',
                contentBytes: 98,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              }
            )
          }
        }

        await route.fulfill({
          json: {
            sessionId,
            headSeq: baseItems.length,
            compactionEpoch: 0,
            nextBeforeSeq: null,
            items: baseItems,
          },
        })
        return
      }

      if (pathname.endsWith('/inputs') && req.method() === 'GET') {
        await route.fulfill({ json: { sessionId, items: [] } })
        return
      }

      if (pathname.endsWith('/subagents') && req.method() === 'GET') {
        await route.fulfill({
          json: {
            parentSessionId: sessionId,
            items: [
              {
                childSessionId: 'sub-p5-1',
                parentSessionId: sessionId,
                title: 'UI Token 对比度检查器',
                state: 'running',
                delegatedTools: ['read_file', 'grep_search'],
                modelProfileId: 'primary',
                inheritContext: false,
                lastReportSeq: 2,
                createdAt: now,
                updatedAt: now,
                approvalMode,
              },
            ],
          },
        })
        return
      }

      if (pathname.endsWith('/attempts') && req.method() === 'GET') {
        await route.fulfill({
          json: {
            sessionId,
            items: [
              {
                attemptId: 'att-p5-1',
                runId: completedRunId,
                stepIndex: 1,
                attemptIndex: 1,
                protocolMode: 'native_tools',
                fallbackReason: '',
                providerId: 'primary',
                modelId: 'claude-sonnet-4-6',
                status: 'succeeded',
                promptTokens: 4800,
                completionTokens: 360,
                cachedPromptTokens: null,
                durationMs: 640,
                errorCode: '',
                safeErrorSummary: '',
                createdAt: now,
              },
            ],
          },
        })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/stream`) {
        streamCount += 1
        if (options.enableLiveSse && streamCount === 1) {
          const f1 = { seq: 1, sessionId, runId: liveRunId, stepIndex: 1, kind: 'run_started', timestamp: now }
          const f2 = {
            seq: 2,
            sessionId,
            runId: liveRunId,
            stepIndex: 1,
            kind: 'reasoning_delta',
            timestamp: now,
            text: '正在实时流式校验：ReasoningBlock 展开并显示计时，ToolCallCard 保持内联展开…',
          }
          const f3 = {
            seq: 3,
            sessionId,
            runId: liveRunId,
            stepIndex: 1,
            kind: 'tool_call_started',
            timestamp: now,
            toolCallId: 'tc-live-1',
            toolName: 'grep_search',
            argumentsJson: '{"pattern":"stream_completed","path":"src/web/src/"}',
            autoApproved: true,
          }
          await route.fulfill({
            status: 200,
            headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
            body: [
              'event: ready\ndata: {"ok":true}\n\n',
              `id: 1\nevent: run_started\ndata: ${JSON.stringify(f1)}\n\n`,
              `id: 2\nevent: reasoning_delta\ndata: ${JSON.stringify(f2)}\n\n`,
              `id: 3\nevent: tool_call_started\ndata: ${JSON.stringify(f3)}\n\n`,
            ].join(''),
          })
          return
        }

        if (options.enableLiveSse && streamCount === 2) {
          await waitSecondSse
          liveCompleted = true
          activeRunId = null
          const f4 = {
            seq: 4,
            sessionId,
            runId: liveRunId,
            stepIndex: 1,
            kind: 'tool_call_completed',
            timestamp: now,
            toolCallId: 'tc-live-1',
            toolName: 'grep_search',
            ok: true,
            durationMs: 46,
            autoApproved: true,
          }
          const f5 = {
            seq: 5,
            sessionId,
            runId: liveRunId,
            stepIndex: 2,
            kind: 'assistant_delta',
            timestamp: now,
            text: '实时流转已完成并收敛至持久化记录：`ReasoningBlock` 与 `ActivityTimelineBlock` 已自动折叠就位。',
          }
          const f6 = { seq: 6, sessionId, runId: liveRunId, stepIndex: 2, kind: 'run_completed', timestamp: now }
          await route.fulfill({
            status: 200,
            headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
            body: [
              'event: ready\ndata: {"ok":true}\n\n',
              `id: 4\nevent: tool_call_completed\ndata: ${JSON.stringify(f4)}\n\n`,
              `id: 5\nevent: assistant_delta\ndata: ${JSON.stringify(f5)}\n\n`,
              `id: 6\nevent: run_completed\ndata: ${JSON.stringify(f6)}\n\n`,
            ].join(''),
          })
          return
        }

        await route.fulfill({
          status: 200,
          headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
          body: 'event: ready\ndata: {"ok":true}\n\n',
        })
        return
      }

      await route.continue()
    })
  }

  return {
    installRoutes,
    completeLiveRun: () => {
      releaseSecondSse?.()
    },
  }
}

for (const theme of THEMES) {
  for (const vp of VIEWPORTS) {
    test(`Phase 5 visual & WCAG audit: ${theme} @ ${vp.width}x${vp.height}`, async ({ page }) => {
      const consoleErrors: string[] = []
      page.on('console', (msg) => {
        if (msg.type() === 'error') consoleErrors.push(msg.text())
      })
      page.on('pageerror', (err) => consoleErrors.push(err.message))

      const isDesktopAudit = vp.width === 1440
      const mock = setupHarnessRoutes(page, { enableLiveSse: isDesktopAudit })

      try {
        await page.setViewportSize(vp)
        await page.addInitScript((value) => {
          localStorage.setItem('botagent-appearance', value)
          localStorage.removeItem('botagent.ui.agentPaneWidths.v1')
        }, theme)
        await mock.installRoutes()

        // 1. AuthGate
        await page.goto('/web/')
        await expect(page.getByTestId('auth-gate')).toBeVisible()
        await expect(page.locator('html')).toHaveAttribute('data-theme', theme)

        if (isDesktopAudit) {
          await auditThemeWcagContrast(page, theme)
          const authRadius = await page.evaluate(() => getComputedStyle(document.querySelector('.auth-card')!).borderRadius)
          expect(authRadius, 'hairline workbench uses zero radius').toBe('0px')
          await saveShot(page, `p5-${vp.width}-${theme}-auth`)
        } else if (vp.width === 390 && theme === 'dark') {
          await saveShot(page, `p5-${vp.width}-${theme}-auth`)
        }
        await assertNoOverflow(page)

        // Connect and unlock admin mode
        await page.getByTestId('token-input').fill(ADMIN_TOKEN)
        await page.getByTestId('connect-button').click()
        await expect(page.getByTestId('agent-workspace-view')).toBeVisible()
        await page.getByTestId('agent-unlock-admin').click()
        await expect(page.getByTestId('wc-console')).toBeVisible()
        await expect(page.getByTestId('agent-signal-line')).toHaveCount(0)

        if (isDesktopAudit) {
          // 2a. Capture active streaming ReasoningBlock + ToolCallCard liveRun state
          await expect(page.getByTestId('wc-live-run')).toBeVisible({ timeout: 8_000 })
          await expect(page.getByTestId('wc-live-run').getByTestId('wc-reasoning-block')).toBeVisible()
          await expect(page.getByTestId('wc-live-tools')).toBeVisible()
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-chat-live`)

          // 2b. Let SSE complete & verify zero-duplicate persisted collapse
          mock.completeLiveRun()
          await expect(page.getByTestId('wc-live-run')).toHaveCount(0, { timeout: 8_000 })
          await expect(page.getByTestId('wc-entry-10')).toBeVisible({ timeout: 8_000 })

          // Enable full_access -> assert zero obstructive top banner
          await page.getByTestId('agent-approval-mode-switch').click()
          await expect(page.getByTestId('agent-full-access-confirm')).toBeVisible()
          await page.getByTestId('agent-full-access-submit').click()
          await expect(page.getByTestId('agent-full-access-banner')).toHaveCount(0)
          await expect(page.getByTestId('agent-approval-mode-switch')).toHaveAttribute('data-approval-mode', 'full_access')
          await expect(page.getByTestId('inspector-tab-approvals')).toContainText('1')
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-chat-collapsed`)

          // 2c. Expand persisted ReasoningBlock & ActivityTimelineBlock / ToolCallCard (2-column hairline split)
          await page.locator('[data-testid^="wc-reasoning-toggle"]').first().click()
          await expect(page.locator('[data-testid="wc-reasoning-body"]').first()).toBeVisible()
          await page.locator('[data-testid^="wc-activity-toggle-"]').first().click()
          await page.locator('[data-testid^="wc-tool-toggle-"]').first().click()
          await expect(page.locator('[data-testid^="wc-tool-detail-"]').first()).toBeVisible()
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-chat-expanded`)

          // 2d. Widen right companion pane >= 420px via keyboard resizer -> short Chinese tab labels appear
          // Round1 FE P2-3: desktop docked shell uses single 1px hairline dividers (sidebar & docked drawer drop redundant borders)
          const singleHairline = await page.evaluate(() => {
            const sb = document.querySelector('.agw-sidebar')
            const dr = document.querySelector('.agw-inspector-drawer.is-docked')
            const lr = document.querySelector('[data-testid="agent-left-resizer"]')
            const rr = document.querySelector('[data-testid="agent-right-resizer"]')
            return {
              sidebarRight: sb ? getComputedStyle(sb).borderRightWidth : '',
              drawerLeft: dr ? getComputedStyle(dr).borderLeftWidth : '',
              leftResizerWidth: lr ? lr.getBoundingClientRect().width : 0,
              rightResizerWidth: rr ? rr.getBoundingClientRect().width : 0,
            }
          })
          expect(singleHairline.sidebarRight).toBe('0px')
          expect(singleHairline.drawerLeft).toBe('0px')
          expect(singleHairline.leftResizerWidth).toBe(1)
          expect(singleHairline.rightResizerWidth).toBe(1)

          const rightResizer = page.getByTestId('agent-right-resizer')
          await expect(rightResizer).toBeVisible()
          await rightResizer.focus()
          await page.keyboard.press('Shift+ArrowLeft')
          await page.keyboard.press('Shift+ArrowLeft')
          await expect(page.getByTestId('inspector-tab-subagents').locator('.agw-tab-word')).toBeVisible()
          const centerBox = await page.locator('.agw-center-col').boundingBox()
          expect(centerBox).not.toBeNull()
          expect(centerBox!.width, 'center column stays >= 420px when resizing panes').toBeGreaterThanOrEqual(420)
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-chat-wide-companion`)

          // 2e. Open AgentCwdPicker, drill down, screenshot & idle hot-switch PATCH /target
          await page.getByTestId('agent-composer-cwd-trigger').click()
          await expect(page.getByTestId('agent-cwd-picker')).toBeVisible()
          await page.getByTestId('cwd-dir-entry-repos').locator('.agw-cwd-dir-main').click()
          await expect(page.getByTestId('cwd-dir-entry-bot-agent')).toContainText('工作区')
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-cwd-picker`)
          await page.getByTestId('cwd-dir-select-bot-agent').click()
          await expect(page.getByTestId('agent-cwd-picker')).toHaveCount(0)
          await expect(page.getByTestId('agent-sidebar-cwd-trigger')).toContainText('E:\\bot\\repos\\bot-agent')

          // 2f. Settings Hub (Overview & Configuration) in all 4 themes + Round1 FE P1-3 UiSwitch WCAG audit
          await openSettingsHub(page)
          await expect(page.getByTestId('overview')).toBeVisible()
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-overview`)

          await goToSettingsSection(page, 'configuration')
          await expect(page.getByTestId('config-fields')).toBeVisible()
          const switchAudit = await page.evaluate(() => {
            const parseRgb = (raw: string): [number, number, number] => {
              const m = raw.match(/\d+(\.\d+)?/g) ?? ['0', '0', '0']
              return [Number(m[0]) / 255, Number(m[1]) / 255, Number(m[2]) / 255]
            }
            const lum = (rgb: [number, number, number]): number => {
              const lin = rgb.map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
              return 0.2126 * lin[0]! + 0.7152 * lin[1]! + 0.0722 * lin[2]!
            }
            const ratio = (a: string, b: string): number => {
              const la = lum(parseRgb(a))
              const lb = lum(parseRgb(b))
              return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05)
            }
            const rootCss = getComputedStyle(document.documentElement)
            const sw = document.querySelector('.ui-switch-input')
            const thumbBg = sw ? getComputedStyle(sw, '::before').backgroundColor : ''
            const trackBg = sw ? getComputedStyle(sw).backgroundColor : ''
            const onPrimary = rootCss.getPropertyValue('--on-primary')
            const primary = rootCss.getPropertyValue('--primary')
            const badText = rootCss.getPropertyValue('--bad-text')
            const badBg = rootCss.getPropertyValue('--bad-bg')
            const parseHex = (h: string): string => {
              let s = h.trim().replace(/^#/, '')
              if (s.length === 3) {
                s = [...s].map((ch) => ch + ch).join('')
              }
              return `rgb(${parseInt(s.slice(0, 2), 16)}, ${parseInt(s.slice(2, 4), 16)}, ${parseInt(s.slice(4, 6), 16)})`
            }
            return {
              switchFound: Boolean(sw),
              currentThumbRatio: sw ? Number(ratio(thumbBg, trackBg).toFixed(2)) : 0,
              checkedThumbRatio: Number(ratio(parseHex(onPrimary), parseHex(primary)).toFixed(2)),
              badTextRatio: Number(ratio(parseHex(badText), parseHex(badBg)).toFixed(2)),
            }
          })
          expect(switchAudit.checkedThumbRatio, `[${theme}] switch checked thumb >= 3.0:1`).toBeGreaterThanOrEqual(3.0)
          if (switchAudit.switchFound) {
            expect(switchAudit.currentThumbRatio, `[${theme}] switch current thumb >= 3.0:1`).toBeGreaterThanOrEqual(3.0)
          }
          expect(switchAudit.badTextRatio, `[${theme}] --bad-text on --bad-bg >= 4.5:1`).toBeGreaterThanOrEqual(4.5)
          await assertNoOverflow(page)
          await saveShot(page, `p5-${vp.width}-${theme}-config`)
        } else if (vp.width === 1920) {
          await expect(page.getByTestId('wc-entry-5')).toBeVisible()
          await expect(page.getByTestId('agent-companion-dock')).toBeVisible()
          await assertNoOverflow(page)
          await saveShot(page, `p5-1920-${theme}-chat`)
        } else if (vp.width === 1180) {
          await expect(page.getByTestId('wc-entry-5')).toBeVisible()
          await expect(page.getByTestId('agent-companion-dock')).toHaveCount(0)
          await page.getByTestId('agent-companion-toggle').click()
          await expect(page.getByTestId('agent-companion-dock')).toBeVisible()
          const rightResizer = page.getByTestId('agent-right-resizer')
          await rightResizer.focus()
          await page.keyboard.press('End')
          const centerBox = await page.locator('.agw-center-col').boundingBox()
          expect(centerBox).not.toBeNull()
          expect(centerBox!.width).toBeGreaterThanOrEqual(420)
          await assertNoOverflow(page)
          await saveShot(page, `p5-1180-${theme}-chat-docked`)
        } else if (vp.width === 768) {
          await expect(page.getByTestId('wc-entry-5')).toBeVisible()
          const headerBox = await page.getByTestId('agent-session-header').boundingBox()
          expect(headerBox).not.toBeNull()
          expect(headerBox!.height).toBeLessThanOrEqual(48)
          await expect(page.getByTestId('agent-mobile-tabs')).toBeVisible()
          await assertNoOverflow(page)
          await saveShot(page, `p5-768-${theme}-chat`)
        } else {
          // 390x844 mobile
          await expect(page.getByTestId('wc-entry-5')).toBeVisible()
          const headerBox = await page.getByTestId('agent-session-header').boundingBox()
          expect(headerBox).not.toBeNull()
          expect(headerBox!.height).toBeLessThanOrEqual(48)
          await expect(page.getByTestId('agent-mobile-tabs')).toBeVisible()
          await assertNoOverflow(page)
          await saveShot(page, `p5-390-${theme}-chat`)
        }

        expect(consoleErrors, `[${theme} @ ${vp.width}] console/page errors`).toEqual([])
      } finally {
        mock.completeLiveRun()
        await page.unrouteAll({ behavior: 'wait' }).catch(() => undefined)
      }
    })
  }
}
