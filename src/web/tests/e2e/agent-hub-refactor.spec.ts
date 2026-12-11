import { expect, test, type APIRequestContext } from '@playwright/test'
import { ADMIN_TOKEN, connectToApp, goToSettingsSection } from './_helpers/navigation'

const adminHeaders = { Authorization: 'Bearer ' + ADMIN_TOKEN }

async function cleanupHubE2E(request: APIRequestContext): Promise<void> {
  const wakesRes = await request.get('/zba/v1/wakes', { headers: adminHeaders })
  if (wakesRes.ok()) {
    const wakesBody = (await wakesRes.json()) as { items?: Array<{ endpointId: string; displayName: string }> }
    for (const ep of wakesBody.items ?? []) {
      if (ep.displayName.startsWith('E2E-HUB-')) {
        await request.delete(`/zba/v1/wakes/${encodeURIComponent(ep.endpointId)}`, {
          headers: { ...adminHeaders, 'Idempotency-Key': `e2e-hub-clean-wk-${ep.endpointId}-${Date.now()}` },
        })
      }
    }
  }

  const sessRes = await request.get('/zba/v1/agent/sessions?includeArchived=false&limit=100', { headers: adminHeaders })
  if (sessRes.ok()) {
    const sessBody = (await sessRes.json()) as { items?: Array<{ sessionId: string; title: string; status: string }> }
    for (const s of sessBody.items ?? []) {
      if (s.title.startsWith('E2E-HUB-') && s.status !== 'archived') {
        await request.post(`/zba/v1/agent/sessions/${encodeURIComponent(s.sessionId)}/archive`, {
          headers: { ...adminHeaders, 'Idempotency-Key': `e2e-hub-clean-ag-${s.sessionId}-${Date.now()}` },
        })
      }
    }
  }
}

