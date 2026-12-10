# ADR-0017：彻底清理兼容旧名、启动期 Fail-Closed 守卫与归零重发 `v0.1.0`

- **状态与关联组件**：已立项待分阶段实施（`legacy-name-cleanup-20261208` Phase 0–6，Q1–Q8 全量校准）；严守 [Baseline.cs](../../tests/BotAgent.ArchitectureProbe/Baseline.cs) 棘轮只降不升原则与 `bot-host` 生产拓扑 `qqchat-napcat` 零触碰红线。
- **关联**：[migrate-env-to-botagent.py](../../tools/migrate-env-to-botagent.py)、[EnvironmentSelector.cs](../../src/BotAgent.Core/Domain/Configuration/EnvironmentSelector.cs)、[ReplyAuditRules.cs](../../src/BotAgent.Core/Domain/Rendering/ReplyAuditRules.cs)、[ResearchSettings.cs](../../contracts/plugin/ResearchSettings.cs)、[AppPaths.cs](../../src/BotAgent.Storage/AppPaths.cs)、[AppDatabase.cs](../../src/BotAgent.Storage/AppDatabase.cs)、[LogRotation.cs](../../src/BotAgent.Headless/Services/LogRotation.cs)、[PluginPackageValidation.cs](../../src/BotAgent.Headless/Adapters/Plugins/PluginPackageValidation.cs)、[ReleaseVersions.cs](../../tests/BotAgent.ArchitectureProbe/ReleaseVersions.cs)、[Directory.Build.props](../../Directory.Build.props)。

---

## 1. 背景与问题

N1 阶段虽然建立了 `BOTAGENT_*` 规范名与 `botagent.db`，但主仓、契约、插件 SDK、测试套件与运维模板仍保留了大量旧名双轨兼容：

1. **环境变量双轨与缺口并存**：`src/ + contracts/ + packages/ + tools/` 中共有 149 个运行期 `QQCHAT_*` 变量，其中仅 39 个具备 `BOTAGENT_*` 对偶规范名（另含 2 个重复别名 `QQCHAT_ONEBOT_ADDRESS` / `QQCHAT_QUICK_LOGIN_UIN`），尚有 108 个配置与研究变量无对应 `BOTAGENT_*` 规范名；同时存在 4 个源码 0 引用的死变量（`DISABLE_PANEL_AUTH`、`TLS_CERT`、`TLS_KEY`、`AGENT_TARGET`）与 4 个测试/工具环境变量。
2. **文件与持久化凭据旧名残留**：日志活跃文件名仍为 `logs/qqchat.log`（归档 `qqchat-*.log*`），每日热备仍为 `qqchat_daily_*.db`，数据库启动兜底仍识别 `qqchat.db`，`model_providers.secret_key_ref` 持久化值仍存在 `"env:QQCHAT_API_KEY"`。
3. **跨仓版本与旧发行记录清理需求**：计划将宿主与官方插件市场同步归零重发为 **`v0.1.0`** 并移除历史 Release/Tag/GHCR 旧版本标签；而 `ReleaseVersions.ReadCore` 强制三段式语义版本号，`PluginPackageValidation.IsCompatible` 强制校验 `MinimumHostVersion <= HostVersion`，双仓版本号与插件兼容基线必须同步对齐。

---

## 2. 决策摘要与不变量

