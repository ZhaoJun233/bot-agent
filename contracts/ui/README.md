# UI 契约（`contracts/ui`）

本目录集中存放管理控制台与插件界面复用的共享前端契约与呈现/配额声明，不包含宿主业务实现：

- **UI 桥接与组件约定**（`PluginUiBridge`）：`ManagementDialog`、`ErrorNotice`、`PluginSwitch`、`operations` 状态管理及草稿离页保护 `protectDraft`，绑定同源 Vue 运行时。
- **独立插件呈现与共享类型**：`presentations/`（内置系统包声明式呈现在 `contracts/ui/presentations/`）与 `quotas/`（供 `preset.feature.token-quota` 沙箱 UI 与控制台共用的配额类型定义）。
- **运行时沙箱 UI（已落地）**：官方市场功能插件（如 `stickers`、`token-quota`、`scheduler`、`personal-todo`）的前端静态资源打包在各自插件包 `web/` 目录下，经由 `POST /zba/v1/plugins/{id}/ui/sessions` 签发短效只读票据并在严格 CSP（`origin === "null"`）的 `iframe` 内按 SHA-256 摘要校验提供（`GET /zba/v1/plugins/{id}/ui/{sha256}/{ticket}/{*asset}`），与宿主 Bearer 令牌及 DOM 严格隔离。