test('Agent Hub: #/chat default, readonly isolation, G2 draft/IME, G4 approval strip & 4-tab drawer, G7 hash nav & lock wipe', async ({ page, request }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1440, height: 900 })
  await expect.poll(async () => {
    const res = await request.get('/zba/v1/health')
    if (!res.ok()) return false
    const body = (await res.json()) as { ready?: boolean }
    return body.ready === true
  }, { timeout: 15_000 }).toBe(true)
  await cleanupHubE2E(request)

  const agentSessionReadsInReadonly: string[] = []
  const sessionCreationRequests: string[] = []
  let readOnlyPhase = true

  page.on('request', req => {
    const pathname = new URL(req.url()).pathname
    if (readOnlyPhase && pathname.startsWith('/zba/v1/agent/sessions')) {
      agentSessionReadsInReadonly.push(`${req.method()} ${pathname}`)
    }
    if (req.method() === 'POST' && (pathname === '/zba/v1/agent/sessions' || pathname.endsWith('/prompt'))) {
      sessionCreationRequests.push(pathname)
    }
  })

  try {
    // 1. Default landing #/chat (or initial empty hash resolved to #/chat) in safe read-only mode (no private agent session calls)
    await connectToApp(page, ADMIN_TOKEN)
    await expect.poll(() => new URL(page.url()).hash).toMatch(/^(#\/chat)?$/)
    await expect(page.getByTestId('agent-readonly-gate')).toBeVisible()
    await expect(page.getByTestId('agent-sidebar-readonly-note')).toBeVisible()
    expect(agentSessionReadsInReadonly).toEqual([])

    readOnlyPhase = false
    await page.getByTestId('agent-unlock-admin').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()

    // 2. G2 Draft new session + starter prefill only (does not auto-create session)
    await page.getByTestId('agent-new-session').click()
    await expect(page.getByTestId('agent-draft-bar')).toBeVisible()
    await expect(page.getByTestId('agent-starter-0')).toBeVisible()
    await page.getByTestId('agent-starter-0').click()
    const input = page.getByTestId('wc-input-text')
    await expect(input).not.toHaveValue('')
    expect(sessionCreationRequests).toEqual([])

    // 3. IME composing Enter must NOT submit
    await input.evaluate(el => {
      const evt = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })
      Object.defineProperty(evt, 'isComposing', { value: true })
      el.dispatchEvent(evt)
    })
    expect(sessionCreationRequests).toEqual([])

    // 4. First message auto-creates session + dispatches prompt
    await page.getByTestId('wc-new-title').fill('E2E-HUB-草稿新建')
    await input.fill('E2E-HUB-首条自动建会话消息')
    await page.getByTestId('wc-input-submit').click()

    const createdRow = page.locator('[data-testid="agent-active-threads"] [data-testid^="agent-thread-item-"]', {
      hasText: 'E2E-HUB-草稿新建',
    }).first()
    await expect(createdRow).toBeVisible({ timeout: 15_000 })
    const createdId = ((await createdRow.getAttribute('data-testid')) ?? '').replace('agent-thread-item-', '')
    expect(createdId).toMatch(/^ws-/)
    await expect(page.getByTestId('wc-transcript')).toContainText('E2E-HUB-首条自动建会话消息')

    // Wait for background run (targeting closed mock port 1) to settle
    await expect.poll(async () => {
      const res = await request.get('/zba/v1/agent/sessions?limit=50', { headers: adminHeaders })
      const body = (await res.json()) as { items: Array<{ sessionId: string; activeRunId?: string | null }> }
      return body.items.find(i => i.sessionId === createdId)?.activeRunId ?? null
    }, { timeout: 15_000 }).toBeNull()

    // 5. Mock Attempts (with fallbackReason + safeErrorSummary) & pending Approval + /decide
    let approvedId: string | null = null
    await page.route(`**/zba/v1/agent/sessions/${encodeURIComponent(createdId)}/attempts*`, route =>
      route.fulfill({
        json: {
          sessionId: createdId,
          items: [
            {
              attemptId: 'att-e2e-1',
              runId: 'run-e2e-1',
              stepIndex: 1,
              attemptIndex: 1,
              protocolMode: 'openai-responses',
              fallbackReason: 'primary_rate_limited',
              providerId: 'primary',
              modelId: 'mock-model',
              status: 'failed',
              promptTokens: 320,
              completionTokens: 48,
              cachedPromptTokens: 120,
              durationMs: 410,
              errorCode: 'upstream_timeout',
              safeErrorSummary: 'synthetic fallback trace summary',
              createdAt: new Date().toISOString(),
            },
          ],
        },
      })
    )
    await page.route('**/zba/v1/approvals**', async route => {
      const url = route.request().url()
      if (url.endsWith('/decide')) {
        approvedId = 'apr-hub-e2e-1'
        await route.fulfill({
          json: { ok: true, decision: 'approve', reasonCode: 'approved' },
        })
        return
      }
      await route.fulfill({
        json: approvedId
          ? []
          : [
              {
                id: 'apr-hub-e2e-1',
                toolId: 'shell',
                summary: '合成审批：核查运行脚本',
                sessionId: createdId,
                session: createdId,
                expiresAt: '2030-01-01T00:00:00+00:00',
                policyVersion: 1,
              },
            ],
      })
    })

    await page.getByTestId('agent-session-more').click()
    await page.getByTestId('wc-refresh').click()

    // G4 Inline Approval Strip above Composer Dock
    const strip = page.getByTestId('agent-approval-strip')
    await expect(strip).toBeVisible()
    await expect(strip).toContainText('合成审批：核查运行脚本')
    await page.getByTestId('agent-approval-approve-apr-hub-e2e-1').click()
    await expect.poll(() => approvedId).toBe('apr-hub-e2e-1')
    await expect(strip).toHaveCount(0)

    // 6. G4 4-tab Companion Dock (>=1440px) & G3 Attempts panel
    await page.getByTestId('agent-open-attempts').click()
    const drawer = page.getByTestId('agent-companion-dock')
    await expect(drawer).toBeVisible()
    await expect(page.getByTestId('inspector-attempts-panel')).toBeVisible()
    await expect(page.getByTestId('inspector-attempt-att-e2e-1')).toContainText('primary_rate_limited')
    await expect(page.getByTestId('inspector-attempt-att-e2e-1')).toContainText('synthetic fallback trace summary')

    await page.getByTestId('inspector-tab-subagents').click()
    await expect(page.getByTestId('wc-subagent-drawer')).toBeVisible()
    await page.getByTestId('inspector-tab-approvals').click()
    await expect(page.getByTestId('inspector-approvals-panel')).toBeVisible()
    await page.getByTestId('inspector-tab-hub').click()
    await expect(page.getByTestId('inspector-hub-panel')).toBeVisible()

    await page.getByTestId('inspector-goto-execution-nodes').click()
    await expect(page.getByTestId('execution-nodes-page')).toBeVisible()
    await expect.poll(() => new URL(page.url()).hash).toBe('#/settings/execution-nodes')

    // 7. G7 Hash back / forward preserves memory token without leaking token in URL
    await page.goBack()
    await expect.poll(() => new URL(page.url()).hash).toMatch(/^(#\/chat)?$/)
    await expect(page.getByTestId('agent-workspace-view')).toBeVisible()
    await expect(page.getByTestId('auth-gate')).toHaveCount(0)
    await expect(page.getByTestId('wc-console')).toBeVisible()

    await page.goForward()
    await expect.poll(() => new URL(page.url()).hash).toBe('#/settings/execution-nodes')
    await expect(page.getByTestId('execution-nodes-page')).toBeVisible()
    expect(page.url()).not.toContain(ADMIN_TOKEN)

    // 8. Lock wipes session and stays locked after reload
    await page.getByTestId('lock').click()
    await expect(page.getByTestId('auth-gate')).toBeVisible()
    await page.reload()
    await expect(page.getByTestId('auth-gate')).toBeVisible()
    expect(pageErrors).toEqual([])
  } finally {
    await page.unrouteAll({ behavior: 'wait' }).catch(() => undefined)
    try { await cleanupHubE2E(request) } catch {}
  }
})