1. **破坏性退役 149 个旧环境变量与旧文件名 + 启动期 Fail-Closed 守卫（Q1 / Q2 / Q8）**：
   - Phase 1 补齐 108 个缺失 `BOTAGENT_*` 规范名（保留 `BOTAGENT_QQ_ONEBOT_PROTOCOL` / `BOTAGENT_QQ_ONEBOT_URL` / `BOTAGENT_QQ_ONEBOT_TOKEN` / `BOTAGENT_QQ_UIN` 的领域前缀）及对应 `_FILE` 密钥文件变体；Phase 2 彻底切除全部 39 个旧别名与 2 个重复旧别名读取，并将原 `EnvironmentAliases.cs` 重构为纯通用多候选取值工具 [EnvironmentSelector.cs](../../src/BotAgent.Core/Domain/Configuration/EnvironmentSelector.cs)。
   - **保留生态通用变量（Q8）**：`OPENAI_API_KEY`、`OPENAI_BASE_URL`、`OPENAI_MODEL`、`HEALTH_PORT` 保持通用回退语义不变；删除 `.env.example` / `start.sh` / `tools/gencert.sh` / `docker-compose.yml` / 集成测试中的 4 个死变量。
   - **启动期 Fail-Closed 拒启（Q2）**：宿主最早期启动阶段扫描进程环境中任意 `QQCHAT_*` 键，以及解析数据目录下孤立存在的 `data/qqchat.db`（同目录无 `botagent.db`）；一旦命中，输出精确「旧名 → 规范名」修复清单及 `tools/migrate-env-to-botagent.py` 用法，并以非 `0` 退出码中止启动（严禁回显密钥值）。
   - **日志与热备统一切名及旧归档清扫（Q8）**：活跃日志与轮转改为 `botagent.log` / `botagent-YYYY-MM-DD.log(.gz)`，每日热备改为 `botagent_daily_*.db`，唯一认 `botagent.db`；轮转与备份清理循环继续顺带清扫超期历史 `qqchat-*.log*` 与 `qqchat_daily_*.db`。
   - **离线迁移与预检工具**：新增 [migrate-env-to-botagent.py](../../tools/migrate-env-to-botagent.py)，基于全量映射表支持 `--dry-run` / `--in-place`，写入 `.bak-<UTC>` 备份、严格维持 POSIX `0600` 权限、对未知 `QQCHAT_*` 或同目标冲突值 Fail-Closed 拒绝写入，并检查 `data/qqchat.db` 与 `logs/qqchat.log` 状态（全程绝不输出任何配置值或密钥明文）。
2. **Tier B 不可破坏的永久/兼容边界（及 Tier C / D 隔离）**：
   - **外部平台协议与真实 QQ 领域标识**：绝不修改腾讯官方协议头 `Authorization: QQBot {token}`，保留 `qq.private`、`qq.official`、`platform-qq-*`、`QqOfficialDriver`、`QqPrivateDriver`、`QqFaceCatalog`、`QqActionCatalog` 与 `BOTAGENT_QQ_*`。
   - **出站 DLP 黑名单**：[ReplyAuditRules.cs](../../src/BotAgent.Core/Domain/Rendering/ReplyAuditRules.cs) `LocalPathMarkers` 永久保留 `"/opt/qqchat"`、`"qqchat.db"`、`"qqchat.log"`、`"/host/qqchat"` 等旧指纹，并增补 `"/opt/botagent"`、`"/host/botagent"`。
   - **历史存量数据与 SPI 兼容层不动（Q3）**：`LegacyJsonImporter`、`LegacyAgentSessionImporter`、`LegacyQuotaReceiptRecovery`、`LegacyProfileScopeKey`、前端 `accountScope: 'legacy'`、`LegacyPluginConfigurationFields`、`ResearchSettings.LegacyIds`、`PluginStateCompatibility`、`src/web/src/api/compat.ts` 与测试环境清洗正则中的 `QQCHAT_` 前缀全部保留。
   - **Tier C 生产拓扑参数化（Q5）**：仓库模板默认切为 `botagent-*` / `/opt/botagent`，部署控制面与 `tools/deploy-remote.py` 支持显式参数覆盖以适配 `bot-host` 现有 `/opt/qqchat`、`qqchat-bot` 与双网络，`qqchat-napcat` 容器零触碰。
   - **Tier D C# 内部旧类型名重命名**：`IQqChatSource`、`QqChatMessage`、`QqChatSourcePlatformAdapter`、`IQqMessageSender`、`QqPokeEvent`、`QqRecallEvent` 统一放入 **Phase 5** 独立纯重构批次（`contracts/*` 与插件仓 0 引用，不破坏 SPI 2.0 ABI）。
