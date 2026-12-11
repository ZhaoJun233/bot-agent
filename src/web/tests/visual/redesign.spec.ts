import { expect, test, type Page } from '@playwright/test'
import fs from 'node:fs'
import path from 'node:path'
import { ADMIN_TOKEN, connectToApp, goToSettingsSection, openSettingsHub } from '../e2e/_helpers/navigation'
import { quota } from '../fixtures/quotas'

const OUT = process.env.VISUAL_OUT ?? path.resolve('test-results/redesign')

const viewports = [
  { width: 1920, height: 1080 },
  { width: 1440, height: 900 },
  { width: 1024, height: 768 },
  { width: 768, height: 1000 },
  { width: 390, height: 844 },
  { width: 375, height: 844 },
  { width: 320, height: 700 },
] as const

const richViewports = [
  { width: 1920, height: 1080 },
  { width: 1440, height: 900 },
  { width: 768, height: 1000 },
  { width: 390, height: 844 },
] as const

async function shot(page: Page, name: string, fullPageOverride?: boolean): Promise<void> {
  fs.mkdirSync(OUT, { recursive: true })
  const isViewportFixed =
    fullPageOverride === false ||
    name.includes('dialog') ||
    name.includes('marketplace') ||
    name.includes('agent-') ||
    name.includes('plugin-ui') ||
    name.includes('rich-transcript') ||
    name.includes('rich-attempts-drawer')
  await page.screenshot({
    path: path.join(OUT, `${name}.png`),
    fullPage: fullPageOverride ?? !isViewportFixed,
    animations: 'disabled',
  })
}

async function noOverflow(page: Page): Promise<void> {
  const dimensions = await page.evaluate(() => ({
    width: document.documentElement.clientWidth,
    scroll: document.documentElement.scrollWidth,
  }))
  expect(dimensions.scroll, `horizontal overflow (${dimensions.scroll} > ${dimensions.width})`).toBeLessThanOrEqual(
    dimensions.width + 1
  )
}

async function dialogFits(page: Page): Promise<void> {
  const dialog = page.getByRole('dialog')
  await expect(dialog).toBeVisible()
  const box = await dialog.boundingBox()
  const vp = page.viewportSize()!
  expect(box).not.toBeNull()
  expect(box!.x).toBeGreaterThanOrEqual(0)
  expect(box!.y).toBeGreaterThanOrEqual(0)
  expect(box!.x + box!.width).toBeLessThanOrEqual(vp.width + 1)
  expect(box!.y + box!.height).toBeLessThanOrEqual(vp.height + 1)
}

async function assertThemeContrast(page: Page): Promise<void> {
  const contrast = await page.evaluate(() => {
    const css = getComputedStyle(document.documentElement)
    function luminance(name: string): number {
      let hex = css.getPropertyValue(name).trim().slice(1)
      if (hex.length === 3) hex = [...hex].map((c) => c + c).join('')
      const rgb = hex
        .match(/.{2}/g)!
        .map((c) => parseInt(c, 16) / 255)
        .map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
      return 0.2126 * rgb[0]! + 0.7152 * rgb[1]! + 0.0722 * rgb[2]!
    }
    return [
      ['--text', '--surface'],
      ['--text-muted', '--surface'],
      ['--text-soft', '--bg'],
      ['--on-primary', '--primary'],
      ['--accent-deep', '--accent-soft'],
      ['--on-accent', '--accent'],
      ['--ok-text', '--ok-bg'],
      ['--warn-text', '--warn-bg'],
      ['--bad-text', '--bad-bg'],
      ['--on-signal-red', '--signal-red'],
      ['--on-signal-red', '--signal-red-hover'],
      ['--signal-red-text', '--signal-red-bg'],
      ['--rail-text', '--rail-bg'],
      ['--rail-muted', '--rail-bg'],
      ['--rail-muted', '--rail-surface'],
      ['--rail-warn', '--rail-bg'],
      ['--rail-danger', '--rail-bg'],
    ].map(([fg, bg]) => {
      const a = luminance(fg!)
      const b = luminance(bg!)
      return { fg, bg, ratio: (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05) }
    })
  })
  for (const pair of contrast) {
    expect(pair.ratio, `${pair.fg} on ${pair.bg}`).toBeGreaterThanOrEqual(4.5)
  }

  const controlContrast = await page.evaluate(() => {
    const ctx = document.createElement('canvas').getContext('2d')!
    const css = getComputedStyle(document.documentElement)
    function lum(name: string): number {
      ctx.fillStyle = css.getPropertyValue(name).trim()
      const h = ctx.fillStyle.slice(1)
      const rgb = h
        .match(/.{2}/g)!
        .map((c) => parseInt(c, 16) / 255)
        .map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
      return 0.2126 * rgb[0]! + 0.7152 * rgb[1]! + 0.0722 * rgb[2]!
    }
    const a = lum('--border-strong')
    const b = lum('--surface')
    return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05)
  })
  expect(controlContrast).toBeGreaterThanOrEqual(3)
}