test('ExecutionNodes: disabled guide, read-only inspection, one-time pairing wipe, API toggle, single kill & KillAll double-confirm', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1280, height: 840 })

  // 1. Real synthetic backend has execution nodes disabled -> clean guide without error
  await connectToApp(page, ADMIN_TOKEN)
  await goToSettingsSection(page, 'execution-nodes')
  await expect(page.getByTestId('execution-nodes-page')).toBeVisible()
  await expect(page.getByTestId('en-disabled-guide')).toBeVisible()
  await expect(page.getByTestId('en-error')).toHaveCount(0)

  // 2. Stateful mock for full online node lifecycle
  let nodes = [
    {
      nodeId: 'edge-synthetic-1',
      targetId: 'remote:edge-synthetic-1',
      connected: true,
      targetEpoch: 3,
      apiEnabled: true,
      os: 'linux',
      arch: 'x64',
      shell: 'bash',
      agentHome: '/home/agent',
      activeGrants: 2,
      connectedAt: '2026-12-05T10:00:00Z',
      lastActivity: '2026-12-05T10:05:00Z',
    },
    {
      nodeId: 'edge-synthetic-2',
      targetId: 'remote:edge-synthetic-2',
      connected: true,
      targetEpoch: 1,
      apiEnabled: false,
      os: 'windows',
      arch: 'x64',
      shell: 'pwsh',
      agentHome: 'C:\\Agent',
      activeGrants: 0,
      connectedAt: '2026-12-05T10:01:00Z',
      lastActivity: '2026-12-05T10:04:00Z',
    },
  ]
  const killedIds: string[] = []
  let killAllCalled = false

  await page.route('**/zba/v1/execution-nodes**', async route => {
    const req = route.request()
    const pathname = new URL(req.url()).pathname
    if (req.method() === 'GET' && pathname === '/zba/v1/execution-nodes') {
      await route.fulfill({
        json: { enabled: true, serverPinSha256: 'sha256-synthetic-server-pin-01', items: nodes },
      })
      return
    }
    if (req.method() === 'POST' && pathname === '/zba/v1/execution-nodes/pairings') {
      const body = req.postDataJSON() as { nodeId: string }
      await route.fulfill({
        json: {
          pairingId: 'pair-synthetic-1',
          nodeId: body.nodeId,
          pairingToken: 'synthetic-one-time-pair-token-xyz',
          serverPinSha256: 'sha256-synthetic-server-pin-01',
          expiresAt: new Date(Date.now() + 600_000).toISOString(),
        },
      })
      return
    }
    if (req.method() === 'PATCH' && pathname.startsWith('/zba/v1/execution-nodes/')) {
      const id = decodeURIComponent(pathname.split('/').pop()!)
      const patch = req.postDataJSON() as { apiEnabled?: boolean }
      nodes = nodes.map(n => (n.nodeId === id ? { ...n, apiEnabled: Boolean(patch.apiEnabled) } : n))
      const updated = nodes.find(n => n.nodeId === id)!
      await route.fulfill({ json: updated })
      return
    }
    if (req.method() === 'POST' && pathname === '/zba/v1/execution-nodes/kill-all') {
      killAllCalled = true
      const killedCount = nodes.length
      nodes = nodes.map(n => ({ ...n, connected: false, activeGrants: 0 }))
      await route.fulfill({ json: { ok: true, killedCount, revokedGrants: 2, nodeId: null } })
      return
    }
    if (req.method() === 'POST' && pathname.endsWith('/kill')) {
      const id = decodeURIComponent(pathname.split('/').slice(-2, -1)[0]!)
      killedIds.push(id)
      nodes = nodes.map(n => (n.nodeId === id ? { ...n, connected: false, activeGrants: 0 } : n))
      await route.fulfill({ json: { ok: true, killedCount: 1, revokedGrants: 2, nodeId: id } })
      return
    }
    await route.continue()
  })

  try {
    await page.getByTestId('header-refresh').click()
    await expect(page.getByTestId('en-node-list')).toBeVisible()
    await expect(page.getByTestId('en-node-edge-synthetic-1')).toBeVisible()
    await expect(page.getByTestId('en-node-edge-synthetic-2')).toBeVisible()
    await expect(page.getByTestId('en-unlock-admin')).toBeVisible()
    await expect(page.getByTestId('en-toggle-api-edge-synthetic-1')).toBeDisabled()
    await expect(page.getByTestId('en-kill-edge-synthetic-1')).toBeDisabled()
    await expect(page.getByTestId('en-pair-submit')).toBeDisabled()

    // Unlock admin mode
    await page.getByTestId('en-unlock-admin').click()
    await expect(page.getByTestId('global-admin-toggle')).toHaveAttribute('data-mode', 'admin')
    await expect(page.getByTestId('en-pair-node-id')).toBeVisible()

    // One-time pairing token modal + wipe on close
    await page.getByTestId('en-pair-node-id').fill('edge-synthetic-3')
    await page.getByTestId('en-pair-submit').click()
    await expect(page.getByTestId('en-pairing-modal')).toBeVisible()
    await expect(page.getByTestId('en-pairing-token')).toContainText('synthetic-one-time-pair-token-xyz')
    await expect(page.getByTestId('en-pairing-pin')).toContainText('sha256-synthetic-server-pin-01')
    await page.getByTestId('en-pairing-close').click()
    await expect(page.getByTestId('en-pairing-modal')).toHaveCount(0)
    await expect(page.getByTestId('en-pairing-token')).toHaveCount(0)

    // Toggle ApiEnabled
    const toggleApiBtn = page.getByTestId('en-toggle-api-edge-synthetic-1')
    await expect(toggleApiBtn).toContainText('停用')
    await toggleApiBtn.click()
    await expect(toggleApiBtn).toContainText('启用')

    // Single-node Kill inline confirm
    await page.getByTestId('en-kill-edge-synthetic-1').click()
    await expect(page.getByTestId('en-kill-confirm-edge-synthetic-1')).toBeVisible()
    await page.getByTestId('en-kill-confirm-edge-synthetic-1').click()
    await expect.poll(() => killedIds.includes('edge-synthetic-1')).toBe(true)

    // Global KillAll double-confirm modal
    await page.getByTestId('en-kill-all').click()
    await expect(page.getByTestId('en-kill-all-modal')).toBeVisible()
    await expect(page.getByTestId('en-kill-all-confirm')).toBeDisabled()
    await page.getByTestId('en-kill-all-ack').check()
    await expect(page.getByTestId('en-kill-all-confirm')).toBeEnabled()
    await page.getByTestId('en-kill-all-confirm').click()
    await expect.poll(() => killAllCalled).toBe(true)
    await expect(page.getByTestId('en-kill-all-modal')).toHaveCount(0)
    expect(pageErrors).toEqual([])
  } finally {
    await page.unrouteAll({ behavior: 'wait' }).catch(() => undefined)
  }
})

