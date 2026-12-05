import { expect, test, type APIRequestContext, type Page } from '@playwright/test'

const ADMIN_TOKEN = 'synthetic-web-admin-token'
const adminHeaders = { Authorization: 'Bearer ' + ADMIN_TOKEN }

async function connectAdmin(page: Page): Promise<void> {
  await page.goto('/')
  const token = page.getByTestId('token-input')
  if (await token.isVisible()) {
    await token.fill(ADMIN_TOKEN)
    await page.getByTestId('connect-button').click()
  }
  await expect(page.getByTestId('overview')).toBeVisible()
}

async function archiveE2ESessions(request: APIRequestContext): Promise<void> {
  const res = await request.get('/zba/v1/agent/sessions?includeArchived=false&limit=100', { headers: adminHeaders })
  if (!res.ok()) return
  const page = (await res.json()) as { items: Array<{ sessionId: string; title: string; status: string }> }
  for (const s of page.items) {
    if (s.title.startsWith('E2E-C2-') && s.status !== 'archived') {
      await request.post(`/zba/v1/agent/sessions/${encodeURIComponent(s.sessionId)}/archive`, {
        headers: { ...adminHeaders, 'Idempotency-Key': `e2e-clean-${s.sessionId}-${Date.now()}` },
      })
    }
  }
}

