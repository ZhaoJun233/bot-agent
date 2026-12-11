import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { ADMIN_TOKEN, connectToApp } from './_helpers/navigation'

const adminHeaders = { Authorization: 'Bearer ' + ADMIN_TOKEN }
const VISUAL_OUT = process.env.PHASE4_VISUAL_OUT || ''

async function maybeShot(page: Page, name: string): Promise<void> {
  if (!VISUAL_OUT) return
  mkdirSync(VISUAL_OUT, { recursive: true })
  await page.screenshot({ path: join(VISUAL_OUT, `${name}.png`), fullPage: false })
}

async function cleanupHarnessE2E(request: APIRequestContext): Promise<void> {
  const res = await request.get('/zba/v1/agent/sessions?includeArchived=false&limit=100', { headers: adminHeaders })
  if (!res.ok()) return
  const page = (await res.json()) as { items: Array<{ sessionId: string; title: string; status: string }> }
  for (const s of page.items) {
    if (s.title.startsWith('E2E-P4-') && s.status !== 'archived') {
      await request.post(`/zba/v1/agent/sessions/${encodeURIComponent(s.sessionId)}/archive`, {
        headers: { ...adminHeaders, 'Idempotency-Key': `e2e-p4-clean-${s.sessionId}-${Date.now()}` },
      })
    }
  }
}

