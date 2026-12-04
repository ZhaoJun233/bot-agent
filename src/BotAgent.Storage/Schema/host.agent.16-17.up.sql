-- Owner: host.agent (Phase B / ADR-0013). Tool-level approval suspension & deterministic env snapshots.
CREATE TABLE IF NOT EXISTS agent_tool_suspensions(
  suspension_id          TEXT PRIMARY KEY,
  session_id             TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  run_id                 TEXT NOT NULL,
  step_index             INTEGER NOT NULL CHECK(step_index >= 1),
  approval_request_id    TEXT NOT NULL UNIQUE,
  tool_call_id           TEXT NOT NULL,
  tool_id                TEXT NOT NULL,
  args_digest            TEXT NOT NULL,
  args_json              TEXT NOT NULL DEFAULT '{}',
  execution_binding_json TEXT NOT NULL,
  policy_version         INTEGER NOT NULL CHECK(policy_version >= 0),
  granularity            TEXT NOT NULL CHECK(granularity IN ('tool_level', 'task_pre_gate')),
  state                  TEXT NOT NULL CHECK(state IN ('waiting', 'approved', 'rejected', 'expired', 'cancelled', 'lost_on_restart')),
  expires_unix           INTEGER NOT NULL,
  created_unix           INTEGER NOT NULL,
  decided_unix           INTEGER
);

CREATE INDEX IF NOT EXISTS idx_agent_suspensions_waiting
  ON agent_tool_suspensions(state, expires_unix);

CREATE INDEX IF NOT EXISTS idx_agent_suspensions_session
  ON agent_tool_suspensions(session_id, state);

CREATE TABLE IF NOT EXISTS agent_env_snapshots(
  snapshot_id        TEXT PRIMARY KEY,
  session_id         TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  target_id          TEXT NOT NULL,
  cwd                TEXT NOT NULL DEFAULT '',
  fingerprint_sha256 TEXT NOT NULL,
  compaction_epoch   INTEGER NOT NULL DEFAULT 0,
  skills_count       INTEGER NOT NULL DEFAULT 0 CHECK(skills_count >= 0),
  agents_md_hash     TEXT NOT NULL DEFAULT '',
  partial            INTEGER NOT NULL DEFAULT 0 CHECK(partial IN (0, 1)),
  rollout_seq        INTEGER NOT NULL CHECK(rollout_seq >= 0),
  created_unix       INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_agent_env_latest
  ON agent_env_snapshots(session_id, compaction_epoch, created_unix DESC);
