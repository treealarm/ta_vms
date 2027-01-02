-- Plan 47e §2: the local rule handler's durable ingress journal and actions on a Node
-- (POSTGRES_REACTIONS_DB). One transaction accepts a fact or an operation together with its
-- condition state, transition, job and the 47g outbox row; the source retries the same key on any
-- failure. This database belongs to the Node's VmsSingleton and never touches the map database.
CREATE TABLE ingress_fact (
  delivery_key     text         PRIMARY KEY,
  source_kind      text         NOT NULL,
  source_id        text         NOT NULL,
  part_kind        text         NOT NULL,
  part_token       text         NOT NULL DEFAULT '',
  contact          text         NULL,
  active           boolean      NULL,
  initialized      boolean      NOT NULL DEFAULT false,
  polarity_known   boolean      NOT NULL DEFAULT true,
  previous         text         NULL,
  observed_at      timestamptz  NULL,
  epoch            text         NOT NULL DEFAULT '',
  seq              bigint       NOT NULL DEFAULT 0,
  generation       text         NULL,
  config_revision  bigint       NOT NULL DEFAULT 0,
  parameters       jsonb        NOT NULL DEFAULT '{}'::jsonb,
  received_at      timestamptz  NOT NULL DEFAULT now()
);

CREATE TABLE condition_state (
  source_kind        text         NOT NULL,
  source_id          text         NOT NULL,
  part_kind          text         NOT NULL,
  part_token         text         NOT NULL DEFAULT '',
  contact            text         NULL,
  active             boolean      NULL,
  initialized        boolean      NOT NULL DEFAULT false,
  polarity_known     boolean      NOT NULL DEFAULT true,
  last_delivery_key  text         NOT NULL DEFAULT '',
  last_observed_at   timestamptz  NULL,
  last_epoch         text         NOT NULL DEFAULT '',
  last_seq           bigint       NOT NULL DEFAULT 0,
  updated_at         timestamptz  NOT NULL DEFAULT now(),
  PRIMARY KEY (source_kind, source_id, part_kind, part_token)
);

CREATE TABLE reaction_transition (
  id            bigserial    PRIMARY KEY,
  delivery_key  text         NOT NULL REFERENCES ingress_fact(delivery_key),
  source_kind   text         NOT NULL,
  source_id     text         NOT NULL,
  part_kind     text         NOT NULL,
  part_token    text         NOT NULL DEFAULT '',
  from_contact  text         NULL,
  to_contact    text         NULL,
  from_active   boolean      NULL,
  to_active     boolean      NULL,
  transition    text         NOT NULL,
  created_at    timestamptz  NOT NULL DEFAULT now()
);
CREATE INDEX idx_reaction_transition_delivery ON reaction_transition (delivery_key);

CREATE TABLE reaction_job (
  job_id        uuid         PRIMARY KEY,
  delivery_key  text         NOT NULL,
  job_kind      text         NOT NULL,
  subject_id    text         NOT NULL DEFAULT '',
  object_id     text         NOT NULL DEFAULT '',
  camera_id     text         NOT NULL DEFAULT '',
  episode_uuid  uuid         NULL,
  last_sent_at  timestamptz  NULL,
  decision      text         NOT NULL DEFAULT '',
  status        text         NOT NULL DEFAULT 'pending'
                CHECK (status IN ('pending', 'done', 'failed')),
  attempts      integer      NOT NULL DEFAULT 0,
  last_error    text         NOT NULL DEFAULT '',
  parameters    jsonb        NOT NULL DEFAULT '{}'::jsonb,
  created_at    timestamptz  NOT NULL DEFAULT now(),
  updated_at    timestamptz  NOT NULL DEFAULT now(),
  UNIQUE (delivery_key, job_kind, subject_id, object_id)
);

CREATE TABLE ingress_operation (
  delivery_key    text         PRIMARY KEY,
  operation_kind  text         NOT NULL,
  subject_id      text         NOT NULL DEFAULT '',
  object_id       text         NOT NULL DEFAULT '',
  occurred_at     timestamptz  NOT NULL,
  parameters      jsonb        NOT NULL DEFAULT '{}'::jsonb,
  received_at     timestamptz  NOT NULL DEFAULT now()
);

