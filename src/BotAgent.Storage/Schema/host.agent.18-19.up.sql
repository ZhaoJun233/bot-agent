-- Owner: host.agent (Phase D). Controlled wake endpoints (disabled by default, root sessions only).
CREATE TABLE IF NOT EXISTS agent_wake_endpoints(
  endpoint_id          TEXT PRIMARY KEY,
  target_session_id    TEXT NOT NULL REFERENCES agent_sessions(session_id) ON DELETE CASCADE,
  display_name         TEXT NOT NULL,
  secret_ref           TEXT NOT NULL,
  secret_sha256        TEXT NOT NULL,
  auth_mode            TEXT NOT NULL CHECK(auth_mode IN ('bearer', 'hmac_sha256')),
  enabled              INTEGER NOT NULL DEFAULT 0 CHECK(enabled IN (0, 1)),
  rate_limit_per_min   INTEGER NOT NULL DEFAULT 10 CHECK(rate_limit_per_min BETWEEN 1 AND 120),
  coalesce_window_ms   INTEGER NOT NULL DEFAULT 3000 CHECK(coalesce_window_ms BETWEEN 0 AND 60000),
  max_buffer_events    INTEGER NOT NULL DEFAULT 32 CHECK(max_buffer_events BETWEEN 1 AND 256),
  last_triggered_unix  INTEGER,
  dropped_events_total INTEGER NOT NULL DEFAULT 0 CHECK(dropped_events_total >= 0),
  created_unix         INTEGER NOT NULL,
  updated_unix         INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_agent_wake_endpoints_target
  ON agent_wake_endpoints(target_session_id, enabled);

-- Enforce Q9 boundary at DB layer: external Wake endpoints cannot bind to subagent sessions.
CREATE TRIGGER IF NOT EXISTS trg_agent_wake_no_subagent
BEFORE INSERT ON agent_wake_endpoints
WHEN EXISTS(SELECT 1 FROM agent_sessions WHERE session_id = NEW.target_session_id AND scope_kind = 'subagent')
BEGIN
  SELECT RAISE(ABORT, 'wake_subagent_forbidden');
END;

CREATE TABLE IF NOT EXISTS agent_wake_batches(
  batch_id          TEXT PRIMARY KEY,
  endpoint_id       TEXT NOT NULL REFERENCES agent_wake_endpoints(endpoint_id) ON DELETE CASCADE,
  target_session_id TEXT NOT NULL,
  content_digest    TEXT NOT NULL,
  event_count       INTEGER NOT NULL DEFAULT 1 CHECK(event_count >= 1),
  flood_collapsed   INTEGER NOT NULL DEFAULT 0 CHECK(flood_collapsed IN (0, 1)),
  state             TEXT NOT NULL CHECK(state IN ('buffered', 'accepted', 'handled', 'rejected', 'dropped')),
  wakeup_input_id   TEXT,
  created_unix      INTEGER NOT NULL,
  updated_unix      INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_agent_wake_batches_ep
  ON agent_wake_batches(endpoint_id, created_unix DESC);
