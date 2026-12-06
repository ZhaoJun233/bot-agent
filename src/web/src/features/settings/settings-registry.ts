import type { ZbaStatus } from '../../api/zba'
import { isSettingsSectionId, type SettingsSectionId } from '../../shared/router/hash-route'
import type { AppIconName } from '../../shared/ui/AppIcon.vue'

export type SettingsGroupId = 'hub' | 'model-ext' | 'automation' | 'observability'

export interface SettingsSectionMeta {
  readonly id: SettingsSectionId
  readonly groupId: SettingsGroupId
  readonly groupLabel: string
  readonly title: string
  readonly icon: AppIconName
  readonly summary: string
  readonly tips: readonly string[]
}

export interface SettingsGroupMeta {
  readonly id: SettingsGroupId
  readonly label: string
  readonly sections: readonly SettingsSectionMeta[]
}

const SECTION_LIST: readonly SettingsSectionMeta[] = [
  {
    id: 'overview',
    groupId: 'hub',
    groupLabel: '中枢与通道',
    title: '系统概览',
    icon: 'overview',
    summary: '查看运行健康状态、备份告警与组件在线情况，点击任意异常项可直达对应设置子页排查。',
    tips: [
      '顶部状态摘要展示总体健康结论与数据库热备告警。',
      '点击组件在线表中的条目可直接跳转至对应的模型供应商、消息通道或插件页面。',
      '可通过右上角切换按钮随时进入或退出管理员模式。',
    ],
  },
  {
    id: 'platforms',
    groupId: 'hub',
    groupLabel: '中枢与通道',
    title: 'Bot 与消息通道',
    icon: 'platform',
    summary: '管理 QQ 私域、QQ 官方开放平台、飞书与本地调试通道的驱动启停、接入凭据与访问策略。',
    tips: [
      '每张通道卡片汇总展示驱动状态、运行启停与底层驱动包版本。',
      '点击「接入与策略」编辑白名单/黑名单、动作规则与平台凭据。',
      'QQ 官方开放平台通道提供专属消息能力与限制视图。',
    ],
  },
  {
    id: 'providers',
    groupId: 'model-ext',
    groupLabel: '模型与扩展',
    title: '模型供应商',
    icon: 'provider',
    summary: '集中管理 OpenAI / Anthropic / Gemini 等模型供应商、默认主/快模型路由及连通测试。',
    tips: [
      '通过品牌预设创建供应商后建议先测连再启用。',
      '在「路由与采样参数」中调整主模型、快速回复模型与采样配置。',
      '供应商凭据只写不回显。',
    ],
  },
  {
    id: 'execution-nodes',
    groupId: 'model-ext',
    groupLabel: '模型与扩展',
    title: '执行节点',
    icon: 'cpu',
    summary: '管理受控远端 ExecutionNode 节点连接状态、一次性配对凭据、API 放行与节点急停。',
    tips: [
      '只读模式下可安全查看节点在线态、TargetEpoch 与 ActiveGrants，写操作已锁定。',
      '一次性配对码与 ServerPinSha256 仅在弹窗内短时展示，关窗、切页、降级或锁屏即清零。',
      '「全局急停 KillAll」需显式勾选确认后生效，会立即吊销全部节点授权。',
    ],
  },
  {
    id: 'plugins',
    groupId: 'model-ext',
    groupLabel: '模型与扩展',
    title: '插件中心',
    icon: 'plugin',
    summary: '管理功能插件启停、配置参数、受控沙箱界面及官方市场与仓库导入。',
    tips: [
      '可在「已安装插件」「插件市场」「仓库与导入」之间无缝切换。',
      '声明了沙箱界面的插件（origin === "null" 隔离）可从卡片直接打开。',
      '系统底层引擎包统一收口在「系统与安全配置」的高级分页内。',
    ],
  },
  {
    id: 'configuration',
    groupId: 'model-ext',
    groupLabel: '模型与扩展',
    title: '系统与安全配置',
    icon: 'config',
    summary: '管理基础行为与人设、对话编排、统一记忆治理、MCP、RBAC 权限、健康日报与核心系统包。',
    tips: [
      '通过左侧分区切换配置域，所有修改先进入本地草稿，切换离开会触发未保存提示。',
      '保存栏支持先「校验」再「保存」，字段问题会直接定位到对应输入框下方。',
      '「高级与系统包」汇总展示 system.* 核心引擎包版本与需重启提示。',
    ],
  },
  {
    id: 'personal',
    groupId: 'automation',
    groupLabel: '自动化与个人',
    title: '自动化与个人',
    icon: 'spark',
    summary: '管理个人待办（级联提醒）、定时任务与 Wake 外部唤醒端点、ADR-0006 跨端身份开关及快速文档问答。',
    tips: [
      'Wake 外部唤醒端点仅在管理员模式下加载与管理，一次性 Secret 关窗即清零。',
      '带截止时间的个人待办会自动挂接一次性定时提醒，完成或删除时自动级联取消。',
      '跨平台本人身份关联默认关闭，仅共享显式勾选的个人数据，不涉及群聊正文。',
    ],
  },
  {
    id: 'tasks',
    groupId: 'observability',
    groupLabel: '运行与观测',
    title: 'Agent 任务',
    icon: 'tasks',
    summary: '提交后台 Agent 任务、处理全量待审批工具队列，并在右侧抽屉查看任务结果摘要。',
    tips: [
      '待审批队列显示工具摘要与剩余有效期，决定后立即同步状态。',
      '同一幂等键提交不会重复执行；低频操作键核对收敛在页头工具入口。',
    ],
  },
  {
    id: 'traces',
    groupId: 'observability',
    groupLabel: '运行与观测',
    title: '轨迹与缓存',
    icon: 'traces',
    summary: '只读观测最近轮次的耗时、token 用量、缓存命中率与节点耗时明细（不含会话正文）。',
    tips: [
      '点击任意轮次可展开节点级耗时、工具调用计数与状态分布。',
      '仅展示形状指标，绝不包含会话原文或工具载荷。',
    ],
  },
  {
    id: 'logs',
    groupId: 'observability',
    groupLabel: '运行与观测',
    title: '运行日志',
    icon: 'logs',
    summary: '实时查看后端脱敏后的运行事件流，支持级别与来源筛选、自动换行和视口安全复制。',
    tips: [
      '切离此页或隐藏浏览器标签页时会自动暂停轮询并中止在途请求。',
      '所有文本已在服务端经过脱敏处理，不回传聊天正文或凭据原文。',
    ],
  },
]

