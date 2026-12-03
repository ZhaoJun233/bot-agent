# examples/scenarios —— 三套无密钥合成场景配置

[English](README.en.md) | 简体中文

这三份 JSON 提供按需参与、资料讨论与多人交流三套无密钥合成场景预设，**不包含任何密钥、真实群号、真实域名或 IP**，可以直接对照在 `/web/` 管理控制台的「系统配置」中配置，或通过 ZBA 控制面提交。

| 文件 | 场景 | 演示能力 |
| :--- | :--- | :--- |
| `on-demand.json` | 按需参与 | 仅在明确被 `@` / 被回复时响应；工具面收紧至最小范围 |
| `research.json` | 资料讨论 | 允许受限的网络搜索与网页正文读取（单轮预算受控） |
| `social.json` | 多人交流 | 允许有限度参与与额外动作，并开启**人工审批**（涵盖 `demo.echo` 演示工具与已纳入审批列表的写工具，ADR-0007） |

## 使用示例（ZBA v1）

旧版 `POST /api/settings` 已随 Stage 6B 退役。管理端写操作请通过 Web 控制台 `/web/` 或使用管理员 Bearer 令牌调用 `POST /zba/v1/configuration/save`（需先经 `POST /zba/v1/configuration/read` 获取当前期望版本号并附带唯一幂等键）。`_comment` / `_howToApply` 为文档说明字段，提交时可忽略或移除。

**恢复默认**：在 Web 控制台清空 `scenarioPreset` 并关闭 `enableApprovals` 后保存即可。

## 演示边界

- 全程仅使用合成数据（Mock LLM + 模拟协议端），不连接真实 QQ、模型网关或生产凭据。
- 场景预设**只收紧、不放宽**：不会打开全局或平台策略已关闭的能力；未知预设名按最低权限 Fail-Closed 处理。
- 开启 `enableApprovals` 仅允许具备授权身份的管理员按一次性票据批准受控审批工具；未授权高危能力保持禁用。