for (const vp of viewports) {
  for (const theme of ['light', 'dark'] as const) {
    test(`appearance ${vp.width} ${theme}`, async ({ page }) => {
      await page.setViewportSize(vp)
      await page.addInitScript((value) => localStorage.setItem('botagent-appearance', value), theme)
      await page.goto('/web/')
      await expect(page.getByTestId('auth-gate')).toBeVisible()
      await expect(page.locator('html')).toHaveAttribute('data-theme', theme)

      await assertThemeContrast(page)
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-01-auth`)

      // Connect -> lands on #/chat in safe read-only mode
      await page.getByTestId('token-input').fill(ADMIN_TOKEN)
      await page.getByTestId('connect-button').click()
      await expect(page.getByTestId('agent-workspace-view')).toBeVisible()
      await expect(page.getByTestId('agent-readonly-gate')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-01a-agent-readonly`, false)

      // Unlock admin -> Agent Workspace Draft stage (+ mobile slide-out thread drawer on narrow screens)
      await page.getByTestId('agent-unlock-admin').click()
      await expect(page.getByTestId('wc-console')).toBeVisible()
      if (vp.width <= 900) {
        await page.getByTestId('agent-mobile-drawer-toggle').click()
        await expect(page.getByTestId('agent-thread-sidebar')).toHaveClass(/is-mobile-open/)
        await noOverflow(page)
        await shot(page, `${vp.width}-${theme}-01d-agent-mobile-sidebar`, false)
        await page.getByTestId('agent-new-session').click()
      } else {
        await page.getByTestId('agent-new-session').click()
      }
      await expect(page.getByTestId('agent-draft-bar')).toBeVisible()
      await noOverflow(page)
      if (vp.width <= 900) {
        const headerBox = await page.getByTestId('agent-session-header').boundingBox()
        expect(headerBox).not.toBeNull()
        expect(headerBox!.height, 'mobile topbar should stay single-line <= 48px').toBeLessThanOrEqual(48)
      }
      if (vp.width >= 1440) {
        const dockBox = await page.locator('.agw-dock-wrap').boundingBox()
        expect(dockBox).not.toBeNull()
        expect(dockBox!.height, 'desktop draft dock should stay <= 160px').toBeLessThanOrEqual(160)
      }
      await shot(page, `${vp.width}-${theme}-01b-agent-chat-draft`, false)

      // Inspector 4-tab companion dock (>= 1440px auto, 1180-1439px manual dock) or drawer overlay (< 1180px)
      if (vp.width >= 1440) {
        await expect(page.getByTestId('agent-companion-dock')).toBeVisible()
        await page.getByTestId('agent-open-hub-status').click()
        await expect(page.getByTestId('agent-companion-dock')).toBeVisible()
        await noOverflow(page)
        await shot(page, `${vp.width}-${theme}-01c-agent-drawer`, false)
        await page.getByTestId('agent-companion-collapse').click()
        await expect(page.getByTestId('agent-companion-dock')).toHaveCount(0)
        await noOverflow(page)
        await shot(page, `${vp.width}-${theme}-01e-agent-expanded`, false)
      } else if (vp.width >= 1180) {
        await page.getByTestId('agent-open-hub-status').click()
        await expect(page.getByTestId('agent-companion-dock')).toBeVisible()
        await noOverflow(page)
        await shot(page, `${vp.width}-${theme}-01c-agent-drawer`, false)
        await page.getByTestId('agent-companion-collapse').click()
        await expect(page.getByTestId('agent-companion-dock')).toHaveCount(0)
      } else {
        await page.getByTestId('agent-open-hub-status').click()
        await expect(page.getByTestId('agent-inspector-drawer')).toBeVisible()
        await noOverflow(page)
        await shot(page, `${vp.width}-${theme}-01c-agent-drawer`, false)
        await page.keyboard.press('Escape')
        await expect(page.getByTestId('agent-inspector-drawer')).toHaveCount(0)
      }

      // Open SettingsHub -> Overview
      await openSettingsHub(page)
      await expect(page.getByTestId('overview')).toBeVisible()
      await expect(page.getByTestId('global-admin-toggle')).toHaveAttribute('data-mode', 'admin')
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-02-overview`)

      // New SettingsHub pages: ExecutionNodes & Personal (Wake)
      await goToSettingsSection(page, 'execution-nodes')
      await expect(page.getByTestId('execution-nodes-page')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-02b-execution-nodes`)

      await goToSettingsSection(page, 'personal')
      await expect(page.getByTestId('workspace-page')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-02c-personal`)
      await page.getByTestId('ap-tab-automation').click()
      await expect(page.getByTestId('wake-create-form')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-02d-personal-wake`)

      // Configuration
      await goToSettingsSection(page, 'configuration')
      await expect(page.getByTestId('config-fields')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-03-configuration`)

      // Providers + dialogs
      await goToSettingsSection(page, 'providers')
      await expect(page.getByTestId('providers-grid')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-04-providers`)

      await page.getByTestId('providers-routing-settings').click()
      await expect(page.getByTestId('ability-configuration-dialog').getByTestId('config-field-fastReply')).toBeVisible()
      await expect(page.getByTestId('ability-configuration-dialog').getByTestId('config-secrets')).toHaveCount(0)
      await expect(page.getByTestId('ability-configuration-dialog').getByTestId('config-providers')).toHaveCount(0)
      await dialogFits(page)
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-04b-providers-routing-dialog`)
      await page.getByTestId('ability-configuration-dialog-close').click()

      await page.getByTestId('cap-provider-edit-provider:primary').click()
      await expect(page.getByTestId('provider-primary-secret')).toBeVisible()
      await dialogFits(page)
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-04c-provider-primary-dialog`)
      await page.getByTestId('provider-editor-close').click()

      await page.getByTestId('cap-add-provider').click()
      await expect(page.getByTestId('provider-name')).toBeVisible()
      await expect(page.getByTestId('provider-credential-secret')).toBeVisible()
      await dialogFits(page)
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-06-provider-dialog`)
      await page.getByTestId('provider-save').scrollIntoViewIfNeeded()
      await expect(page.getByTestId('provider-save')).toBeVisible()
      await page.keyboard.press('Escape')
      await expect(page.getByRole('dialog')).toHaveCount(0)

      // Platforms + Feishu policy dialog
      await goToSettingsSection(page, 'platforms')
      await expect(page.getByTestId('platforms-grid')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-05a-platforms`)
      await page.getByTestId('platform-policy-feishu').click()
      await expect(page.getByTestId('ability-configuration-dialog').getByTestId('config-fields')).toBeVisible()
      await dialogFits(page)
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-05b-platform-feishu-dialog`)
      await page.getByTestId('ability-configuration-dialog-close').click()
      await expect(page.getByRole('dialog')).toHaveCount(0)

      // Plugins + dialog + synthetic marketplace
      await goToSettingsSection(page, 'plugins')
      await expect(page.getByTestId('plugins-grid')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-05-plugins`)
      await page.getByTestId('cap-settings-plugin:preset.feature.music').click()
      await expect(page.getByTestId('ability-configuration-dialog').getByTestId('config-fields')).toBeVisible()
      await dialogFits(page)
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-05-plugin-dialog`)
      await page.getByTestId('ability-configuration-dialog-close').click()
      await page.getByTestId('plugins-search').fill('no-synthetic-match-zzz')
      await expect(page.getByText('没有匹配的插件')).toBeVisible()
      await page.getByTestId('plugins-search').fill('')

      await page.route('**/zba/v1/plugins/catalog', (route) => route.fulfill({ json: { schemaVersion: 1, plugins: [] } }))
      await page.route('**/zba/v1/plugins/installed', (route) => route.fulfill({ json: { plugins: [] } }))
      await page.getByTestId('plugins-tab-import').click()
      await expect(page.getByTestId('marketplace-source-input')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-07-marketplace`)
      await page.getByTestId('plugins-tab-installed').click()

      // Tasks
      await goToSettingsSection(page, 'tasks')
      await expect(page.getByTestId('task-prompt')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-08-tasks`)

      // Theme toggle + Lock wipe check
      await page.getByTestId('theme-toggle').click()
      await expect(page.locator('html')).toHaveAttribute('data-theme', theme === 'light' ? 'dark' : 'light')
      await page.getByTestId('lock').click()
      await expect(page.getByTestId('auth-gate')).toBeVisible()
      await expect(page.getByTestId('token-input')).toHaveValue('')
    })
  }
}

for (const vp of richViewports) {
  for (const theme of ['light', 'dark'] as const) {
    test(`rich-agent-states ${vp.width} ${theme}`, async ({ page }) => {
      const now = '2026-12-06T04:30:00Z'
      const sessionId = 'ws-visual-01'
      await page.setViewportSize(vp)
      await page.addInitScript((value) => localStorage.setItem('botagent-appearance', value), theme)

      await page.route('**/zba/v1/agent/sessions**', async (route) => {
        const pathname = new URL(route.request().url()).pathname
        if (pathname === '/zba/v1/agent/sessions') {
          await route.fulfill({
            json: {
              items: [
                {
                  sessionId,
                  scopeKind: 'workspace_owner',
                  scopeKey: 'owner',
                  title: '排查插件状态与前端视觉审计',
                  status: 'idle',
                  isCurrent: true,
                  activeRunId: 'run-vis-1',
                  headSeq: 6,
                  compactionEpoch: 1,
                  rolloutBytes: 24576,
                  softLimitWarning: false,
                  targetId: 'local.container',
                  updatedAt: now,
                },
                {
                  sessionId: 'ws-visual-02',
                  scopeKind: 'workspace_owner',
                  scopeKey: 'owner',
                  title: '核查通道与 Wake 唤醒路由',
                  status: 'idle',
                  isCurrent: false,
                  activeRunId: null,
                  headSeq: 4,
                  compactionEpoch: 0,
                  rolloutBytes: 8192,
                  softLimitWarning: false,
                  targetId: 'remote:edge-synthetic-1',
                  updatedAt: now,
                },
              ],
              workspaceTotalBytes: 32768,
              softLimitWarning: false,
            },
          })
          return
        }
        if (pathname === `/zba/v1/agent/sessions/${sessionId}`) {
          await route.fulfill({
            json: {
              sessionId,
              scopeKind: 'workspace_owner',
              scopeKey: 'owner',
              title: '排查插件状态与前端视觉审计',
              status: 'idle',
              isCurrent: true,
              activeRunId: 'run-vis-1',
              headSeq: 6,
              compactionEpoch: 1,
              rolloutBytes: 24576,
              softLimitWarning: false,
              targetId: 'local.container',
              updatedAt: now,
            },
          })
          return
        }
        if (pathname.endsWith('/rollout')) {
          await route.fulfill({
            json: {
              sessionId,
              headSeq: 6,
              compactionEpoch: 1,
              nextBeforeSeq: null,
              items: [
                {
                  entryId: 'ent-1',
                  seq: 1,
                  kind: 'user_input',
                  role: 'user',
                  runId: 'run-vis-1',
                  contentText: '请检查当前工作区前端视觉排版、通道状态与构建门禁结果。',
                  payloadJson: '{}',
                  contentBytes: 80,
                  truncated: false,
                  compactionEpoch: 0,
                  sourceSessionId: sessionId,
                  createdAt: now,
                },
                {
                  entryId: 'ent-2',
                  seq: 2,
                  kind: 'tool_call',
                  role: 'assistant',
                  runId: 'run-vis-1',
                  toolCallId: 'tc-1',
                  toolName: 'read_file',
                  contentText: 'src/web/src/styles/tokens.css',
                  payloadJson: '{}',
                  contentBytes: 40,
                  truncated: false,
                  compactionEpoch: 0,
                  sourceSessionId: sessionId,
                  createdAt: now,
                },
                {
                  entryId: 'ent-3',
                  seq: 3,
                  kind: 'tool_result',
                  role: 'tool',
                  runId: 'run-vis-1',
                  toolCallId: 'tc-1',
                  toolName: 'read_file',
                  contentText: 'Ink & Mineral 6-digit hex tokens verified (light + dark)',
                  payloadJson: '{}',
                  contentBytes: 64,
                  truncated: false,
                  compactionEpoch: 0,
                  sourceSessionId: sessionId,
                  createdAt: now,
                },
                {
                  entryId: 'ent-4',
                  seq: 4,
                  kind: 'assistant_message',
                  role: 'assistant',
                  runId: 'run-vis-1',
                  contentText: [
                    '已完成工作区核查，核心摘要如下：',
                    '',
                    '## 验证清单',
                    '',
                    '- 字体与尺度：2 族字体、3 档正文字号',
                    '- 颜色对比度：`>= 4.5:1`（正文）/ `>= 3.0:1`（边框）',
                    '',
                    '| 模块 | 状态 | 说明 |',
                    '| --- | --- | --- |',
                    '| Agent 工作台 | 正常 | 居中 820px 阅读列 |',
                    '| 设置中心 | 正常 | 4 分组 × 10 子页 |',
                    '',
                    '```sh',
                    'npm run typecheck && npm run build',
                    '```',
                  ].join('\n'),
                  payloadJson: '{}',
                  contentBytes: 320,
                  truncated: false,
                  compactionEpoch: 0,
                  sourceSessionId: sessionId,
                  createdAt: now,
                },
                {
                  entryId: 'ent-5',
                  seq: 5,
                  kind: 'compaction_summary',
                  role: 'system',
                  runId: 'run-vis-1',
                  contentText: '历史第 1 轮工具输出与上下文已自动折叠归档。',
                  payloadJson: '{}',
                  contentBytes: 56,
                  truncated: false,
                  compactionEpoch: 1,
                  sourceSessionId: sessionId,
                  createdAt: now,
                },
              ],
            },
          })
          return
        }
        if (pathname.endsWith('/inputs')) {
          await route.fulfill({
            json: {
              sessionId,
              items: [
                {
                  inputId: 'inp-vis-1',
                  sessionId,
                  kind: 'steer',
                  state: 'queued',
                  sortOrder: 1,
                  text: '顺便复查 320px 窄屏下的待审批确认条排版',
                  sourceKind: 'web',
                  createdAt: now,
                  updatedAt: now,
                },
              ],
            },
          })
          return
        }
        if (pathname.endsWith('/subagents')) {
          await route.fulfill({
            json: {
              parentSessionId: sessionId,
              items: [
                {
                  childSessionId: 'ws-sub-vis-1',
                  parentSessionId: sessionId,
                  title: '风格对比度核查子代理',
                  state: 'running',
                  modelProfileId: 'fast',
                  inheritContext: true,
                  lastReportSeq: 5,
                  delegatedTools: ['read_file', 'shell'],
                  createdAt: now,
                  updatedAt: now,
                },
              ],
            },
          })
          return
        }
        if (pathname.endsWith('/attempts')) {
          await route.fulfill({
            json: {
              sessionId,
              items: [
                {
                  attemptId: 'att-vis-1',
                  runId: 'run-vis-1',
                  stepIndex: 1,
                  attemptIndex: 1,
                  protocolMode: 'openai-responses',
                  fallbackReason: 'primary_rate_limited',
                  providerId: 'primary',
                  modelId: 'synthetic-model-pro',
                  status: 'failed',
                  promptTokens: 1240,
                  completionTokens: 185,
                  cachedPromptTokens: 640,
                  durationMs: 420,
                  errorCode: 'upstream_timeout',
                  safeErrorSummary: 'synthetic upstream timeout fallback',
                  createdAt: now,
                },
              ],
            },
          })
          return
        }
        await route.continue()
      })

      await page.route('**/zba/v1/approvals**', async (route) => {
        await route.fulfill({
          json: [
            {
              id: 'apr-vis-1',
              toolId: 'shell',
              summary: '合成审批：运行构建校验脚本 npm run typecheck',
              sessionId,
              session: sessionId,
              expiresAt: '2030-01-01T00:00:00Z',
              policyVersion: 1,
            },
          ],
        })
      })

      await page.route('**/zba/v1/execution-nodes**', async (route) => {
        await route.fulfill({
          json: {
            enabled: true,
            serverPinSha256: 'sha256-synthetic-server-pin-01',
            items: [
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
                connectedAt: now,
                lastActivity: now,
              },
              {
                nodeId: 'edge-synthetic-2',
                targetId: 'remote:edge-synthetic-2',
                connected: false,
                targetEpoch: 1,
                apiEnabled: false,
                os: 'windows',
                arch: 'x64',
                shell: 'pwsh',
                agentHome: 'C:\\Agent',
                activeGrants: 0,
                connectedAt: now,
                lastActivity: now,
              },
            ],
          },
        })
      })

      await page.goto('/web/')
      await page.getByTestId('token-input').fill(ADMIN_TOKEN)
      await page.getByTestId('connect-button').click()
      await expect(page.getByTestId('agent-workspace-view')).toBeVisible()
      await page.getByTestId('agent-unlock-admin').click()

      await expect(page.getByTestId('wc-entry-4')).toBeVisible()
      await expect(page.getByTestId('wc-compaction-card')).toBeVisible()
      await expect(page.locator('[data-testid="wc-compaction-card"] .agw-compaction-body')).toBeHidden()
      await expect(page.getByTestId('agent-approval-strip')).toBeVisible()
      await expect(page.getByTestId('wc-queue-panel')).toBeVisible()
      // Expand first activity block to audit timeline rendering
      const activityToggle = page.locator('[data-testid^="wc-activity-toggle-"]').first()
      await activityToggle.click()
      await noOverflow(page)
      if (vp.width <= 900) {
        const headerBox = await page.getByTestId('agent-session-header').boundingBox()
        expect(headerBox).not.toBeNull()
        expect(headerBox!.height, 'mobile topbar should stay single-line <= 48px').toBeLessThanOrEqual(48)
      }
      const richDockBox = await page.locator('.agw-dock-wrap').boundingBox()
      expect(richDockBox).not.toBeNull()
      if (vp.width >= 1024) {
        expect(richDockBox!.height, 'desktop rich overlay dock should stay <= 220px').toBeLessThanOrEqual(220)
      }
      if (vp.width <= 640) {
        expect(richDockBox!.height, 'mobile rich overlay dock should stay <= 44dvh').toBeLessThanOrEqual(
          Math.ceil(vp.height * 0.44) + 2
        )
        const transcriptBox = await page.getByTestId('wc-transcript').boundingBox()
        expect(transcriptBox).not.toBeNull()
        expect(
          transcriptBox!.height,
          'mobile reading area should stay >= 42% of viewport height'
        ).toBeGreaterThanOrEqual(Math.floor(vp.height * 0.42))
      }
      await expect(page.getByTestId('agent-approval-mode-switch')).toBeVisible()
      await shot(page, `${vp.width}-${theme}-rich-transcript`, false)

      // Open Attempts tab via 1-line hint
      await page.getByTestId('agent-attempt-hint-4').click()
      await expect(page.getByTestId('inspector-attempts-panel')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-rich-attempts-drawer`, false)
      if (vp.width < 1180) {
        await page.keyboard.press('Escape')
      }

      // Visit ExecutionNodesPage populated state
      await goToSettingsSection(page, 'execution-nodes')
      await expect(page.getByTestId('en-node-edge-synthetic-1')).toBeVisible()
      await noOverflow(page)
      await shot(page, `${vp.width}-${theme}-rich-execution-nodes`)
    })
  }
}

test('appearance 1440 dark full_access live contrast & screenshot verification', async ({ page }) => {
  const vp = { width: 1440, height: 900 }
  await page.setViewportSize(vp)
  await page.addInitScript(() => localStorage.setItem('botagent-appearance', 'dark'))

  let approvalMode: 'tool_level' | 'full_access' = 'tool_level'
  const sessionId = 'ws-dark-contrast-1'
  const now = '2026-12-07T08:00:00Z'

  await page.route('**/zba/v1/approvals**', async (route) => {
    await route.fulfill({ json: [] })
  })

  await page.route('**/zba/v1/agent/sessions**', async (route) => {
    const req = route.request()
    const pathname = new URL(req.url()).pathname
    if (pathname === '/zba/v1/agent/sessions' && req.method() === 'GET') {
      await route.fulfill({
        json: {
          items: [
            {
              sessionId,
              scopeKind: 'workspace_owner',
              scopeKey: 'workspace:owner',
              title: 'Dark 全权限对比度核查',
              status: 'active',
              isCurrent: true,
              activeRunId: null,
              headSeq: 2,
              compactionEpoch: 0,
              rolloutBytes: 256,
              softLimitWarning: false,
              targetId: 'local.container',
              updatedAt: now,
              approvalMode,
            },
          ],
          workspaceTotalBytes: 256,
          softLimitWarning: false,
          defaultApprovalMode: 'tool_level',
        },
      })
      return
    }
    if (pathname.endsWith('/approval-mode') && req.method() === 'PATCH') {
      approvalMode = 'full_access'
      await route.fulfill({
        json: {
          sessionId,
          scopeKind: 'workspace_owner',
          scopeKey: 'workspace:owner',
          title: 'Dark 全权限对比度核查',
          status: 'active',
          isCurrent: true,
          activeRunId: null,
          headSeq: 2,
          compactionEpoch: 0,
          rolloutBytes: 256,
          softLimitWarning: false,
          targetId: 'local.container',
          updatedAt: now,
          approvalMode,
        },
      })
      return
    }
    if (pathname.endsWith('/rollout')) {
      await route.fulfill({
        json: {
          sessionId,
          headSeq: 2,
          compactionEpoch: 0,
          nextBeforeSeq: null,
          items: [
            {
              entryId: 'ent-dc-1',
              seq: 1,
              kind: 'user_input',
              role: 'user',
              runId: 'run-dc-1',
              contentText: '核验 Dark 模式完全权限按钮与横幅对比度',
              payloadJson: '{}',
              contentBytes: 42,
              truncated: false,
              compactionEpoch: 0,
              sourceSessionId: sessionId,
              createdAt: now,
            },
          ],
        },
      })
      return
    }
    if (pathname.endsWith('/inputs') || pathname.endsWith('/subagents') || pathname.endsWith('/attempts')) {
      await route.fulfill({ json: { sessionId, parentSessionId: sessionId, items: [] } })
      return
    }
    await route.continue()
  })

  await page.goto('/web/')
  await page.getByTestId('token-input').fill(ADMIN_TOKEN)
  await page.getByTestId('connect-button').click()
  await page.getByTestId('agent-unlock-admin').click()
  await expect(page.getByTestId('agent-session-header')).toContainText('空闲')

  async function measureElementContrast(selector: string): Promise<number> {
    return page.evaluate((sel) => {
      const el = document.querySelector(sel) as HTMLElement | null
      if (!el) return 0
      const cs = getComputedStyle(el)
      const parseRgb = (raw: string): [number, number, number] => {
        const m = raw.match(/rgba?\((\d+),\s*(\d+),\s*(\d+)/)
        if (!m) return [0, 0, 0]
        return [Number(m[1]), Number(m[2]), Number(m[3])]
      }
      const lum = ([r, g, b]: [number, number, number]) => {
        const c = [r, g, b].map((v) => {
          const n = v / 255
          return n <= 0.04045 ? n / 12.92 : ((n + 0.055) / 1.055) ** 2.4
        })
        return 0.2126 * c[0]! + 0.7152 * c[1]! + 0.0722 * c[2]!
      }
      const l1 = lum(parseRgb(cs.color))
      const l2 = lum(parseRgb(cs.backgroundColor))
      return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05)
    }, selector)
  }

  // 1. Open confirmation modal and assert >= 4.5:1 AA contrast on submit CTA (normal + hover)
  await page.getByTestId('agent-approval-mode-switch').click()
  await expect(page.getByTestId('agent-full-access-confirm')).toBeVisible()
  expect(await measureElementContrast('[data-testid="agent-full-access-submit"]'), '.agw-fa-submit contrast >= 4.5').toBeGreaterThanOrEqual(4.5)
  await page.getByTestId('agent-full-access-submit').hover()
  expect(await measureElementContrast('[data-testid="agent-full-access-submit"]'), '.agw-fa-submit:hover contrast >= 4.5').toBeGreaterThanOrEqual(4.5)
  await shot(page, '1440-dark-full-access-modal', false)

  // 2. Confirm full_access -> zero banner mounted; verify switch and send button AA contrast (normal + hover)
  await page.getByTestId('agent-full-access-submit').click()
  await expect(page.getByTestId('agent-full-access-banner')).toHaveCount(0)
  await expect(page.getByTestId('agent-approval-mode-switch')).toBeEnabled()
  await page.getByTestId('wc-input-text').fill('验证免审批发送按钮对比度')
  // Wait for 140ms CSS button color/background transitions to settle before measuring final state contrast
  await expect.poll(() => measureElementContrast('[data-testid="agent-approval-mode-switch"]'), {
    message: '.agw-perm-btn--full contrast >= 4.5',
    timeout: 2_000,
  }).toBeGreaterThanOrEqual(4.5)
  await expect.poll(() => measureElementContrast('[data-testid="wc-input-submit"]'), {
    message: '.agw-composer-submit.is-full-access contrast >= 4.5',
    timeout: 2_000,
  }).toBeGreaterThanOrEqual(4.5)
  await page.getByTestId('agent-approval-mode-switch').hover()
  await expect.poll(() => measureElementContrast('[data-testid="agent-approval-mode-switch"]'), {
    message: '.agw-perm-btn--full:hover contrast >= 4.5',
    timeout: 2_000,
  }).toBeGreaterThanOrEqual(4.5)
  await page.getByTestId('wc-input-submit').hover()
  await expect.poll(() => measureElementContrast('[data-testid="wc-input-submit"]'), {
    message: '.agw-composer-submit.is-full-access:hover contrast >= 4.5',
    timeout: 2_000,
  }).toBeGreaterThanOrEqual(4.5)
  await noOverflow(page)
  await shot(page, '1440-dark-full-access-active', false)
})

for (const theme of ['light', 'dark', 'paper', 'graphite'] as const) {
  test(`4-theme preset AA contrast & hairline auth/chat check: ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 })
    await page.addInitScript((value) => localStorage.setItem('botagent-appearance', value), theme)
    await page.goto('/web/')
    await expect(page.getByTestId('auth-gate')).toBeVisible()
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme)
    await assertThemeContrast(page)
    await noOverflow(page)
    await shot(page, `1440-${theme}-auth-preset`, false)

    await page.getByTestId('token-input').fill(ADMIN_TOKEN)
    await page.getByTestId('connect-button').click()
    await page.getByTestId('agent-unlock-admin').click()
    await expect(page.getByTestId('wc-console')).toBeVisible()
    await expect(page.getByTestId('agent-companion-dock')).toBeVisible()
    await noOverflow(page)
    await shot(page, `1440-${theme}-chat-preset`, false)
  })
}

