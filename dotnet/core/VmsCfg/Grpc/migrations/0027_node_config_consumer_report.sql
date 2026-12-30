-- Plan 47d §2: consumer confirmations of an applied node configuration generation, plus the
-- Site-side snapshot reported over the link for the Deployment UI.
--
-- node_config_consumer lives on the Node. Each process reconciles its part of the applied slice,
-- confirms the generation it saw (monotonic per consumer_id) and may report an execution error
-- without lowering the confirmed generation. A stale report for an older generation is ignored.
CREATE TABLE node_config_consumer (
  consumer_id  text        PRIMARY KEY CHECK (length(consumer_id) > 0),
  generation   bigint      NOT NULL CHECK (generation >= 0),
  error        text        NOT NULL DEFAULT '',
  updated_at   timestamptz NOT NULL DEFAULT now()
);

-- node_config_report is the Site's latest observation from the Node's link heartbeat. The report
-- and its consumer rows are a replaceable snapshot, kept apart from the Site's own authority
-- generation so the UI can show configuration lag and execution errors separately.
CREATE TABLE node_config_report (
  server_id          text        PRIMARY KEY REFERENCES media_server_node(server_id) ON DELETE CASCADE,
  status             text        NOT NULL CHECK (status IN ('unprovisioned', 'applied', 'corrupt')),
  detail             text        NOT NULL DEFAULT '',
  applied_generation bigint      NOT NULL DEFAULT 0 CHECK (applied_generation >= 0),
  observed_at        timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE node_config_report_consumer (
  server_id   text        NOT NULL REFERENCES node_config_report(server_id) ON DELETE CASCADE,
  consumer_id text        NOT NULL CHECK (length(consumer_id) > 0),
  generation  bigint      NOT NULL CHECK (generation >= 0),
  error       text        NOT NULL DEFAULT '',
  updated_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (server_id, consumer_id)
);