test('Wake endpoints: readonly gate never calls GET /wakes, admin create/rotate one-time Secret wipe & 320px reflow', async ({ page, request }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1280, height: 840 })
  await expect.poll(async () => {
    const res = await request.get('/zba/v1/health')
    if (!res.ok()) return false
    const body = (await res.json()) as { ready?: boolean }
    return body.ready === true
  }, { timeout: 15_000 }).toBe(true)
  await cleanupHubE2E(request)

  const wakeRequestsInReadonly: string[] = []
  let readOnlyPhase = true
  page.on('request', req => {
    const pathname = new URL(req.url()).pathname
    if (readOnlyPhase && pathname.startsWith('/zba/v1/wakes')) {
      wakeRequestsInReadonly.push(`${req.method()} ${pathname}`)
    }
  })

  try {
    // Prepare a real target session ahead of time via admin API
    const sessRes = await request.post('/zba/v1/agent/sessions', {
      headers: { ...adminHeaders, 'Idempotency-Key': `e2e-hub-wake-sess-${Date.now()}` },
      data: { title: 'E2E-HUB-WakeTarget', targetId: 'local.container' },
    })
    expect(sessRes.ok()).toBeTruthy()
    const createdSess = (await sessRes.json()) as { sessionId: string }

    await connectToApp(page, ADMIN_TOKEN)
    await goToSettingsSection(page, 'personal')
    await expect(page.getByTestId('workspace-page')).toBeVisible()
    await page.getByTestId('ap-tab-automation').click()
    await expect(page.getByTestId('wake-readonly-gate')).toBeVisible()
    expect(wakeRequestsInReadonly).toEqual([])

    // Unlock admin mode inside Wake section
    readOnlyPhase = false
    await page.getByTestId('wake-unlock-admin').click()
    await expect(page.getByTestId('global-admin-toggle')).toHaveAttribute('data-mode', 'admin')
    await expect(page.getByTestId('wake-create-form')).toBeVisible()

    // Bind to created real session & create Wake endpoint
    const select = page.getByTestId('wake-target-session')
    if (await select.count()) {
      await select.selectOption(createdSess.sessionId)
    } else {
      await page.getByTestId('wake-target-session-input').fill(createdSess.sessionId)
    }
    await page.getByTestId('wake-display-name').fill('E2E-HUB-WakeEndpoint')
    await page.getByTestId('wake-auth-mode').selectOption('bearer')
    await page.getByTestId('wake-create-submit').click()

    // One-time secret modal appears & wipes immediately on close
    await expect(page.getByTestId('wake-secret-modal')).toBeVisible()
    const initialSecret = (await page.getByTestId('wake-secret-value').textContent())?.trim() ?? ''
    expect(initialSecret.length).toBeGreaterThan(8)
    await page.getByTestId('wake-secret-close').click()
    await expect(page.getByTestId('wake-secret-modal')).toHaveCount(0)
    await expect(page.getByTestId('wake-secret-value')).toHaveCount(0)

    const wakeRow = page.locator('[data-testid^="wake-item-"]', { hasText: 'E2E-HUB-WakeEndpoint' }).first()
    await expect(wakeRow).toBeVisible()
    const endpointId = ((await wakeRow.getAttribute('data-testid')) ?? '').replace('wake-item-', '')

    // Rotate secret & wipe on close
    await page.getByTestId(`wake-rotate-${endpointId}`).click()
    await page.getByTestId(`wake-rotate-confirm-${endpointId}`).click()
    await expect(page.getByTestId('wake-secret-modal')).toBeVisible()
    const rotatedSecret = (await page.getByTestId('wake-secret-value').textContent())?.trim() ?? ''
    expect(rotatedSecret.length).toBeGreaterThan(8)
    expect(rotatedSecret).not.toBe(initialSecret)
    await page.getByTestId('wake-secret-close').click()
    await expect(page.getByTestId('wake-secret-value')).toHaveCount(0)

    // Delete Wake endpoint cleanly
    await page.getByTestId(`wake-delete-${endpointId}`).click()
    await page.getByTestId(`wake-delete-confirm-${endpointId}`).click()
    await expect(wakeRow).toHaveCount(0)

    // Verify 320x700 narrow reflow in SettingsHub personal (optgroup + Wake) & Agent drawer
    await page.setViewportSize({ width: 320, height: 700 })
    await expect(page.getByTestId('settings-mobile-select')).toBeVisible()
    const personalOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
    expect(personalOverflow).toBeLessThanOrEqual(1)

    await page.getByTestId('settings-back-to-agent-mobile').click()
    await expect(page.getByTestId('agent-workspace-view')).toBeVisible()
    await page.getByTestId('agent-mobile-drawer-toggle').click()
    await expect(page.getByTestId('agent-thread-sidebar')).toHaveClass(/is-mobile-open/)
    await page.getByTestId('agent-mobile-drawer-close').click()
    const chatOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
    expect(chatOverflow).toBeLessThanOrEqual(1)
    expect(pageErrors).toEqual([])
  } finally {
    try { await cleanupHubE2E(request) } catch {}
  }
})
