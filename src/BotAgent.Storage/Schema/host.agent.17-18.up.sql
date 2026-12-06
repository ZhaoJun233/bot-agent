-- Owner: host.agent (Phase C / ADR-0014). Single-layer subagents with DB-level nesting guard.
CREATE TABLE IF NOT EXISTS agent_subagents(
  child_session_id          TEXT PRIMARY KEY REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  parent_session_id         TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  root_scope_kind           TEXT NOT NULL CHECK(root_scope_kind IN ('workspace_owner', 'chat_agent')),
  root_scope_key            TEXT NOT NULL,
  title                     TEXT NOT NULL,
  delegated_tool_scope_json TEXT NOT NULL DEFAULT '[]',
  model_profile_id          TEXT NOT NULL DEFAULT '',
  inherit_context           INTEGER NOT NULL DEFAULT 0 CHECK(inherit_context IN (0, 1)),
  inherited_at_seq          INTEGER,
  state                     TEXT NOT NULL CHECK(state IN (
                              'idle', 'running', 'waiting_approval',
                              'completed', 'failed', 'stopped', 'archived'
                            )),
  last_report_seq           INTEGER NOT NULL DEFAULT 0 CHECK(last_report_seq >= 0),
  last_terminal_run_id      TEXT,
  last_wakeup_input_id      TEXT,
  created_unix              INTEGER NOT NULL,
  updated_unix              INTEGER NOT NULL,
  CHECK(child_session_id <> parent_session_id)
);

CREATE INDEX IF NOT EXISTS idx_agent_subagents_parent
  ON agent_subagents(parent_session_id, state, updated_unix DESC);

-- 数据库层强制保证严格 1 层子代理（Q7：禁止子代理继续派生子代理）
CREATE TRIGGER IF NOT EXISTS trg_agent_subagents_no_nesting
BEFORE INSERT ON agent_subagents
WHEN EXISTS(SELECT 1 FROM agent_subagents WHERE child_session_id = NEW.parent_session_id)
BEGIN
  SELECT RAISE(ABORT, 'subagent_nesting_forbidden');
END;
