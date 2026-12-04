# examples/scenarios — Key-Free Synthetic Scenario Configurations

English | [简体中文](README.md)

These three JSON presets demonstrate on-demand participation, research discussion, and social conversation **without any API keys, real group IDs, domains, or IP addresses**. Apply their values in the `/web/` System Configuration view or via ZBA v1.

| File | Scenario | Behavior |
| :--- | :--- | :--- |
| `on-demand.json` | On-demand participation | Responds only when explicitly `@`-mentioned or replied to, with a minimal tool surface |
| `research.json` | Discussing material | Allows bounded web search and page-read tools with a per-turn step budget |
| `social.json` | Multi-person conversation | Allows limited participation and enables **human approval** (covering `demo.echo` as well as configured write-tool approvals per ADR-0007) |

## Usage (ZBA v1)

Legacy `POST /api/settings` was retired in Stage 6B. Use the `/web/` console or submit an admin-authenticated `POST /zba/v1/configuration/save` request with the current expected revision from `POST /zba/v1/configuration/read` and a unique idempotency key (`_comment` and `_howToApply` are explanatory metadata).

**Restoring defaults**: clear `scenarioPreset` and disable `enableApprovals` in the console, then save.

## Honest Boundaries

- Runs exclusively against synthetic fixtures (mock LLM + mock protocol endpoint), never real QQ accounts or production credentials.
- Scenario presets **only tighten**: they never enable capabilities turned off globally or in platform policies, and unknown preset names fail closed to minimal permissions.
- Enabling `enableApprovals` requires single-use identity-verified admin confirmation for approvable tools; disallowed high-risk capabilities remain blocked.
