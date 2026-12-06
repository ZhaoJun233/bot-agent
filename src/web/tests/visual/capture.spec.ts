import { expect, test, type Page } from '@playwright/test'
import fs from 'node:fs'
import path from 'node:path'
import { ADMIN_TOKEN, connectToApp, goToSettingsSection, openSettingsHub } from '../e2e/_helpers/navigation'

// S5 视觉采集：只截图，不断言外观。合成宿主、合成令牌；输出目录由 VISUAL_OUT 指定。
const OUT = process.env.VISUAL_OUT ?? path.resolve('test-results/visual')
const VIEWPORTS = [
  { name: 'desktop', width: 1440, height: 900 },
  { name: 'mobile', width: 390, height: 844 }
]

async function shot(page: Page, name: string, fullPage = true): Promise<void> {
  fs.mkdirSync(OUT, { recursive: true })
  await page.waitForTimeout(400)
  await page.screenshot({ path: path.join(OUT, name + '.png'), fullPage })
}

for (const vp of VIEWPORTS) {
  test('capture ' + vp.name, async ({ page }) => {
    await page.setViewportSize({ width: vp.width, height: vp.height })
    await page.goto('/')
    await expect(page.getByTestId('auth-gate')).toBeVisible()
    await shot(page, vp.name + '-01-auth')

    await connectToApp(page, ADMIN_TOKEN)
    await expect(page.getByTestId('agent-readonly-gate')).toBeVisible()
    await shot(page, vp.name + '-01a-agent-readonly', false)
    await page.getByTestId('agent-unlock-admin').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()
    await shot(page, vp.name + '-01b-agent-chat', false)

    await openSettingsHub(page)
    await expect(page.getByTestId('overview')).toBeVisible()
    await expect(page.getByTestId('global-admin-toggle')).toHaveAttribute('data-mode', 'admin')
    await shot(page, vp.name + '-02-overview')

    for (const [section, label] of [
      ['providers', '03-providers'],
      ['platforms', '04-platforms'],
      ['execution-nodes', '04b-execution-nodes'],
      ['plugins', '05-plugins'],
      ['configuration', '06-configuration'],
      ['personal', '06b-personal'],
      ['tasks', '07-tasks'],
      ['traces', '08-traces'],
      ['logs', '09-logs']
    ] as const) {
      await goToSettingsSection(page, section)
      await page.waitForLoadState('networkidle')
      await shot(page, vp.name + '-' + label)
    }
  })
}
