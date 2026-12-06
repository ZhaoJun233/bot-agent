import { expect, type Page } from '@playwright/test'

export const READ_TOKEN = 'synthetic-web-read-token'
export const ADMIN_TOKEN = 'synthetic-web-admin-token'

export type SettingsSection =
  | 'overview'
  | 'platforms'
  | 'providers'
  | 'execution-nodes'
  | 'plugins'
  | 'configuration'
  | 'personal'
  | 'tasks'
  | 'traces'
  | 'logs'

async function waitForConnectedShell(page: Page): Promise<void> {
  await expect(page.getByTestId('auth-gate')).toHaveCount(0, { timeout: 15_000 })
  await expect
    .poll(
      async () =>
        (await page.getByTestId('agent-workspace-view').isVisible())
        || (await page.getByTestId('settings-hub').isVisible()),
      { timeout: 15_000 }
    )
    .toBe(true)
}

/**
 * 在 AuthGate 提交令牌并等待已连接视图（AgentWorkspaceView 或刷新保留的 SettingsHub）就绪。
 */
export async function submitToken(page: Page, token = ADMIN_TOKEN): Promise<void> {
  await page.getByTestId('token-input').fill(token)
  await page.getByTestId('connect-button').click()
  await waitForConnectedShell(page)
}

/**
 * 访问入口 URL，必要时认证连接并进入已连接页面（默认 AgentWorkspaceView，或刷新保留的 SettingsHub）。
 */
export async function connectToApp(
  page: Page,
  token = ADMIN_TOKEN,
  url = '/'
): Promise<void> {
  await page.goto(url)
  const tokenInput = page.getByTestId('token-input')
  if (await tokenInput.isVisible()) {
    await tokenInput.fill(token)
    await page.getByTestId('connect-button').click()
  }
  await waitForConnectedShell(page)
}

/**
 * 从 Agent 会话主舞台进入独立设置中心（桌面侧栏按钮 / 只读直达链 / 窄屏滑出抽屉自适应）。
 */
export async function openSettingsHub(page: Page): Promise<void> {
  const hub = page.getByTestId('settings-hub')
  if (await hub.isVisible()) return

  const directSidebarBtn = page.getByTestId('open-settings-hub')
  const isMobile = await page.getByTestId('agent-mobile-drawer-toggle').isVisible()
  if (!isMobile) {
    await directSidebarBtn.click()
  } else {
    const readonlyLink = page.getByTestId('agent-readonly-settings-link')
    if (await readonlyLink.isVisible()) {
      await readonlyLink.click()
    } else {
      const sidebar = page.getByTestId('agent-thread-sidebar')
      const isDrawerOpen = await sidebar.evaluate((el) => el.classList.contains('is-mobile-open'))
      if (!isDrawerOpen) {
        await page.getByTestId('agent-mobile-drawer-toggle').click()
      }
      await expect(directSidebarBtn).toBeVisible()
      await directSidebarBtn.click()
    }
  }

  await expect(hub).toBeVisible({ timeout: 15_000 })
}

/**
 * 在设置中心内切换到指定子页（桌面点击侧栏 nav-*，窄屏使用单行分组下拉选择器）。
 */
export async function goToSettingsSection(
  page: Page,
  section: SettingsSection
): Promise<void> {
  await openSettingsHub(page)
  const navBtn = page.getByTestId(`nav-${section}`)
  if (await navBtn.isVisible()) {
    await navBtn.click()
    return
  }

  const mobileSelect = page.getByTestId('settings-mobile-select')
  await expect(mobileSelect).toBeVisible()
  await mobileSelect.selectOption(section)
}

/**
 * 连接到控制台并直达设置中心（默认 overview）。
 */
export async function connectToOverview(
  page: Page,
  token = ADMIN_TOKEN,
  url = '/'
): Promise<void> {
  await connectToApp(page, token, url)
  await goToSettingsSection(page, 'overview')
  await expect(page.getByTestId('overview')).toBeVisible({ timeout: 15_000 })
}

/**
 * 从设置中心返回 Agent 会话主舞台（#/chat）。
 */
export async function backToAgentWorkspace(page: Page): Promise<void> {
  const workspace = page.getByTestId('agent-workspace-view')
  if (await workspace.isVisible()) return

  const desktopBack = page.getByTestId('settings-back-to-agent')
  if (await desktopBack.isVisible()) {
    await desktopBack.click()
  } else {
    await page.getByTestId('settings-back-to-agent-mobile').click()
  }

  await expect(workspace).toBeVisible({ timeout: 15_000 })
}
