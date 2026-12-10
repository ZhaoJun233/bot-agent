# BotAgent {{TAG}}：Linux x64 + Docker

下载本版本全部七个附件（三个 `.tar.gz`：`linux-x64`、`web`、`plugin-sdk`，以及 `Dockerfile.app.txt`、`BUILD-INFO.json`、`INSTALL.md` 和 `SHA256SUMS.txt`）到同一目录，先校验完整性：

```sh
sha256sum -c SHA256SUMS.txt
cp Dockerfile.app.txt Dockerfile.app
cp botagent-{{TAG}}-linux-x64.tar.gz app.tar.gz
docker build -f Dockerfile.app -t botagent-agent:{{VERSION}} .
```

后端包为依赖 .NET 10 运行时的 `linux-x64` 产物；`Dockerfile.app` 已固定运行时镜像，服务器不编译源码。Web 包需由独立的静态 Web 服务（例如 Caddy）在 `/web/` 提供，不会自动打入后端镜像。

## 裸宿主与官方插件市场

- 本版本宿主内置 `9` 个 `system.*` 核心与平台包及 `7` 个 `contracts/*` 工程（SPI 2.0）。
- 全新初始化的裸宿主默认预装 `0` 个功能插件，且启动阶段**不会**自动联网下载外部插件包。
- 13 项对话功能插件（`preset.feature.*`）由官方插件市场仓库 `ZhaoJun233/bot-agent-plugins` 单独分发。只安装清单声明兼容当前宿主版本的包；SPI `2.0.0` 不代表任意旧包均可安装。详见[宿主分发架构](https://github.com/{{REPO}}/blob/{{TAG}}/docs/architecture/host-plugin-distribution.md)。

## 首次安装

准备权限为 `600` 的本地 `botagent.env`，填写 `BOTAGENT_API_KEY`、`BOTAGENT_BASE_URL`、`BOTAGENT_MODEL`、初始化密码种子 `BOTAGENT_PANEL_PASSWORD`（用于控制非回环监听与 `/status` 凭据，旧 `/api/auth/*` 接口已退役），以及独立的 `BOTAGENT_ZBA_TOKEN` / `BOTAGENT_ZBA_READ_TOKEN`。密码和令牌需自行生成且仅在部署环境配置；未设置对应凭据或模型配置缺失时按宿主安全边界受限/终止启动，完整字段说明见下方指南。

```sh
mkdir -p runtime
docker run -d --name botagent-bot --restart unless-stopped \
  --env-file botagent.env \
  -e BOTAGENT_DATA_DIR=/data \
  -e BOTAGENT_HEALTH_PORT=8080 -e BOTAGENT_HEALTH_BIND=+ \
  -p 127.0.0.1:8080:8080 -v "$PWD/runtime:/data" botagent-agent:{{VERSION}}
curl -fsS http://127.0.0.1:8080/healthz
```

`/healthz` 应显示 `version={{VERSION}}`。平台尚未连接时 `/readyz` 返回 `503`；完成平台连接后按就绪语义检查。Web 包解压到独立静态目录后，需保留按 `/web/` 与 `/zba/v1/*` 划分的鉴权与 `Cache-Control` 策略。

完整首次安装指南：[Linux Docker 首次安装](https://github.com/{{REPO}}/blob/{{TAG}}/docs/operations/linux-docker-first-run.md)。

独立 `docker run` 不由 Compose 部署器接管。已有 Compose 安装保留原拓扑，部署与回滚均显式传入同一组 `--app-dir`、`--app-container`、`--napcat-container`、`--compose-project`、`--compose-service` 和 `--image-repository`；服务键不等于容器名。旧环境注入不能原样用于新宿主：在独立私有目录准备候选，勿预先修改活动 `.env`、Compose 或插件。脚本只重建应用，协议端只核验身份。

## 既有实例升级与回退

升级前务必同时保留：旧容器镜像回滚点（`botagent-agent:prev`）、SQLite 一致性快照（`VACUUM INTO` 备份 `data/botagent.db`）、插件目录快照（`data/plugins/`）以及旧 Web 静态资源备份。流程遵循[发布检查单](https://github.com/{{REPO}}/blob/{{TAG}}/docs/operations/release-checklist.md)。

- 宿主 SQLite `user_version` 为 `20`。从 `19` 升级时由宿主迁移持久化凭据引用；部署工具只选取 `botagent.db`。
- 在隔离机器（Python 3.12+、PyYAML 6）用 `python3 tools/prepare-deployment-config.py OLD_APP NEW_STAGE --service APP_SERVICE` 从旧配置副本生成 `.env` 和 Compose。仅改应用环境映射；空旧值可由迁移后的规范值补齐，非空生效值冲突、未知键等都应人工核实。不要把该目录纳入发布附件。
- 在 `NEW_STAGE/plugins/<id>/` 置备经核验的 13 枚本版官方包的完整有效 `installed.json`（只含当前 active 代际，不含 pending）及 `releases/<version>-<sha256>.zip`。不能用测试夹具代替发行包。`tools/deploy-remote.py deploy --scope all --transition-dir NEW_STAGE ...` 在应用仍运行时比较新旧 Compose 全模型和当前容器环境，拒绝应用环境以外的变化；旧配置、旧包、开关、镜像、库和 Web 与同一回滚点绑定后才切换。只回退 Web 或后端不适用于此类升级。
- 既有安装必须先备份数据库、插件目录及配置，再在同一停写窗口安装兼容插件并通过离线预检。回退按[回滚预案](https://github.com/{{REPO}}/blob/{{TAG}}/docs/operations/rollback-playbook.md)使用同一时间戳恢复应用、数据库、插件与 Web，不得只替换镜像。
- 基础 `Dockerfile.app` 不包含 Python 解释器；使用 Python 扩展时需另行提供可信解释器并将 `BOTAGENT_PYTHON_EXECUTABLE` 设置为容器内绝对路径，详见[Python Worker 协议](https://github.com/{{REPO}}/blob/{{TAG}}/docs/python-worker-protocol.md)。
- 合成回归与固定夹具测试结论不代表实际生产环境或真实外部平台凭据下的行为承诺。
