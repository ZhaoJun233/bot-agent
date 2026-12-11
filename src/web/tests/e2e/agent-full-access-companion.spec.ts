import { expect, test, type APIRequestContext } from '@playwright/test'
import { ADMIN_TOKEN, backToAgentWorkspace, connectToApp, goToSettingsSection } from './_helpers/navigation'

const adminHeaders = { Authorization: 'Bearer ' + ADMIN_TOKEN }

async function cleanupFullAccessE2E(request: APIRequestContext): Promise<void> {
  const res = await request.get('/zba/v1/agent/sessions?includeArchived=false&limit=100', { headers: adminHeaders })
  if (!res.ok()) return
  const page = (await res.json()) as { items: Array<{ sessionId: string; title: string; status: string }> }
  for (const s of page.items) {
    if (s.title.startsWith('E2E-FA-') && s.status !== 'archived') {
      await request.post(`/zba/v1/agent/sessions/${encodeURIComponent(s.sessionId)}/archive`, {
        headers: { ...adminHeaders, 'Idempotency-Key': `e2e-fa-clean-${s.sessionId}-${Date.now()}` },
      })
    }
  }
}

test('Phase 3: >=1440px companion dock, resizers, inline full-access without banner & Q2 pending approval retention', async ({ page, request }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1520, height: 900 })
  await cleanupFullAccessE2E(request)

  try {
    await connectToApp(page, ADMIN_TOKEN)
    await page.getByTestId('agent-unlock-admin').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()

    // 1. >= 1440px docks companion panel by default; left & right resizers adjust width and dblclick resets
    const companionDock = page.getByTestId('agent-companion-dock')
    await expect(companionDock).toBeVisible()
    const leftResizer = page.getByTestId('agent-left-resizer')
    const rightResizer = page.getByTestId('agent-right-resizer')
    await expect(leftResizer).toBeVisible()
    await expect(rightResizer).toBeVisible()

    const initialDockWidth = (await companionDock.boundingBox())!.width
    await rightResizer.focus()
    await page.keyboard.press('Shift+ArrowLeft')
    await expect.poll(async () => (await companionDock.boundingBox())!.width).toBeGreaterThan(initialDockWidth)
    await rightResizer.dblclick()
    await expect.poll(async () => (await companionDock.boundingBox())!.width).toBe(initialDockWidth)

    const dockedReadingWidth = (await page.locator('.agw-reading-col').boundingBox())!.width
    await page.getByTestId('agent-companion-collapse').click()
    await expect(companionDock).toHaveCount(0)
    await expect(page.locator('.agw-reading-col')).toHaveClass(/is-expanded-reading/)
    await expect.poll(async () => (await page.locator('.agw-reading-col').boundingBox())!.width)
      .toBeGreaterThan(dockedReadingWidth)

    // 2. Resizing to 1180px (1180-1439px) keeps companion collapsed by default and supports manual dock + zero overflow; 1080px (< 1180px) uses overlay drawer + Escape close
    await page.setViewportSize({ width: 1180, height: 820 })
    await expect(companionDock).toHaveCount(0)
    await page.getByTestId('agent-companion-toggle').click()
    await expect(companionDock).toBeVisible()
    await expect(page.getByTestId('agent-right-resizer')).toBeVisible()
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(1)
    await page.getByTestId('agent-companion-collapse').click()
    await expect(companionDock).toHaveCount(0)

    await page.setViewportSize({ width: 1080, height: 840 })
    await expect(companionDock).toHaveCount(0)
    await page.getByTestId('agent-open-hub-status').click()
    await expect(page.getByTestId('agent-inspector-drawer')).toBeVisible()
    await page.keyboard.press('Escape')
    await expect(page.getByTestId('agent-inspector-drawer')).toHaveCount(0)

    // 3. Create session at 1440px, verify desktop draft dock height <= 160px, then switch to full_access & reload to verify SQLite persistence
    await page.setViewportSize({ width: 1440, height: 900 })
    await page.getByTestId('agent-new-session').click()
    const draftDockBox = (await page.locator('.agw-dock-wrap').boundingBox())!
    expect(draftDockBox.height).toBeLessThanOrEqual(160)

    await page.getByTestId('wc-new-title').fill('E2E-FA-免审批验证')
    await page.getByTestId('wc-create-session').click()
    const createdRow = page.locator('[data-testid="agent-active-threads"] [data-testid^="agent-thread-item-"]', {
      hasText: 'E2E-FA-免审批验证',
    }).first()
    await expect(createdRow).toBeVisible()
    const createdId = ((await createdRow.getAttribute('data-testid')) ?? '').replace('agent-thread-item-', '')

    // #/chat never mounts SignalLineTrack
    await expect(page.getByTestId('agent-signal-line')).toHaveCount(0)

    // Click composer switch -> confirm modal -> PATCH persists -> ZERO top banner; converges on mode switch, sidebar badge & hub tab
    await page.getByTestId('agent-approval-mode-switch').click()
    await expect(page.getByTestId('agent-full-access-confirm')).toBeVisible()
    await page.getByTestId('agent-full-access-submit').click()
    await expect(page.getByTestId('agent-full-access-banner')).toHaveCount(0)
    await expect(page.getByTestId('agent-approval-mode-switch')).toHaveAttribute('data-approval-mode', 'full_access')
    await expect(createdRow.getByTestId('agent-thread-bypass-badge')).toHaveText('免审批')
    await page.getByTestId('inspector-tab-hub').click()
    await expect(page.getByTestId('inspector-hub-panel')).toContainText('完全权限 · 免审批')

    // Reload browser & reconnect -> real backend returns full_access from SQLite
    await page.reload()
    await connectToApp(page, ADMIN_TOKEN)
    await page.getByTestId('agent-unlock-admin').click()
    await page.getByTestId(`agent-thread-item-${createdId}`).locator('.agw-thread-main').click()
    await expect(page.getByTestId('agent-full-access-banner')).toHaveCount(0)
    await expect(page.getByTestId('agent-approval-mode-switch')).toHaveAttribute('data-approval-mode', 'full_access')

    // One-click instant revert back to controlled without modal
    await page.getByTestId('agent-approval-mode-switch').click()
    await expect(page.getByTestId('agent-full-access-confirm')).toHaveCount(0)
    await expect(page.getByTestId('agent-approval-mode-switch')).toHaveAttribute('data-approval-mode', 'tool_level')

    // 4. Q2 in-flight pending approval stays visible when toggling to full_access, and desktop rich dock height <= 220px
    let approved = false
    await page.route('**/zba/v1/approvals**', async (route) => {
      if (route.request().url().endsWith('/decide')) {
        approved = true
        await route.fulfill({ json: { ok: true, decision: 'approve', reasonCode: 'approved' } })
        return
      }
      await route.fulfill({
        json: approved
          ? []
          : [
              {
                id: 'apr-e2e-fa-1',
                toolId: 'shell',
                summary: '在途受控审批：验证切入免审批时仍保留最后确认',
                sessionId: createdId,
                session: createdId,
                expiresAt: '2030-01-01T00:00:00Z',
                policyVersion: 1,
              },
            ],
      })
    })
    await page.getByTestId('agent-session-more').click()
    await page.getByTestId('wc-refresh').click()
    await expect(page.getByTestId('agent-approval-strip')).toBeVisible()

    const richDockBox = (await page.locator('.agw-dock-wrap').boundingBox())!
    expect(richDockBox.height).toBeLessThanOrEqual(220)

    await page.getByTestId('agent-approval-mode-switch').click()
    await page.getByTestId('agent-full-access-submit').click()
    await expect(page.getByTestId('agent-approval-strip')).toBeVisible()
    await expect(page.getByTestId('agent-approval-full-access-note')).toBeVisible()

    // Approving clears strip without mounting a full-access banner
    await page.getByTestId('agent-approval-approve-apr-e2e-fa-1').click()
    await expect(page.getByTestId('agent-approval-strip')).toHaveCount(0)
    await expect(page.getByTestId('agent-full-access-banner')).toHaveCount(0)
    await expect(page.getByTestId('agent-approval-mode-switch')).toHaveAttribute('data-approval-mode', 'full_access')

    // 5. Mobile 390x844 & 320x700 checks (single-line header <=48px, no overflow, dock <=44dvh)
    for (const vp of [{ width: 390, height: 844 }, { width: 320, height: 700 }]) {
      await page.setViewportSize(vp)
      const headerBox = (await page.getByTestId('agent-session-header').boundingBox())!
      expect(headerBox.height).toBeLessThanOrEqual(48)
      const dockBox = (await page.locator('.agw-dock-wrap').boundingBox())!
      expect(dockBox.height).toBeLessThanOrEqual(Math.ceil(vp.height * 0.44) + 2)
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
      expect(overflow).toBeLessThanOrEqual(1)
    }

    expect(pageErrors).toEqual([])
  } finally {
    await page.unrouteAll({ behavior: 'wait' }).catch(() => undefined)
    try { await cleanupFullAccessE2E(request) } catch {}
  }
})