-- Plan 47g outbound journal subset for the 47e §2 history observations: the source side of the
-- same contract (dense seq under the stream row lock, immutable snapshot rows, session barrier,
-- unassigned facts while no active membership exists).
CREATE TABLE outbound_stream (
  membership_id      text        NOT NULL,
  producer           text        NOT NULL,
  receiver           text        NOT NULL,
  partition          text        NOT NULL,
  target_parent      text        NOT NULL DEFAULT '',
  next_seq           bigint      NOT NULL DEFAULT 0 CHECK (next_seq >= 0),
  acked_seq          bigint      NOT NULL DEFAULT 0 CHECK (acked_seq >= 0 AND acked_seq <= next_seq),
  sent_through       bigint      NOT NULL DEFAULT 0 CHECK (sent_through >= 0 AND sent_through <= next_seq),
  recovery_required  boolean     NOT NULL DEFAULT false,
  recovery_detail    text        NOT NULL DEFAULT '',
  updated_at         timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition)
);

CREATE TABLE outbound_change (
  membership_id         text        NOT NULL,
  producer              text        NOT NULL,
  receiver              text        NOT NULL,
  partition             text        NOT NULL,
  seq                   bigint      NOT NULL CHECK (seq > 0),
  change_uid            uuid        NOT NULL,
  fact_kind             text        NOT NULL,
  fact_uuid             uuid        NOT NULL,
  fact_revision         bigint      NOT NULL,
  part_index            integer     NOT NULL DEFAULT 0 CHECK (part_index >= 0),
  part_count            integer     NOT NULL DEFAULT 1 CHECK (part_count > 0 AND part_index < part_count),
  payload               bytea       NOT NULL CHECK (octet_length(payload) > 0),
  part_sha256           text        NOT NULL CHECK (part_sha256 ~ '^[0-9a-f]{64}$'),
  payload_sha256        text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  total_length          bigint      NOT NULL CHECK (total_length > 0),
  occurred_at           timestamptz NOT NULL,
  source_session_number bigint      NOT NULL DEFAULT 0 CHECK (source_session_number >= 0),
  assignment_revision   bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  config_generation     bigint      NOT NULL DEFAULT 0 CHECK (config_generation >= 0),
  target_parent         text        NOT NULL DEFAULT '',
  epoch                 text        NOT NULL,
  origin                text        NOT NULL,
  created_at            timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition, seq),
  UNIQUE (membership_id, producer, receiver, partition, change_uid)
);

CREATE TABLE outbound_barrier (
  producer       text        NOT NULL,
  membership_id  text        NOT NULL,
  session_number bigint      NOT NULL DEFAULT 0 CHECK (session_number >= 0),
  allowed        boolean     NOT NULL DEFAULT false,
  updated_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (producer, membership_id)
);

CREATE TABLE outbound_unassigned (
  change_uid            uuid        PRIMARY KEY,
  producer              text        NOT NULL,
  fact_kind             text        NOT NULL,
  fact_uuid             uuid        NOT NULL,
  fact_revision         bigint      NOT NULL,
  part_index            integer     NOT NULL DEFAULT 0 CHECK (part_index >= 0),
  part_count            integer     NOT NULL DEFAULT 1 CHECK (part_count > 0 AND part_index < part_count),
  payload               bytea       NOT NULL CHECK (octet_length(payload) > 0),
  part_sha256           text        NOT NULL CHECK (part_sha256 ~ '^[0-9a-f]{64}$'),
  payload_sha256        text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  total_length          bigint      NOT NULL CHECK (total_length > 0),
  occurred_at           timestamptz NOT NULL,
  source_session_number bigint      NOT NULL DEFAULT 0 CHECK (source_session_number >= 0),
  assignment_revision   bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  config_generation     bigint      NOT NULL DEFAULT 0 CHECK (config_generation >= 0),
  origin                text        NOT NULL,
  reason                text        NOT NULL DEFAULT '',
  created_at            timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_outbound_unassigned_fact
  ON outbound_unassigned (fact_kind, fact_uuid);
