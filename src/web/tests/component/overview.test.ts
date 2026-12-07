import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import OverviewPage from '../../src/features/overview/OverviewPage.vue'
import type { ZbaHealth, ZbaMeta, ZbaStatus, ZbaComponent, ZbaErrorSummary } from '../../src/api/zba'
import type { Compatibility } from '../../src/api/compat'
import healthFixture from '../fixtures/health.json'
import metaFixture from '../fixtures/meta.json'
import statusFixture from '../fixtures/status.json'

const health = healthFixture as ZbaHealth
const meta = metaFixture as ZbaMeta
const status = statusFixture as ZbaStatus
const compatible: Compatibility = {
  checked: true,
  compatible: true,
  writesEnabled: true,
  reasons: [],
  warnings: []
}

function mountPage(overrides: Partial<{
  status: ZbaStatus
  compatibility: Compatibility
  stale: boolean
  mode: 'read' | 'admin'
}> = {}) {
  return mount(OverviewPage, {
    props: {
      health,
      meta,
      status,
      compatibility: compatible,
      stale: false,
      error: null,
      lastSuccessAt: '2026-10-20T12:00:00+00:00',
      mode: 'read',
      adminError: null,
      busy: false,
      ...overrides
    }
  })
}

describe('OverviewPage', () => {
  it('显示总体状态、组件计数与结构化组件行', () => {
    const wrapper = mountPage()
    expect(wrapper.get('[data-testid="overview-state"]').text()).toBe('healthy')
    expect(wrapper.get('[data-testid="components"]').text()).toContain('合成驱动')
    expect(wrapper.get('[data-testid="components"]').text()).toContain('合成插件')
    expect(wrapper.get('[data-testid="components"]').text()).toContain('disabled_by_operator')
    expect(wrapper.text()).toContain('1 / 2')
  })

  it('无错误时显示空态而不是伪造错误', () => {
    const wrapper = mountPage({ status: { ...status, recentErrors: [] } })
    expect(wrapper.get('[data-testid="errors-empty"]').text()).toContain('没有待处理错误')
  })

  it('旧数据时显示 stale 提示但保留原数据', () => {
    const wrapper = mountPage({ stale: true })
    expect(wrapper.get('[data-testid="stale-banner"]').text()).toContain('上次成功读取')
    expect(wrapper.get('[data-testid="components"]').text()).toContain('合成驱动')
  })

  it('契约不兼容时禁用管理员入口并展示原因', () => {
    const wrapper = mountPage({
      compatibility: {
        checked: true,
        compatible: false,
        writesEnabled: false,
        reasons: ['契约版本 zba-9.9 不一致。'],
        warnings: []
      }
    })
    expect(wrapper.get('[data-testid="compatibility-warning"]').text()).toContain('zba-9.9')
    expect(wrapper.get('[data-testid="enable-admin"]').attributes('disabled')).toBeDefined()
  })

  it('组件为空时显示明确空态', () => {
    const wrapper = mountPage({ status: { ...status, components: [] } })
    expect(wrapper.get('[data-testid="components-empty"]').text()).toContain('尚未登记')
    expect(wrapper.text()).toContain('0 / 0')
  })

  it('旧后端缺组件/错误数组时显示空态而不是崩溃', () => {
    const wrapper = mountPage({
      status: {
        ...status,
        components: undefined as unknown as ZbaComponent[],
        recentErrors: undefined as unknown as ZbaErrorSummary[]
      }
    })
    expect(wrapper.get('[data-testid="components-empty"]').text()).toContain('尚未登记')
    expect(wrapper.get('[data-testid="errors-empty"]').text()).toContain('没有待处理错误')
  })

  it('刷新按钮只发出 refresh 事件，不自行写业务状态', async () => {
    const wrapper = mountPage()
    await wrapper.get('[data-testid="refresh"]').trigger('click')
    expect(wrapper.emitted('refresh')).toHaveLength(1)
  })

  it('管理员模式按钮只发出 enable-admin 事件', async () => {
    const wrapper = mountPage()
    await wrapper.get('[data-testid="enable-admin"]').trigger('click')
    expect(wrapper.emitted('enable-admin')).toHaveLength(1)
  })

  it('快捷入口只发出 navigate 事件并带上目标页', async () => {
    const wrapper = mountPage()
    for (const target of ['providers', 'platforms', 'plugins', 'logs'] as const) {
      await wrapper.find('[data-testid="quick-' + target + '"]').trigger('click')
    }
    const events = wrapper.emitted('navigate') ?? []
    expect(events.map((e) => e[0])).toEqual(['providers', 'platforms', 'plugins', 'logs'])
  })

  it('备份组件异常时顶部出现红条，健康时不出现（#121）', () => {
    const broken: ZbaComponent = {
      id: 'backup',
      kind: 'backup',
      displayName: 'database-backup',
      state: 'stale',
      available: false,
      reasonCode: '备份已 3 天没跑',
      updatedAt: '2026-10-20T11:00:00+00:00'
    }

    const alerting = mountPage({ status: { ...status, components: [...status.components, broken] } })
    expect(alerting.get('[data-testid="backup-stale-banner"]').text()).toContain('备份已 3 天没跑')
    expect(alerting.get('[data-testid="backup-stale-banner"]').attributes('role')).toBe('alert')

    const healthy = mountPage({
      status: { ...status, components: [...status.components, { ...broken, state: 'healthy', available: true, reasonCode: undefined }] }
    })
    expect(healthy.find('[data-testid="backup-stale-banner"]').exists()).toBe(false)
  })

  it('在紧凑状态行中保留权限模式与拓扑轨线节点', () => {
    const wrapper = mountPage({ mode: 'admin' })
    const row = wrapper.get('[data-testid="overview-status-row"]')
    expect(row.get('[data-testid="mode-badge"]').text()).toBe('管理员模式')
    expect(row.find('[data-testid="disable-admin"]').exists()).toBe(true)
    expect(row.find('[data-testid="refresh"]').exists()).toBe(true)

    const line = wrapper.get('[data-testid="overview-signal-line"]')
    expect(line.text()).toContain('控制中枢')
    expect(line.text()).toContain('已就绪')
    expect(line.text()).toContain('消息通道')
    expect(line.text()).toContain('数据库热备')
    expect(line.text()).toContain('插件与模型')
  })
})
