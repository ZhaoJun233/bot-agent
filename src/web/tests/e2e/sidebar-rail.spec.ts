import { expect, test } from '@playwright/test'
import { connectToApp, READ_TOKEN } from './_helpers/navigation'

// 宽屏侧栏可收起成图标栏：文字仍留在可访问树里，偏好跨刷新保留；窄屏转为滑出抽屉并隐藏折叠按钮。
test('sidebar collapses to an icon rail and remembers the choice', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 })
  await connectToApp(page, READ_TOKEN)

  const toggle = page.getByTestId('sidebar-rail-toggle')
  await expect(toggle).toHaveAttribute('aria-expanded', 'true')
  await expect(toggle).toHaveAccessibleName('收起侧栏')
  const sidebar = page.getByTestId('agent-thread-sidebar')
  const wide = (await sidebar.boundingBox())!.width

  await toggle.click()
  await expect(toggle).toHaveAttribute('aria-expanded', 'false')
  await expect(toggle).toHaveAccessibleName('展开侧栏')
  await expect.poll(async () => (await sidebar.boundingBox())!.width).toBeLessThan(wide)
  await expect(page.locator('.agw-brand-name')).toBeHidden()
  // 收起后设置入口的无障碍名称与提示不变，可以照常按名字找到并切入设置中心。
  const settingsBtn = page.getByRole('button', { name: '设置中心', exact: true })
  await expect(settingsBtn).toHaveAccessibleName('设置中心')
  await expect(settingsBtn).toHaveAttribute('title', /.+/)
  const mainStage = (await page.locator('.agw-main-stage').boundingBox())!
  expect(mainStage.x).toBeLessThanOrEqual(64)

  await settingsBtn.click()
  await expect(page.getByTestId('settings-hub')).toBeVisible()
  await page.getByTestId('settings-back-to-agent').click()
  await expect(page.getByTestId('agent-workspace-view')).toBeVisible()

  expect(await page.evaluate(() => localStorage.getItem('botagent.sidebar.rail'))).toBe('1')
  // Real reload: reconnect because the session token is intentionally memory-only.
  await page.reload()
  await connectToApp(page, READ_TOKEN)
  await expect(toggle).toHaveAttribute('aria-expanded', 'false')
  await expect(toggle).toHaveAccessibleName('展开侧栏')
  await expect.poll(async () => (await sidebar.boundingBox())!.width).toBeLessThan(wide)
  await expect(page.locator('.agw-brand-name')).toBeHidden()
  await expect(page.getByRole('button', { name: '设置中心', exact: true })).toHaveAccessibleName('设置中心')
  expect(await page.evaluate(() => localStorage.getItem('botagent.sidebar.rail'))).toBe('1')

  await toggle.click()
  await expect(toggle).toHaveAttribute('aria-expanded', 'true')
  expect(await page.evaluate(() => localStorage.getItem('botagent.sidebar.rail'))).toBe('0')
  await page.reload()
  await connectToApp(page, READ_TOKEN)
  await expect(toggle).toHaveAttribute('aria-expanded', 'true')
  await expect(toggle).toHaveAccessibleName('收起侧栏')
  await expect.poll(async () => (await sidebar.boundingBox())!.width).toBe(wide)
  await expect(page.locator('.agw-brand-name')).toBeVisible()
  expect(await page.evaluate(() => localStorage.getItem('botagent.sidebar.rail'))).toBe('0')
})

test('rail toggle is hidden on narrow layouts and thread drawer slides out cleanly', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 800 })
  await page.addInitScript(() => localStorage.setItem('botagent.sidebar.rail', '1'))
  await connectToApp(page, READ_TOKEN)

  await expect(page.getByTestId('sidebar-rail-toggle')).toBeHidden()
  expect(await page.evaluate(() => localStorage.getItem('botagent.sidebar.rail'))).toBe('1')

  const drawerToggle = page.getByTestId('agent-mobile-drawer-toggle')
  await expect(drawerToggle).toBeVisible()
  await drawerToggle.click()
  const sidebar = page.getByTestId('agent-thread-sidebar')
  await expect(sidebar).toHaveClass(/is-mobile-open/)
  await expect(page.locator('.agw-brand-name')).toBeVisible()
  await expect(page.getByRole('button', { name: '设置中心', exact: true })).toBeVisible()

  await page.getByTestId('agent-mobile-drawer-close').click()
  await expect(sidebar).not.toHaveClass(/is-mobile-open/)
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
})
