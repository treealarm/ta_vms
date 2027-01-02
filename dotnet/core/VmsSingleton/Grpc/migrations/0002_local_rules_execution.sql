-- Plan 47e §3.2: the Node's local rule handler state. The open alarm condition of each local
-- input/zone, the durable history rows and 47g outbox rows of alarm start/end even when no camera
-- is assigned, per-subscription cooldowns, and the pending retain_recording actions keyed by
-- (trigger_id, subscription_id, revision, action_position, target) before any VmsFs call.
CREATE TABLE reaction_alarm (
  alarm_key    text        PRIMARY KEY,
  source_kind  text        NOT NULL,
  source_id    text        NOT NULL,
  part_kind    text        NOT NULL,
  part_token   text        NOT NULL DEFAULT '',
  object_id    text        NOT NULL DEFAULT '',
  camera_id    text        NOT NULL DEFAULT '',
  alarm_kind   text        NOT NULL,
  active       boolean     NOT NULL DEFAULT false,
  started_at   timestamptz NULL,
  ended_at     timestamptz NULL,
  updated_at   timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE reaction_history (
  fact_key        text        PRIMARY KEY,
  alarm_key       text        NOT NULL DEFAULT '',
  kind            text        NOT NULL,
  source_kind     text        NOT NULL DEFAULT '',
  source_id       text        NOT NULL DEFAULT '',
  part_kind       text        NOT NULL DEFAULT '',
  part_token      text        NOT NULL DEFAULT '',
  alarm_kind      text        NOT NULL DEFAULT '',
  object_id       text        NOT NULL DEFAULT '',
  camera_id       text        NOT NULL DEFAULT '',
  subscription_id text        NOT NULL DEFAULT '',
  rule_version    integer     NOT NULL DEFAULT 0,
  scope           text        NOT NULL DEFAULT 'local',
  occurred_at     timestamptz NOT NULL,
  payload         jsonb       NOT NULL DEFAULT '{}'::jsonb,
  recorded_at     timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_reaction_history_alarm ON reaction_history (alarm_key, occurred_at);

CREATE TABLE reaction_cooldown (
  subscription_id  text        NOT NULL,
  source_object_id text        NOT NULL,
  last_fired_at    timestamptz NOT NULL,
  PRIMARY KEY (subscription_id, source_object_id)
);

CREATE TABLE reaction_action (
  trigger_id      text        NOT NULL,
  subscription_id text        NOT NULL,
  revision        integer     NOT NULL,
  action_position integer     NOT NULL,
  target          text        NOT NULL,
  delivery_key    text        NOT NULL,
  causation_id    text        NOT NULL,
  event_id        text        NOT NULL,
  camera_id       text        NOT NULL,
  timeout_seconds integer     NOT NULL,
  raise_alarm     boolean     NOT NULL,
  alarm_start_ts  timestamptz NOT NULL,
  scope           text        NOT NULL DEFAULT 'local',
  status          text        NOT NULL DEFAULT 'pending'
                  CHECK (status IN ('pending', 'done', 'failed')),
  attempts        integer     NOT NULL DEFAULT 0,
  last_error      text        NOT NULL DEFAULT '',
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (trigger_id, subscription_id, revision, action_position, target)
);
CREATE INDEX idx_reaction_action_pending ON reaction_action (status, created_at);