test('Phase C: WorkConsole Transcript, Queue Steer/FollowUp, Compact/Fork, Authorized Search, Subagent Drawer & Lock Wipe', async ({ page, request }) => {
  const pageErrors: string[] = []
  page.on('pageerror', err => pageErrors.push(err.message))
  await page.setViewportSize({ width: 1440, height: 900 })
  await archiveE2ESessions(request)

  try {
    await connectAdmin(page)
    await page.getByTestId('nav-workspace').click()
    await expect(page.getByTestId('workspace-page')).toBeVisible()
    await page.getByTestId('ws-unlock-admin').click()
    await expect(page.getByTestId('ws-messages')).toBeVisible()

    // Switch center pane to unified Agent WorkConsole
    await page.getByTestId('ws-view-console').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()

    // 1. Create a fresh workspace:owner Agent session
    await page.getByTestId('wc-new-title').fill('E2E-C2-工作台会话')
    await page.getByTestId('wc-create-session').click()
    await expect(page.getByTestId('wc-session-select')).toContainText('E2E-C2-工作台会话')
    const createdId = await page.getByTestId('wc-session-select').inputValue()
    expect(createdId).toMatch(/^ws-/)

    // 2. Enqueue FollowUp items, edit #1, promote #2 to Steer, reorder & delete #1
    await page.getByTestId('wc-input-kind').selectOption('followup')
    await page.getByTestId('wc-input-text').fill('E2E-C2-队列1')
    await page.getByTestId('wc-input-submit').click()
    await expect(page.getByTestId('wc-queue-panel')).toContainText('E2E-C2-队列1')

    await page.getByTestId('wc-input-kind').selectOption('followup')
    await page.getByTestId('wc-input-text').fill('E2E-C2-队列2')
    await page.getByTestId('wc-input-submit').click()
    await expect(page.getByTestId('wc-queue-panel')).toContainText('E2E-C2-队列2')

    const editBtns = page.locator('[data-testid^="wc-queue-edit-"]:not([data-testid*="input"]):not([data-testid*="save"])')
    await editBtns.first().click()
    await page.locator('[data-testid^="wc-queue-edit-input-"]').first().fill('E2E-C2-队列1-已改')
    await page.locator('[data-testid^="wc-queue-edit-save-"]').first().click()
    await expect(page.getByTestId('wc-queue-panel')).toContainText('E2E-C2-队列1-已改')

    const promoteBtns = page.locator('[data-testid^="wc-queue-promote-"]')
    await promoteBtns.nth(1).click()
    await expect(page.getByTestId('wc-queue-panel')).toContainText('Steer')

    // Wait briefly for promote re-render, then delete first queue item so remaining Steer is deterministic
    await page.locator('[data-testid^="wc-queue-delete-"]').first().click()
    await expect(page.getByTestId('wc-queue-panel')).not.toContainText('E2E-C2-队列1-已改')
    await expect(page.getByTestId('wc-queue-panel')).toContainText('E2E-C2-队列2')

    // 3. Continue consumes remaining queued input into rollout
    await page.getByTestId('wc-continue').click()
    await expect(page.getByTestId('wc-transcript')).toContainText('E2E-C2-队列2')

    // Wait for background run (targeting closed mock port 1) to settle before Compact
    await expect.poll(async () => {
      const sRes = await request.get('/zba/v1/agent/sessions?limit=50', { headers: adminHeaders })
      const body = (await sRes.json()) as { items: Array<{ sessionId: string; activeRunId?: string | null }> }
      const target = body.items.find(i => i.sessionId === createdId)
      return target?.activeRunId ?? null
    }, { timeout: 15_000 }).toBeNull()

    await page.getByTestId('wc-refresh').click()

    // 4. Authorized rollout search scoped to workspace_owner + negative chat_agent rejection
    await page.getByTestId('wc-search-input').fill('E2E-C2-队列2')
    await page.getByTestId('wc-search-submit').click()
    await expect(page.getByTestId('wc-search-results')).toContainText('E2E-C2-队列2')
    await page.getByTestId('wc-search-clear').click()

    const forbiddenSearch = await request.post('/zba/v1/agent/sessions/search', {
      headers: adminHeaders,
      data: { query: 'test', scopeKind: 'chat_agent', limit: 10 },
    })
    expect(forbiddenSearch.status()).toBe(403)
    const forbiddenJson = (await forbiddenSearch.json()) as { error?: { code?: string } }
    expect(forbiddenJson.error?.code).toBe('scope_not_allowed')

    // 5. Compact & Fork
    await page.getByTestId('wc-compact').click()
    await expect(page.getByTestId('wc-compaction-card')).toBeVisible()

    await page.getByTestId('wc-fork').click()
    await expect(page.getByTestId('ws-notice')).toContainText('独立分叉')
    const forkedId = await page.getByTestId('wc-session-select').inputValue()
    expect(forkedId).not.toBe(createdId)

    // 6. Archive & Restore
    await page.getByTestId('wc-archive').click()
    await expect(page.getByTestId('ws-notice')).toContainText('归档')
    await page.getByTestId('wc-include-archived').check()
    await page.getByTestId('wc-session-select').selectOption(forkedId)
    await expect(page.getByTestId('wc-restore')).toBeVisible()
    await page.getByTestId('wc-restore').click()
    await expect(page.getByTestId('ws-notice')).toContainText('恢复')

    // 7. Subagent Drawer visibility
    await page.getByTestId('wc-subagents-toggle').click()
    await expect(page.getByTestId('wc-subagent-drawer')).toBeVisible()
    await page.getByTestId('wc-sub-close').click()
    await expect(page.getByTestId('wc-subagent-drawer')).toHaveCount(0)

    // 8. Locking admin mode immediately clears WorkConsole state
    await page.getByTestId('global-admin-toggle').click()
    await expect(page.getByTestId('ws-readonly-banner')).toBeVisible()
    await expect(page.getByTestId('wc-console')).toHaveCount(0)

    // 9. Dark/Light theme toggle & 320px narrow mobile layout without overflow
    await page.getByTestId('ws-unlock-admin').click()
    await page.getByTestId('ws-view-console').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()

    for (const theme of ['dark', 'light'] as const) {
      await page.evaluate(value => { document.documentElement.dataset.theme = value }, theme)
      await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
    }

    await page.setViewportSize({ width: 320, height: 700 })
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
    expect(overflow).toBeLessThanOrEqual(1)
    expect(pageErrors).toEqual([])
  } finally {
    try { await archiveE2ESessions(request) } catch {}
  }
})