const GROUP_DEFS: ReadonlyArray<{ id: SettingsGroupId; label: string }> = [
  { id: 'hub', label: '中枢与通道' },
  { id: 'model-ext', label: '模型与扩展' },
  { id: 'automation', label: '自动化与个人' },
  { id: 'observability', label: '运行与观测' },
]

export const SETTINGS_SECTIONS_META: readonly SettingsSectionMeta[] = SECTION_LIST

export const SETTINGS_GROUPS: readonly SettingsGroupMeta[] = GROUP_DEFS.map((group) => ({
  id: group.id,
  label: group.label,
  sections: SECTION_LIST.filter((sec) => sec.groupId === group.id),
}))

export const SETTINGS_SECTION_MAP: Readonly<Record<SettingsSectionId, SettingsSectionMeta>> =
  Object.fromEntries(SECTION_LIST.map((item) => [item.id, item])) as Record<SettingsSectionId, SettingsSectionMeta>

export function normalizeSettingsTarget(target: string): SettingsSectionId {
  if (target === 'capabilities') return 'plugins'
  if (target === 'workspace') return 'personal'
  if (isSettingsSectionId(target)) return target
  return 'overview'
}

export function alertDestinationForStatus(status: ZbaStatus | null): SettingsSectionId {
  if (!status || !Array.isArray(status.components)) return 'overview'
  const hasOfflineChannel = status.components.some(
    (c) => (c.kind === 'driver' || c.kind === 'platform') && !c.available
  )
  return hasOfflineChannel ? 'platforms' : 'overview'
}
