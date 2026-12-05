-- Owner: host.agent (Phase A / ADR-0012). Enforces scope isolation and incremental persistence.
CREATE TABLE IF NOT EXISTS agent_sessions(
  session_id             TEXT PRIMARY KEY,
  scope_kind             TEXT NOT NULL CHECK(scope_kind IN ('workspace_owner', 'chat_agent', 'subagent')),
  scope_key              TEXT NOT NULL,
  title                  TEXT NOT NULL DEFAULT '默认会话',
  auto_named             INTEGER NOT NULL DEFAULT 1 CHECK(auto_named IN (0, 1)),
  status                 TEXT NOT NULL DEFAULT 'active' CHECK(status IN ('active', 'archived', 'deleted')),
  is_current             INTEGER NOT NULL DEFAULT 0 CHECK(is_current IN (0, 1)),
  active_run_id          TEXT,
  current_head_seq       INTEGER NOT NULL DEFAULT 0 CHECK(current_head_seq >= 0),
  active_compaction_id   TEXT,
  compaction_epoch       INTEGER NOT NULL DEFAULT 0 CHECK(compaction_epoch >= 0),
  parent_session_id      TEXT,
  forked_from_session_id TEXT,
  forked_at_seq          INTEGER,
  target_id              TEXT NOT NULL DEFAULT 'local.container',
  cwd                    TEXT NOT NULL DEFAULT '',
  model_profile_id       TEXT NOT NULL DEFAULT '',
  approval_granularity   TEXT NOT NULL DEFAULT 'tool_level' CHECK(approval_granularity IN ('tool_level', 'task_pre_gate')),
  rollout_bytes          INTEGER NOT NULL DEFAULT 0 CHECK(rollout_bytes >= 0),
  turn_count             INTEGER NOT NULL DEFAULT 0 CHECK(turn_count >= 0),
  created_unix           INTEGER NOT NULL,
  updated_unix           INTEGER NOT NULL,
  last_activity_unix     INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_agent_sessions_scope
  ON agent_sessions(scope_kind, scope_key, status, last_activity_unix DESC);

-- 每个活跃聊天作用域至多有一个 current // 会话
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_sessions_current_chat
  ON agent_sessions(scope_key)
  WHERE is_current = 1 AND status = 'active' AND scope_kind = 'chat_agent';

CREATE TABLE IF NOT EXISTS agent_rollout_entries(
  session_id        TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  seq               INTEGER NOT NULL CHECK(seq >= 1),
  entry_id          TEXT NOT NULL UNIQUE,
  kind              TEXT NOT NULL CHECK(kind IN (
                      'user_input', 'assistant_message', 'tool_call', 'tool_result',
                      'compaction_summary', 'env_snapshot', 'passive_context',
                      'subagent_report', 'system_notice'
                    )),
  role              TEXT NOT NULL CHECK(role IN ('system', 'user', 'assistant', 'tool')),
  run_id            TEXT NOT NULL DEFAULT '',
  tool_call_id      TEXT,
  tool_name         TEXT,
  content_text      TEXT NOT NULL DEFAULT '',
  payload_json      TEXT NOT NULL DEFAULT '{}',
  content_bytes     INTEGER NOT NULL DEFAULT 0 CHECK(content_bytes >= 0),
  truncated         INTEGER NOT NULL DEFAULT 0 CHECK(truncated IN (0, 1)),
  compaction_epoch  INTEGER NOT NULL DEFAULT 0 CHECK(compaction_epoch >= 0),
  source_session_id TEXT NOT NULL,
  created_unix      INTEGER NOT NULL,
  PRIMARY KEY(session_id, seq)
);

CREATE INDEX IF NOT EXISTS idx_agent_rollout_epoch
  ON agent_rollout_entries(session_id, compaction_epoch, seq);

CREATE INDEX IF NOT EXISTS idx_agent_rollout_run
  ON agent_rollout_entries(session_id, run_id, seq);

CREATE INDEX IF NOT EXISTS idx_agent_rollout_created
  ON agent_rollout_entries(session_id, created_unix);

CREATE TABLE IF NOT EXISTS agent_input_queue(
  input_id        TEXT PRIMARY KEY,
  session_id      TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  kind            TEXT NOT NULL CHECK(kind IN ('prompt', 'steer', 'followup', 'context')),
  state           TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending', 'consumed', 'cancelled', 'expired')),
  sort_order      INTEGER NOT NULL CHECK(sort_order >= 0),
  idempotency_key TEXT,
  content_digest  TEXT NOT NULL,
  payload_json    TEXT NOT NULL DEFAULT '{}',
  source_kind     TEXT NOT NULL CHECK(source_kind IN ('web', 'chat_cmd', 'natural', 'subagent', 'schedule', 'wake')),
  consumed_run_id TEXT,
  created_unix    INTEGER NOT NULL,
  updated_unix    INTEGER NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_input_idempotency
  ON agent_input_queue(session_id, idempotency_key)
  WHERE idempotency_key IS NOT NULL AND state <> 'cancelled';

CREATE INDEX IF NOT EXISTS idx_agent_input_pending
  ON agent_input_queue(session_id, state, kind, sort_order);

CREATE TABLE IF NOT EXISTS agent_model_attempts(
  attempt_id           TEXT PRIMARY KEY,
  session_id           TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  run_id               TEXT NOT NULL,
  step_index           INTEGER NOT NULL CHECK(step_index >= 1),
  attempt_index        INTEGER NOT NULL CHECK(attempt_index >= 1),
  protocol_mode        TEXT NOT NULL CHECK(protocol_mode IN ('native_tools', 'json_fallback')),
  fallback_reason      TEXT NOT NULL DEFAULT '',
  provider_id          TEXT NOT NULL DEFAULT '',
  model_id             TEXT NOT NULL DEFAULT '',
  status               TEXT NOT NULL CHECK(status IN ('started', 'succeeded', 'failed', 'cancelled', 'retrying')),
  head_seq_boundary    INTEGER NOT NULL DEFAULT 0,
  result_entry_id      TEXT,
  prompt_tokens        INTEGER NOT NULL DEFAULT 0 CHECK(prompt_tokens >= 0),
  completion_tokens    INTEGER NOT NULL DEFAULT 0 CHECK(completion_tokens >= 0),
  cached_prompt_tokens INTEGER,
  cache_write_tokens   INTEGER,
  duration_ms          INTEGER NOT NULL DEFAULT 0 CHECK(duration_ms >= 0),
  error_code           TEXT NOT NULL DEFAULT '',
  safe_error_summary   TEXT NOT NULL DEFAULT '',
  created_unix         INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_agent_attempts_session
  ON agent_model_attempts(session_id, created_unix DESC);

CREATE INDEX IF NOT EXISTS idx_agent_attempts_prune
  ON agent_model_attempts(created_unix);