3. **SQLite Schema `v19 → v20` 原地迁名与双仓 `ResearchSettings.cs` 同步（Q1 / Q4）**：
   - Phase 1 新增版本化迁移脚本 `src/BotAgent.Storage/Schema/host.naming.19-20.up.sql`（登记于 `Baseline.cs` `SchemaSqlOwners` 与 `SqlLiteralTotal`），将 `model_providers.secret_key_ref` 中的 `'env:QQCHAT_API_KEY'` 原地更新为 `'env:BOTAGENT_API_KEY'`；同步切换 Store / Planner / CompositionRoot 及 `ConfigurationContractTests`（`"env:BOTAGENT_API_KEY"` 为唯一合法环境凭据引用，`"env:QQCHAT_API_KEY"` 移入负向拒收用例）。
   - 主仓 [ResearchSettings.cs](../../contracts/plugin/ResearchSettings.cs) 与官方插件仓 `sdk/contracts/plugin/ResearchSettings.cs` 同步将 10 个 `EnvironmentName` 切换为 `BOTAGENT_*`，保持 SPI `2.0.0` 公共签名、ABI 与 `LegacyIds` 不变。
4. **双仓历史 Release / Tag / GHCR 归零重发 `v0.1.0`（Q6 / Q7）**：
   - 保留完整 Git 提交历史（绝不 `git push --force` 改写 `main`/`dev`），在显式清单确认后清理主仓历史 10 个 Release/Tag 与旧 GHCR 版本标签、清理插件仓历史 `1.1.x` / `2.0.x` 插件 Release/Tag。
   - 宿主 [Directory.Build.props](../../Directory.Build.props) 设为 `<Version>0.1.0</Version>`（遵循 [ReleaseVersions.cs](../../tests/BotAgent.ArchitectureProbe/ReleaseVersions.cs) 三段式校验），重写 `CHANGELOG.md` 从 `v0.1.0` 起步，主仓 4 处测试夹具与插件仓 13 枚官方插件/示例插件同步设为 `Version = "0.1.0"` 与 `MinimumHostVersion = "0.1.0"`；7 个 `contracts/*` 继续保持 `2.0.0`，9 个内置 `packages/*` 继续保持 `1.0.0`。

---

## 3. 不可破坏的语义与守护探针

- **Phase 3 门禁口径**：扫描 Git 跟踪文本；[证据表](../../tests/BotAgent.ArchitectureProbe/retired-naming-evidence.tsv)按路径和命中行内容摘要固定 DLP、历史来源、拒启与清洗反例。离线迁移工具的输入对照表也按行固定，不豁免整文件。部署工具读活动库和日志，不属于历史例外；宿主版本兼容测试须区分不可安装的真实旧包与仅限本地的合成清单。
- **Phase 0 迁移工具单测**：`tests/BotAgent.ServerFilesProbe/test_migrate_env_to_botagent.py` 守护 149 项运行期变量 + 4 项工具变量 + 8 项死变量别名全覆盖、`_FILE` 变体转换、同值去重与冲突 Fail-Closed、未知 `QQCHAT_*` Fail-Closed、`.bak-*` 备份、零明文回显及孤立 `qqchat.db` / `qqchat.log` 预检。
- **Phase 1–3 专项探针与零回流门禁**：`BotAgent.ArchitectureProbe` 新增全仓跟踪文件（除 DLP、`Schema` 迁名来源、启动 Fail-Closed 守卫及测试清洗正则白名单外）`QQCHAT_*` / `qqchat.db` / `qqchat.log` / `env:QQCHAT_API_KEY` 零回流门禁与 `v0.1.0` 版本校验；`BotAgent.ReviewRemediationProbe` 守护 `SchemaSourceTests`、`ConfigurationContractTests` 与启动 Fail-Closed 拒启回归；`BotAgent.PluginMarketProbe` 守护 10 项 `BOTAGENT_*` 联网设置契约。

---

## 4. 明确不做的事项

- 绝不强推或重写 `main`/`dev` Git 提交历史；绝不触碰、重启或双开 `bot-host` 上的 `qqchat-napcat` 容器；绝不改变宿主容器非特权运行 UID `10001`。
- 绝不降级或移除 `ReplyAuditRules` 路径黑名单、`NuGetAudit`、`Baseline.cs` 棘轮或 `github/audit-desense.py` 检查规则；绝不在任何日志、异常或迁移输出中回显密钥或 `.env` 原值。
- 绝不删除 Tier B 明确保留的历史数据导入器与 SPI 2.0 兼容层。