test('Phase 4 (Q6): SystemConfiguration default approval policy stays fail-closed in readonly and propagates to AgentDraftBar', async ({ page, request }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1440, height: 900 })

  const readonlyAgentSessionCalls: string[] = []
  let readonlyPhase = true
  page.on('request', req => {
    const pathname = new URL(req.url()).pathname
    if (readonlyPhase && pathname.startsWith('/zba/v1/agent/sessions')) {
      readonlyAgentSessionCalls.push(`${req.method()} ${pathname}`)
    }
  })

  try {
    await connectToApp(page, ADMIN_TOKEN)
    await goToSettingsSection(page, 'configuration')
    await expect(page.getByTestId('system-configuration')).toBeVisible()
    await page.getByTestId('sysconfig-tab-agent').click()
    await expect(page.getByTestId('workspace-approval-default-card')).toBeVisible()
    await expect(page.getByTestId('wad-readonly')).toBeVisible()
    expect(readonlyAgentSessionCalls).toEqual([])

    readonlyPhase = false
    await page.getByTestId('wad-enable-admin').click()
    await expect(page.getByTestId('wad-option-full-access')).toBeVisible()

    // Switch default to full_access with required confirmation checkbox
    await page.getByTestId('wad-option-full-access').click()
    await expect(page.getByTestId('wad-save')).toBeDisabled()
    await page.getByTestId('wad-full-access-ack').check()
    await expect(page.getByTestId('wad-save')).toBeEnabled()

    const [patchRes] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith('/zba/v1/agent/sessions/default-approval-mode') && r.request().method() === 'PATCH'),
      page.getByTestId('wad-save').click(),
    ])
    expect(patchRes.status()).toBe(200)
    await expect(page.getByTestId('wad-notice')).toBeVisible()

    // Returning to Agent workspace reflects default full_access in DraftBar
    await backToAgentWorkspace(page)
    await page.getByTestId('agent-new-session').click()
    await expect(page.getByTestId('agent-draft-approval-mode')).toHaveValue('full_access')

    // Restore factory default tool_level cleanly via settings UI
    await goToSettingsSection(page, 'configuration')
    await page.getByTestId('sysconfig-tab-agent').click()
    await page.getByTestId('wad-option-tool-level').click()
    const [restoreRes] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith('/zba/v1/agent/sessions/default-approval-mode') && r.request().method() === 'PATCH'),
      page.getByTestId('wad-save').click(),
    ])
    expect(restoreRes.status()).toBe(200)
    await expect(page.getByTestId('wad-status-badge')).toContainText('审批受控')

    expect(pageErrors).toEqual([])
  } finally {
    await request.patch('/zba/v1/agent/sessions/default-approval-mode', {
      headers: { ...adminHeaders, 'Idempotency-Key': `e2e-q6-restore-${Date.now()}` },
      data: { approvalMode: 'tool_level' },
    }).catch(() => undefined)
  }
})
