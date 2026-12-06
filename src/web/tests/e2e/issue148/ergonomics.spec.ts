import { expect, test, type Page } from '@playwright/test'
import { connectToApp, connectToOverview, goToSettingsSection, READ_TOKEN, type SettingsSection } from '../_helpers/navigation'

async function noPageOverflow(page: Page): Promise<void> {
  const dimensions = await page.evaluate(() => ({ client: document.documentElement.clientWidth, scroll: document.documentElement.scrollWidth }))
  expect(dimensions.scroll).toBeLessThanOrEqual(dimensions.client + 1)
}

const pages: ReadonlyArray<[SettingsSection, string]> = [
  ['overview', 'overview'],
  ['platforms', 'platforms-page'],
  ['providers', 'providers-page'],
  ['execution-nodes', 'execution-nodes-page'],
  ['plugins', 'plugins-page'],
  ['configuration', 'system-configuration'],
  ['personal', 'workspace-page'],
  ['tasks', 'tasks'],
  ['traces', 'traces'],
  ['logs', 'runtime-logs-page']
]

for (const theme of ['light', 'dark']) {
  test(`issue148 ${theme}: agent workspace and ten settings pages reflow at 320px with doubled root-font proxy`, async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 800 })
    await connectToApp(page, READ_TOKEN)
    await page.evaluate((value) => { document.documentElement.dataset.theme = value }, theme)
    await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
    await noPageOverflow(page)

    await page.evaluate(() => { document.documentElement.style.fontSize = '' })
    await goToSettingsSection(page, 'overview')
    await expect(page.getByTestId('overview')).toBeVisible()

    const select = page.getByTestId('settings-mobile-select')
    const original = await select.evaluate(el => parseFloat(getComputedStyle(el).fontSize))
    await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
    const enlarged = await select.evaluate(el => parseFloat(getComputedStyle(el).fontSize))
    expect(enlarged / original).toBeGreaterThanOrEqual(1.99)

    for (const [section, view] of pages) {
      await goToSettingsSection(page, section)
      await expect(page.getByTestId(view)).toBeVisible()
      await noPageOverflow(page)
      const target = await select.boundingBox()
      expect(target?.height).toBeGreaterThanOrEqual(44)
      expect(target?.width).toBeGreaterThanOrEqual(44)
      const backBtn = await page.getByTestId('settings-back-to-agent-mobile').boundingBox()
      expect(backBtn?.height).toBeGreaterThanOrEqual(44)
    }
  })
}

test('issue148 auth at 320px and 200% root-font proxy remains usable', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 800 }); await page.goto('/')
  await page.evaluate(() => { document.documentElement.style.fontSize = '200%' })
  await expect(page.getByTestId('token-input')).toBeVisible()
  await expect(page.getByTestId('connect-button')).toBeVisible()
  await noPageOverflow(page)
})

test('issue148 reduced motion disables looping brand and busy animation', async ({ page }) => {
  await page.emulateMedia({ reducedMotion: 'reduce' }); await connectToOverview(page, READ_TOKEN)
  const motion = await page.evaluate(() => Array.from(document.querySelectorAll('.status-dot, .spinner')).map(el => getComputedStyle(el).animationName))
  expect(motion.every(name => name === 'none')).toBe(true)
})
