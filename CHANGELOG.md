# 变更日志

宿主版本以 [Directory.Build.props](Directory.Build.props) 为准。从 `v0.1.0` 开始记录新的发行序列；过往提交历史保留。

## [Unreleased]

## [0.1.0] - 待发布

- 宿主配置统一使用 `BOTAGENT_*`；模型和健康端口仍支持既有生态变量。旧配置会在启动前被拒绝，请先用[离线迁移工具](tools/migrate-env-to-botagent.py)预检 `.env` 与数据目录。
- `botagent.db` 是唯一活动库。SQLite v20 原地迁移模型环境凭据引用。活动日志改为 `botagent.log`，每日快照采用 `botagent_daily_*.db`；超期历史归档继续按保留策略清理。
- 宿主发行版本与插件契约独立：七个 SPI 契约保持 `2.0.0`，九个内置包保持 `1.0.0`。升级前检查已安装插件的最低宿主版本，同窗切换兼容包，详见 [ADR-0017](docs/decisions/0017-legacy-naming-retirement.md)。