const pluginUiViewports = [
  { width: 1440, height: 900 },
  { width: 390, height: 844 },
  { width: 320, height: 700 },
] as const

const pluginUiCases = [
  {
    pluginId: 'preset.feature.token-quota',
    shortName: 'token-quota',
    expectedText: '测试群A',
    versionLocator: '#quota-meta',
  },
  {
    pluginId: 'preset.feature.stickers',
    shortName: 'stickers',
    expectedText: '活跃代际会话已建立',
    versionLocator: '#generation-badge',
  },
  {
    pluginId: 'preset.feature.personal-todo',
    shortName: 'personal-todo',
    expectedText: '复核插件外链样式与暗色对比度',
    versionLocator: null,
  },
  {
    pluginId: 'preset.feature.scheduler',
    shortName: 'scheduler',
    expectedText: 'job-syn-morning',
    versionLocator: null,
  },
] as const

test.describe('plugin-ui-visual', () => {
  test.beforeAll(async ({ request }) => {
    await expect.poll(async () => {
      const res = await request.get('/zba/v1/quotas', {
        headers: { Authorization: `Bearer ${ADMIN_TOKEN}` },
      })
      return res.status()
    }, { timeout: 20_000, intervals: [200, 500, 1000] }).toBe(200)
  })

  for (const vp of pluginUiViewports) {
    for (const theme of ['light', 'dark'] as const) {
      test(`plugin-ui-matrix ${vp.width} ${theme}`, async ({ page }) => {
        const consoleErrors: string[] = []
        page.on('console', (msg) => {
          if (msg.type() === 'error') consoleErrors.push(msg.text())
        })
        page.on('pageerror', (err) => consoleErrors.push(err.message))

        await page.setViewportSize(vp)
        await page.addInitScript((value) => {
          if (window.top === window) localStorage.setItem('botagent-appearance', value)
        }, theme)

        await page.route('**/zba/v1/quotas', (route) => route.fulfill({
          json: {
            items: [
              quota({
                sourceKey: 'group:10001',
                displayName: '测试群A',
                dailyTokenLimit: 50000,
                usedTokens: 1234,
                revision: '3',
              }),
              quota({
                sourceKey: 'group:10002',
                displayName: '合成长标题工作群：多端配额与窄屏换行核查',
                dailyTokenLimit: 120000,
                usedTokens: 45678,
                revision: '7',
              }),
            ],
          },
        }))

        await page.route('**/zba/v1/todos', (route) => route.fulfill({
          json: {
            revision: 2,
            items: [
              {
                todoId: 'todo-syn-1',
                ownerScopeKey: 'owner',
                title: '复核插件外链样式与暗色对比度',
                notes: null,
                priority: 1,
                status: 'open',
                dueUnix: null,
                linkedJobId: null,
                sourceHint: 'web',
                createdUnix: 1733443200,
                updatedUnix: 1733443200,
              },
              {
                todoId: 'todo-syn-2',
                ownerScopeKey: 'owner',
                title: '确认 320px 窄屏无横向溢出',
                notes: null,
                priority: 2,
                status: 'done',
                dueUnix: null,
                linkedJobId: null,
                sourceHint: 'web',
                createdUnix: 1733443200,
                updatedUnix: 1733443200,
              },
            ],
          },
        }))

        await page.route('**/zba/v1/scheduler/jobs', (route) => route.fulfill({
          json: {
            revision: 3,
            jobs: [
              {
                jobId: 'job-syn-morning',
                scopeKey: 'group:10001',
                maskedScope: '群 10001',
                kind: 'cron',
                cronExpr: '0 9 * * *',
                timezoneIana: 'Asia/Shanghai',
                text: '合成晨报推送',
                missedPolicy: 'skip_and_notify',
                enabled: true,
                nextFireUnix: 1765000000,
                lastFiredUnix: null,
                failureCount: 0,
                originScopeKey: null,
                executionSessionId: null,
                deliveryTargetKey: null,
              },
              {
                jobId: 'job-syn-weekly',
                scopeKey: 'group:10002',
                maskedScope: '群 10002',
                kind: 'cron',
                cronExpr: '0 18 * * 5',
                timezoneIana: 'Asia/Shanghai',
                text: '合成周报汇总',
                missedPolicy: 'skip_and_notify',
                enabled: false,
                nextFireUnix: 1765500000,
                lastFiredUnix: null,
                failureCount: 0,
                originScopeKey: null,
                executionSessionId: null,
                deliveryTargetKey: null,
              },
            ],
          },
        }))

        await connectToApp(page, ADMIN_TOKEN, '/web/')
        await goToSettingsSection(page, 'plugins')
        await expect(page.getByTestId('plugins-page')).toBeVisible()
        await page.getByTestId('plugins-enable-admin').click()
        await expect(page.getByTestId('global-admin-toggle')).toHaveAttribute('data-mode', 'admin')

        const releasesRoot = process.env.BOTAGENT_OFFICIAL_RELEASES_ROOT ?? ''
        const expect202 = releasesRoot.includes('2.0.2')
        const expect201 = !expect202 && releasesRoot.includes('2.0.1')
        const expectStyled = expect202 || expect201
        const expectedVersion = expect202 ? 'v2.0.2' : (expect201 ? 'v2.0.1' : null)
        const expectedBg = theme === 'dark'
          ? (expect202 ? 'rgb(22, 27, 34)' : 'rgb(23, 26, 29)')
          : 'rgb(255, 255, 255)'

        for (const item of pluginUiCases) {
          const openBtn = page.getByTestId(`plugin-open-ui-${item.pluginId}`)
          await openBtn.scrollIntoViewIfNeeded()
          await expect(openBtn).toBeVisible()
          await openBtn.click()

          await expect(page.getByTestId('plugin-ui-dialog')).toBeVisible()
          await dialogFits(page)

          const iframe = page.locator('[data-testid="plugin-ui-dialog"] iframe.plugin-ui-iframe')
          await expect(iframe).not.toHaveClass(/is-pending/)

          const hostCheck = await page.evaluate(() => {
            const dialog = document.querySelector('[data-testid="plugin-ui-dialog"]')
            const frameEl = dialog?.querySelector('iframe.plugin-ui-iframe')
            const bodyEl = dialog?.querySelector('.management-dialog-body')
            return {
              frameColorScheme: frameEl ? getComputedStyle(frameEl).colorScheme : '',
              bodyFlush: bodyEl?.classList.contains('management-dialog-body-flush') ?? false,
              bodyOverflowY: bodyEl ? getComputedStyle(bodyEl).overflowY : '',
            }
          })
          expect(hostCheck).toEqual({
            frameColorScheme: theme,
            bodyFlush: true,
            bodyOverflowY: 'hidden',
          })

          const frame = page.frameLocator('[data-testid="plugin-ui-dialog"] iframe.plugin-ui-iframe')
          await expect(frame.locator('html')).toHaveAttribute('data-theme', theme)
          await expect(frame.locator('body')).toContainText(item.expectedText)
          if (expectedVersion && item.versionLocator) {
            await expect(frame.locator(item.versionLocator)).toContainText(expectedVersion)
          }
          if (item.shortName === 'token-quota') {
            await expect(frame.locator('#recovery-panel')).toBeHidden()
          }

          const frameHandle = await iframe.elementHandle()
          const contentFrame = await frameHandle?.contentFrame()
          expect(contentFrame).not.toBeNull()
          const innerCheck = await contentFrame!.evaluate(() => ({
            clientWidth: document.documentElement.clientWidth,
            scrollWidth: document.documentElement.scrollWidth,
            styleSheetsCount: document.styleSheets.length,
            bodyBg: getComputedStyle(document.body).backgroundColor,
          }))
          expect(
            innerCheck.scrollWidth,
            `${item.shortName} iframe horizontal overflow (${innerCheck.scrollWidth} > ${innerCheck.clientWidth})`
          ).toBeLessThanOrEqual(innerCheck.clientWidth + 1)
          if (expectStyled) {
            expect(innerCheck.styleSheetsCount, `${item.shortName} external style.css loaded`).toBeGreaterThanOrEqual(1)
            expect(innerCheck.bodyBg, `${item.shortName} Swiss Transit theme bg`).toBe(expectedBg)
          }

          await noOverflow(page)
          await shot(page, `plugin-ui-${vp.width}-${theme}-${item.shortName}`, false)

          await frame.locator('#close-btn').click()
          await expect(page.getByTestId('plugin-ui-dialog')).toHaveCount(0)
        }

        expect(consoleErrors).toEqual([])
      })
    }
  }
})
