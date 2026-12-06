import { expect, test } from '@playwright/test'
import { READ_TOKEN, submitToken } from './_helpers/navigation'

for (const width of [390, 1280]) {
  test('friendly brand remains visible in login and sidebar at ' + width, async ({ page }, testInfo) => {
    await page.setViewportSize({ width, height: 800 })
    await page.goto('/')
    const icon = page.locator('link[rel="icon"]')
    await expect(icon).toHaveAttribute('href', /^\/web\/assets\/favicon-[a-zA-Z0-9_-]+\.svg$/)
    const response = await page.request.get((await icon.getAttribute('href'))!)
    expect(response.ok()).toBe(true)
    expect(response.headers()['content-type']).toContain('image/svg+xml')
    const svg = await response.text()
    expect(svg).toContain('cx="10.5"')
    expect(svg).not.toContain('M12.5 13.3')
    await expect(page.locator('.auth-logo .brand-mark')).toBeVisible()
    await page.locator('.auth-brand-head').screenshot({ path: testInfo.outputPath('login-brand.png') })

    await submitToken(page, READ_TOKEN)
    if (width <= 900) {
      await page.getByTestId('agent-mobile-drawer-toggle').click()
      await expect(page.getByTestId('agent-thread-sidebar')).toHaveClass(/is-mobile-open/)
    }

    const brand = page.locator('.agw-brand')
    const mark = brand.locator('.brand-mark')
    await expect(mark).toBeVisible()
    await expect(mark).toHaveAttribute('aria-hidden', 'true')
    const box = await mark.boundingBox()
    expect(box!.width).toBe(box!.height)
    await brand.screenshot({ path: testInfo.outputPath('sidebar-brand-light.png') })
    await page.getByTestId('theme-toggle').click()
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark')
    await expect(mark).toBeVisible()
    await brand.screenshot({ path: testInfo.outputPath('sidebar-brand-dark.png') })
  })
}