test('Phase 4: Bearer-SSE streaming reasoning/tools, afterSeq reconnect convergence, CwdPicker drill-down & idle target hot-switch', async ({ page, request }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1440, height: 900 })
  await cleanupHarnessE2E(request)

  const sessionId = 'e2e-p4-stream-sess'
  const runId = 'e2e-p4-run-1'
  const now = '2026-12-07T12:00:00Z'
  let sessionCwd = 'C:\\work'
  let sessionTargetId = 'local.container'
  let activeRunId: string | null = null
  let persistedDone = false
  let streamAttempts = 0
  const seenAfterSeqs: number[] = []
  const seenStreamAuths: Array<string | null> = []

  try {
    // Seed a real session or intercept cleanly for deterministic SSE & directory probe
    await page.route('**/zba/v1/**', async (route) => {
      const req = route.request()
      const url = new URL(req.url())
      const pathname = url.pathname

      if (pathname === '/zba/v1/meta') {
        const upstream = await route.fetch()
        const json = await upstream.json() as { features?: string[] }
        const features = Array.isArray(json.features) ? json.features : []
        if (!features.includes('agent.sessions.stream')) features.push('agent.sessions.stream')
        await route.fulfill({ status: 200, json: { ...json, features } })
        return
      }

      if (pathname === '/zba/v1/agent/sessions' && req.method() === 'GET') {
        await route.fulfill({
          json: {
            items: [
              {
                sessionId,
                scopeKind: 'workspace_owner',
                scopeKey: 'workspace:owner',
                title: 'E2E-P4-流式工作台',
                status: 'active',
                isCurrent: true,
                activeRunId,
                headSeq: persistedDone ? 5 : 1,
                compactionEpoch: 0,
                rolloutBytes: persistedDone ? 1280 : 256,
                softLimitWarning: false,
                targetId: sessionTargetId,
                updatedAt: now,
                approvalMode: 'tool_level',
                cwd: sessionCwd,
              },
            ],
            workspaceTotalBytes: 1280,
            softLimitWarning: false,
            defaultApprovalMode: 'tool_level',
          },
        })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/target` && req.method() === 'PATCH') {
        const body = req.postDataJSON() as { targetId: string; cwd?: string }
        sessionTargetId = body.targetId
        sessionCwd = body.cwd ?? ''
        await route.fulfill({
          json: {
            sessionId,
            scopeKind: 'workspace_owner',
            scopeKey: 'workspace:owner',
            title: 'E2E-P4-流式工作台',
            status: 'active',
            isCurrent: true,
            activeRunId,
            headSeq: persistedDone ? 5 : 1,
            compactionEpoch: 0,
            rolloutBytes: 256,
            softLimitWarning: false,
            targetId: sessionTargetId,
            updatedAt: now,
            approvalMode: 'tool_level',
            cwd: sessionCwd,
          },
        })
        return
      }

      if (pathname === '/zba/v1/agent/directories' && req.method() === 'GET') {
        const t = url.searchParams.get('targetId') || 'local.container'
        const p = url.searchParams.get('path') || ''
        if (t === 'node:e2e-legacy') {
          await route.fulfill({
            json: {
              ok: false,
              targetId: t,
              currentPath: '/srv/legacy',
              parentPath: null,
              suggestedRoots: ['/srv/legacy'],
              directories: [],
              errorCode: 'dir_probe_unsupported',
            },
          })
          return
        }
        if (p === 'C:\\work\\repos') {
          await route.fulfill({
            json: {
              ok: true,
              targetId: t,
              currentPath: 'C:\\work\\repos',
              parentPath: 'C:\\work',
              suggestedRoots: ['C:\\work', 'C:\\work\\repos'],
              directories: [
                { name: 'bot-agent', fullPath: 'C:\\work\\repos\\bot-agent', hasWorkspaceMarker: true },
              ],
              errorCode: null,
            },
          })
          return
        }
        await route.fulfill({
          json: {
            ok: true,
            targetId: t,
            currentPath: 'C:\\work',
            parentPath: 'E:\\',
            suggestedRoots: ['C:\\work', 'C:\\work\\repos'],
            directories: [
              { name: 'repos', fullPath: 'C:\\work\\repos', hasWorkspaceMarker: true },
              { name: 'agent-docs', fullPath: 'C:\\work\\agent-docs', hasWorkspaceMarker: false },
            ],
            errorCode: null,
          },
        })
        return
      }

      if (pathname === '/zba/v1/execution-nodes' && req.method() === 'GET') {
        await route.fulfill({
          json: {
            enabled: true,
            serverPinSha256: 'e2e-pin',
            items: [
              {
                nodeId: 'e2e-legacy',
                targetId: 'node:e2e-legacy',
                connected: true,
                targetEpoch: 1,
                apiEnabled: true,
                os: 'linux',
                arch: 'x64',
                shell: '/bin/sh',
                agentHome: '/srv/legacy',
                activeGrants: 0,
              },
            ],
          },
        })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/rollout`) {
        const items = persistedDone
          ? [
              {
                entryId: 'e-u1',
                seq: 1,
                kind: 'user_input',
                role: 'user',
                runId,
                contentText: '核查 BotAgent 流式链路与目录探测边界',
                payloadJson: '{}',
                contentBytes: 42,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'e-r1',
                seq: 2,
                kind: 'reasoning',
                role: 'assistant',
                runId,
                contentText: '先验证 Bearer-SSE 断点续传与零重复收口。',
                payloadJson: '{}',
                contentBytes: 42,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'e-tc1',
                seq: 3,
                kind: 'tool_call',
                role: 'assistant',
                runId,
                toolCallId: 'tc-e2e-1',
                toolName: 'read_file',
                contentText: '{"path":"src/BotAgent.Panel/ZbaRoutes.cs"}',
                payloadJson: '{"autoApproved":true}',
                contentBytes: 44,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'e-tr1',
                seq: 4,
                kind: 'tool_result',
                role: 'tool',
                runId,
                toolCallId: 'tc-e2e-1',
                toolName: 'read_file',
                contentText: 'agent.sessions.stream route verified',
                payloadJson: '{"ok":true,"durationMs":112,"autoApproved":true}',
                contentBytes: 36,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
              {
                entryId: 'e-a1',
                seq: 5,
                kind: 'assistant_message',
                role: 'assistant',
                runId,
                contentText: '已完成 **Bearer-SSE** 断线续传与目录自检热切换核验：`PATCH /target` 返回正常。',
                payloadJson: '{}',
                contentBytes: 64,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
            ]
          : [
              {
                entryId: 'e-u1',
                seq: 1,
                kind: 'user_input',
                role: 'user',
                runId,
                contentText: '核查 BotAgent 流式链路与目录探测边界',
                payloadJson: '{}',
                contentBytes: 42,
                truncated: false,
                compactionEpoch: 0,
                sourceSessionId: sessionId,
                createdAt: now,
              },
            ]
        await route.fulfill({
          json: {
            sessionId,
            headSeq: items.length,
            compactionEpoch: 0,
            nextBeforeSeq: null,
            items,
          },
        })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/inputs`) {
        await route.fulfill({ json: { sessionId, items: [] } })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/subagents`) {
        await route.fulfill({ json: { parentSessionId: sessionId, items: [] } })
        return
      }

      if (pathname === `/zba/v1/agent/sessions/${sessionId}/attempts`) {
        await route.fulfill({
          json: {
            sessionId,
            items: [
              {
                attemptId: 'att-1',
                runId,
                stepIndex: 1,
                attemptIndex: 1,
                protocolMode: 'native_tools',
                fallbackReason: '',
                providerId: 'primary',
                modelId: 'synthetic-model',
                status: 'succeeded',
                promptTokens: 4800,
                completionTokens: 360,
                cachedPromptTokens: null,
                durationMs: 920,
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
        streamAttempts += 1
        seenAfterSeqs.push(Number(url.searchParams.get('afterSeq') ?? '0'))
        seenStreamAuths.push(await req.headerValue('authorization'))
        expect(url.search).not.toContain(ADMIN_TOKEN)

        if (streamAttempts === 1) {
          activeRunId = runId
          const frame1 = {
            seq: 1,
            sessionId,
            runId,
            stepIndex: 1,
            kind: 'run_started',
            timestamp: now,
          }
          const frame2 = {
            seq: 2,
            sessionId,
            runId,
            stepIndex: 1,
            kind: 'reasoning_delta',
            timestamp: now,
            text: '先验证 Bearer-SSE 断点续传与零重复收口。',
          }
          const body = [
            'event: ready\ndata: {"ok":true}\n\n',
            `id: 1\nevent: run_started\ndata: ${JSON.stringify(frame1)}\n\n`,
            `id: 2\nevent: reasoning_delta\ndata: ${JSON.stringify(frame2)}\n\n`,
          ].join('')
          // Connection 1 drops mid-run to exercise afterSeq reconnect
          await route.fulfill({
            status: 200,
            headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
            body,
          })
          return
        }

        if (streamAttempts === 2) {
          // Connection 2 replays after afterSeq=2 -> tool call + assistant delta, holds completed cleanly
          persistedDone = true
          activeRunId = null
          const f3 = {
            seq: 3,
            sessionId,
            runId,
            stepIndex: 1,
            kind: 'tool_call_started',
            timestamp: now,
            toolCallId: 'tc-e2e-1',
            toolName: 'read_file',
            argumentsJson: '{"path":"src/BotAgent.Panel/ZbaRoutes.cs"}',
            autoApproved: true,
          }
          const f4 = {
            seq: 4,
            sessionId,
            runId,
            stepIndex: 1,
            kind: 'tool_call_completed',
            timestamp: now,
            toolCallId: 'tc-e2e-1',
            toolName: 'read_file',
            ok: true,
            durationMs: 112,
            autoApproved: true,
          }
          const f5 = {
            seq: 5,
            sessionId,
            runId,
            stepIndex: 2,
            kind: 'assistant_delta',
            timestamp: now,
            text: '已完成 **Bearer-SSE** 断线续传与目录自检热切换核验：`PATCH /target` 返回正常。',
          }
          const f6 = {
            seq: 6,
            sessionId,
            runId,
            stepIndex: 2,
            kind: 'run_completed',
            timestamp: now,
          }
          const body = [
            'event: ready\ndata: {"ok":true}\n\n',
            `id: 3\nevent: tool_call_started\ndata: ${JSON.stringify(f3)}\n\n`,
            `id: 4\nevent: tool_call_completed\ndata: ${JSON.stringify(f4)}\n\n`,
            `id: 5\nevent: assistant_delta\ndata: ${JSON.stringify(f5)}\n\n`,
            `id: 6\nevent: run_completed\ndata: ${JSON.stringify(f6)}\n\n`,
          ].join('')
          await route.fulfill({
            status: 200,
            headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
            body,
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

    await connectToApp(page, ADMIN_TOKEN)
    await page.getByTestId('agent-unlock-admin').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()

    // 1. Live reasoning arrives via Bearer-SSE, reconnects with afterSeq=2, completes and converges with zero duplicates
    await expect(page.getByTestId('wc-entry-5')).toBeVisible({ timeout: 8_000 })
    expect(seenAfterSeqs[0]).toBe(0)
    expect(seenAfterSeqs).toContain(2)
    expect(seenStreamAuths.every((a) => a === `Bearer ${ADMIN_TOKEN}`)).toBe(true)
    await expect(page.getByTestId('wc-live-run')).toHaveCount(0)
    await expect(page.locator('.agw-assistant-turn')).toHaveCount(1)

    // 2. Verify Q4 persisted reasoning strip toggles cleanly & Q5 activity pair opens structured ToolCallCard
    await expect(page.getByTestId('wc-reasoning-block')).toBeVisible()
    await expect(page.getByTestId('wc-reasoning-body')).toHaveCount(0)
    await page.getByTestId('wc-reasoning-toggle').click()
    await expect(page.getByTestId('wc-reasoning-body')).toContainText('先验证 Bearer-SSE')

    await page.getByTestId('wc-activity-toggle-act-3-4').click()
    await expect(page.getByTestId('wc-tool-toggle-tc-e2e-1')).toContainText('免审批')
    await page.getByTestId('wc-tool-toggle-tc-e2e-1').click()
    await expect(page.getByTestId('wc-tool-detail-tc-e2e-1')).toContainText('ZbaRoutes.cs')
    await expect(page.getByTestId('wc-tool-detail-tc-e2e-1')).toContainText('agent.sessions.stream route verified')
    await maybeShot(page, 'p4-light-harness-expanded')

    // Switch to dark theme for second visual check
    await page.getByTestId('theme-preset-trigger').click()
    await page.getByTestId('theme-preset-dark').click()
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark')
    await maybeShot(page, 'p4-dark-harness-expanded')

    // 3. CwdPicker self-detection drill-down + idle session PATCH /target + legacy node fallback
    await page.getByTestId('agent-composer-cwd-trigger').click()
    await expect(page.getByTestId('agent-cwd-picker')).toBeVisible()
    await expect(page.getByTestId('cwd-picker-input')).toHaveAttribute('placeholder', '例如 /workspace/repo 或 C:\\work')
    await expect(page.getByTestId('cwd-dir-entry-repos')).toBeVisible()
    await page.getByTestId('cwd-dir-entry-repos').locator('.agw-cwd-dir-main').click()
    await expect(page.getByTestId('cwd-dir-entry-bot-agent')).toContainText('工作区')
    await maybeShot(page, 'p4-dark-cwd-picker')

    // Select bot-agent workspace directly -> triggers PATCH /target on idle session
    await page.getByTestId('cwd-dir-select-bot-agent').click()
    await expect(page.getByTestId('agent-cwd-picker')).toHaveCount(0)
    await expect(page.getByTestId('agent-sidebar-cwd-trigger')).toContainText('C:\\work\\repos\\bot-agent')

    // Legacy remote node shows dir_probe_unsupported & allows manual apply
    await page.getByTestId('agent-sidebar-cwd-trigger').click()
    await page.getByTestId('cwd-picker-target').selectOption('node:e2e-legacy')
    await expect(page.getByTestId('cwd-probe-fallback-notice')).toBeVisible()
    await page.getByTestId('cwd-picker-input').fill('')
    await expect(page.getByTestId('cwd-picker-input')).toHaveValue('')
    await maybeShot(page, 'r1-manual-path-placeholder')
    await page.getByTestId('cwd-picker-input').fill('/srv/legacy/custom-app')
    await page.getByTestId('cwd-picker-apply-manual').click()
    await expect(page.getByTestId('agent-sidebar-cwd-trigger')).toContainText('/srv/legacy/custom-app')

    // Zero horizontal overflow
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(1)
    expect(pageErrors).toEqual([])
  } finally {
    await page.unrouteAll({ behavior: 'wait' }).catch(() => undefined)
    try { await cleanupHarnessE2E(request) } catch {}
  }
})
