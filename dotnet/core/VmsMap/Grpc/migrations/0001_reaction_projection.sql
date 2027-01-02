-- Plan 47e §3.2: Site-side history and current condition state projected from a Node's
-- `reaction.fact` outbox rows. `reaction_history` keeps every accepted observation regardless
-- of session freshness; `reaction_condition` is the current live state and is updated only by a
-- fresh live-session fact with a sequence not older than the stored one, so a late transition
-- never overwrites a live contact and an operator acknowledgement on the alarm row stays intact.
CREATE TABLE reaction_history (
  membership_id            text        NOT NULL,
  fact_uuid                uuid        NOT NULL,
  fact_revision            bigint      NOT NULL,
  fact_key                 text        NOT NULL,
  kind                     text        NOT NULL,
  transition               text        NOT NULL DEFAULT '',
  source_kind              text        NOT NULL DEFAULT '',
  source_id                text        NOT NULL DEFAULT '',
  part_kind                text        NOT NULL DEFAULT '',
  part_token               text        NOT NULL DEFAULT '',
  contact                  text        NULL,
  active                   boolean     NULL,
  state                    text        NULL,
  alarm_key                text        NULL,
  alarm_kind               text        NULL,
  object_id                text        NOT NULL DEFAULT '',
  camera_id                text        NOT NULL DEFAULT '',
  subscription_id          text        NULL,
  rule_version             integer     NOT NULL DEFAULT 0,
  scope                    text        NOT NULL DEFAULT '',
  occurred_at              timestamptz NULL,
  source_session_number    bigint      NOT NULL DEFAULT 0,
  delivery_session_number  bigint      NOT NULL DEFAULT 0,
  fresh                    boolean     NOT NULL DEFAULT false,
  payload                  jsonb       NOT NULL DEFAULT '{}'::jsonb,
  recorded_at              timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, fact_uuid, fact_revision)
);
CREATE INDEX idx_reaction_history_occurred ON reaction_history (occurred_at DESC);

CREATE TABLE reaction_condition (
  source_kind              text        NOT NULL,
  source_id                text        NOT NULL,
  part_kind                text        NOT NULL,
  part_token               text        NOT NULL DEFAULT '',
  object_id                text        NOT NULL DEFAULT '',
  camera_id                text        NOT NULL DEFAULT '',
  contact                  text        NULL,
  active                   boolean     NULL,
  state                    text        NULL,
  alarm_active             boolean     NOT NULL DEFAULT false,
  alarm_kind               text        NOT NULL DEFAULT '',
  source_sequence          bigint      NOT NULL DEFAULT 0,
  source_session_number    bigint      NOT NULL DEFAULT 0,
  observed_at              timestamptz NULL,
  updated_at               timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (source_kind, source_id, part_kind, part_token)
);
