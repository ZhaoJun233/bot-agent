# 发版与 CD 操作检查单（Release Checklist）

本检查单定义 `ZhaoJun233/bot-agent` 的正式版本发布、GHCR 容器镜像交付、受控生产部署与紧急回退标准流程。

---

## 1. 发版前本地准备

1. **版本单一真源**：仅在 [Directory.Build.props](../../Directory.Build.props) 更新 `<Version>X.Y.Z</Version>`（禁止在子工程 `.csproj` 写死 `<Version>`）。
2. **更新变更日志**：在 [CHANGELOG.md](../../CHANGELOG.md) 将 `## [Unreleased]` 整理为 `## [X.Y.Z] - YYYY-MM-DD`，保留新的空 `## [Unreleased]` 段。
3. **本地门禁全绿**：
   - `dotnet build src/BotAgent.Headless/BotAgent.Headless.csproj -c Release`
   - `dotnet run --project tests/BotAgent.ArchitectureProbe/BotAgent.ArchitectureProbe.csproj -c Release`
   - `python tests/BotAgent.ServerFilesProbe/test_server_files.py` 与 `python tests/BotAgent.ServerFilesProbe/test_cd_pipeline.py`
   - `src/web` 下执行 `npm run typecheck`、`npm run test:unit`、`npm run build`
4. **本地提交并脱敏推送至公开 `dev`**：在工作区验证两套脱敏审计的候选清单、摘要与读取数一致，再经 `push-desensitized.py --branch dev` 推送。同一提交和分支的 CI run/attempt 必须实际成功完成 13 个作业（含三个 WebKit 分片及汇总）；缺失、跳过、旧 attempt 或仅检查汇总均不能用于发布。

---

## 2. 合并 `main` 与触发自动 CD 发版

1. 在公开仓发起 `dev -> main` PR，确认 `CI` 必需检查全绿并完成 Squash 合并。
2. 基于 `main` 最新提交打附注 Tag 并推送：
   ```sh
   git fetch origin main
   git tag -a vX.Y.Z origin/main -m "BotAgent vX.Y.Z"
   git push origin vX.Y.Z
   ```
3. **CD 流水线（[.github/workflows/cd.yml](../../.github/workflows/cd.yml)）自动执行**：
   - `verify-ci-gate`：先核对标签指向的提交在 `main` 历史中，再核验同仓、同标签、同 SHA 的最新 push CI 及其最新 attempt，13 个具名作业和所有额外作业均须成功；
   - `build-artifacts`：调用 [build/package-release.py](../../build/package-release.py) 生成 **7 件套**资产包，并使用 [Dockerfile.app](../../Dockerfile.app) 启动容器执行 `/healthz` 冒烟验证；
   - `publish-release`：在 `release` Environment 发布 GitHub Release（`botagent-vX.Y.Z-linux-x64.tar.gz`、`botagent-vX.Y.Z-web.tar.gz`、`botagent-vX.Y.Z-plugin-sdk.tar.gz`、`Dockerfile.app.txt`、`INSTALL.md`、`BUILD-INFO.json`、`SHA256SUMS.txt`）。无论新建还是已存在，均重下载并与构建作业独立传递的回执摘要核对。校验文件集合、七个 SHA-256、六行校验表、版本、标签、提交、源码树、包清单、仓库及预发布状态。拒绝覆盖已有发行；
   - `publish-ghcr`：构建并推送 `ghcr.io/zhaojun233/bot-agent:X.Y.Z`、`:sha-<short>`（正式版同步更新 `:X.Y`、`:latest`），镜像标签绑定提交、版本和七件套摘要。

---

## 3. 生产部署审批与手动热修/回滚

| 事件与来源 | 允许动作 | 生产条件 |
| --- | --- | --- |
| 稳定版本标签 push | 打包、冒烟、Release 回读和 GHCR 推送 | 四个上游作业成功后申请 `production` 审批，范围 `all` |
| 预发布标签 push | 发布预发行和版本镜像 | 不部署 |
| 手动 `build-only`（默认） | `main`、`dev`、`Zhaodev` 或版本标签，只允许 `scope=all`，核验 CI、构建、冒烟及保存工件 | 无发布、无部署 |
| 手动 `deploy` | 仅已验证的稳定标签。重建后只读核验已发布七件套、GHCR 版本镜像的提交、版本和资产摘要 | 证据完整后申请 `production` 审批 |
| 手动 `rollback` | 仅受保护的 `main`，使用该提交的已审工具，必填有效 UTC `rollback_stamp`，如 `20261126T065246Z` | 免构建和发布，仍须 `production` 审批及回滚点验证 |

手动部署与回滚可选 `all`、`backend`、`web`。其他动作不得携带 stamp。手动 `publish_ghcr=true` 一律拒绝，手动镜像写入须另行审批和设计。保持 `release` 与 `production` 分离，生产并发串行，拒绝审批时不得执行生产步骤。

在独立复审的干净目标提交执行 `python -c "import sys; sys.path.insert(0, 'build'); import release_evidence as e; print(e.approval())"`。核对 CI 运行后，将该次审批摘要配置为仓库变量 `CD_APPROVED_DEPLOYMENT_SHA256`。摘要绑定完整提交、源码树、宿主版本和四个工具（部署、回滚点、卷及 Web 校验）的 SHA-256，独立于公开七件套。部署和回滚均校验当前目标提交，受保护 `main` 回滚须单独核对对应提交。缺失、仅有工具摘要、同树不同提交或工作区有改动均停止。勿移动旧标签或重发同版本。

上线后核对 `deploy-receipt` 的脱敏状态、版本和摘要，按[运维排障手册](runbook.md)巡检健康、就绪、静态资源、303/404 和脱敏错误计数。

---

## 4. `production` Environment Secrets 清单

为保证公开仓库 Actions 日志零泄露，所有生产连接与站点参数必须存入 `production` Environment Secrets（严禁写入 Variables 或代码仓库）：

| Secret 名称 | 必需 | 说明（示例占位） |
| :--- | :---: | :--- |
| `DEPLOY_SSH_HOST` | 是 | 目标主机 IP 或域名（如 `203.0.113.10`） |
| `DEPLOY_SSH_USER` | 是 | SSH 登录用户名（具备免密 `sudo` 权限，如 `deploy`） |
| `DEPLOY_SSH_KEY` | 是 | SSH 私钥 PEM 原文 |
| `DEPLOY_SITE_HOST` | `web`/`all` 是 | Caddy 静态站点校验 `Host`（如 `panel.example.com`） |
| `DEPLOY_SSH_PORT` | 否 | SSH 端口，缺省 `22` |
| `DEPLOY_SSH_KNOWN_HOSTS` | 否 | 目标主机公钥指纹行（配置后启用严格主机指纹校验） |
| `DEPLOY_SSH_PROXY_JUMP` | 否 | 可选 SSH 跳板机（`user@bastion.example.com`） |
| `DEPLOY_SSH_PROXY_KEY` | 否 | 可选跳板机专用私钥（缺省复用 `DEPLOY_SSH_KEY`） |
| `DEPLOY_APP_DIR` | 否 | 后端部署根目录，缺省 `/opt/botagent` |
| `DEPLOY_DATA_DIR` | 否 | `/data` 对应的宿主机绑定源，缺省为应用目录下的 `data`，须与 Compose 和运行挂载一致 |
| `DEPLOY_WEB_DIR` | 否 | 前端静态目录，缺省 `/var/www/botagent-web` |
| `DEPLOY_APP_CONTAINER` / `DEPLOY_NAPCAT_CONTAINER` | 否 | 应用与只读核验的协议端，默认 `botagent-bot` / `botagent-napcat`，两者必须不同 |
| `DEPLOY_COMPOSE_PROJECT` / `DEPLOY_COMPOSE_SERVICE` | 否 | 现有项目名与应用服务键，默认均为 `botagent` |
| `DEPLOY_IMAGE_REPOSITORY` | 否 | 本地应用镜像仓库，不含标签，默认 `botagent-agent` |

部署和回滚共用这些参数。已有部署保留自己的 Compose 文件、服务键与网络；显式参数、渲染后的容器名与镜像、已运行应用的 Compose 标签必须相符。只重建应用服务，不拉取镜像、不启动依赖；协议端仅核验名称、ID、启动时间和重启计数。面板内的对应变量与宿主机、容器内挂载路径见 [.env.example](../../.env.example)。

应用目录、两个容器、项目、服务和镜像仓库使用整组默认值或整组覆盖。常规 CD 只接受容器内 `/data/data/botagent.db` 及 `/data/data/plugins`，运行库、冷备与恢复记录均须为 schema 20。平铺、混合布局、其他 schema、特殊迁移、属主变更及格式 3 恢复转独立审批的本机入口。格式 2 校验拓扑、数据根、镜像、文件、插件、数据库及相应 Web 绑定。后端停机前记录原宿主版本，恢复后必须匹配。后端保留点保护同一时间戳的前端快照，淘汰时成对清理。单独 Web 点须有绑定摘要。旧点缺少版本或绑定信息时停下单独复核。全量部署先备份前端并创建后端冷备，通过预检和健康检查后才切换 Web。
