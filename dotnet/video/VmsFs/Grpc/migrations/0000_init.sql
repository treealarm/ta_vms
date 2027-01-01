-- The whole schema of ta_fs, one baseline. There were no releases carrying data, so the
-- migrations that grew it one feature at a time are folded into this file and the database is
-- recreated instead of upgraded (docs/plans/square-merge/m2.4a-foundation.md).
--
-- Folded again on 2026-12-31, still before any release carrying data.
--
-- camera_id and storage_id are UUIDs, the ids VmsCfg assigns. A storage the clip was not given is
-- NULL. stream_name stays text: it is a name, not an id.

CREATE EXTENSION IF NOT EXISTS pgcrypto;

CREATE TABLE clips (
  clip_uid    uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  file_path   text        NOT NULL UNIQUE,
  camera_id   uuid        NOT NULL,
  stream_name text        NOT NULL DEFAULT '',
  storage_id  uuid        NULL,
  start_ts    timestamptz NOT NULL,
  end_ts      timestamptz NULL,
  size_bytes  bigint      NOT NULL DEFAULT 0,
  retained    boolean     NOT NULL DEFAULT TRUE,
  -- Cached fmp4 fragment index (JSON), parsed once from the file and reused for HLS manifest
  -- builds so playback never re-reads the file to enumerate segments. Null until first parsed.
  frag_index  text        NULL,

  -- Where the footage came from: 'live' | 'edge'. A range pulled back off the camera's own
  -- storage is not a continuation of the live recording -- it was written by a different
  -- device, arrives hours later, and is allowed to overlap its neighbours by a second or two
  -- because losing frames at the seam is worse than a small overlap. Merging it into the same
  -- stretch of archive would hide all of that from the operator.
  origin      text        NOT NULL DEFAULT 'live',

  -- Re-encoding a finished clip with ROI happens at most once, and the clip is the natural
  -- place to record that: the state dies with the clip, and the candidate query reads all
  -- three columns, so none of them is speculative.
  --
  --   'pending'  nothing has been tried yet
  --   'done'     re-encoded and the file replaced
  --   'skipped'  no detection boxes for this clip, so there is nothing to protect
  --   'no_gain'  re-encoded, and the result was not meaningfully smaller, so the original
  --              was kept. The regions worth protecting are exactly where the bits already
  --              were, so a clip whose subject fills much of the frame for much of its
  --              length can come out larger than it went in.
  --   'failed'   attempts exhausted; left alone rather than retried forever
  --
  -- Why once and not repeatedly: this is lossy-to-lossy. Quality inside the zone is preserved
  -- relative to the already-compressed clip, not to what the camera saw, so a second pass
  -- would quietly cost another generation.
  roi_state           text        NOT NULL DEFAULT 'pending',
  roi_attempts        integer     NOT NULL DEFAULT 0,
  roi_next_attempt_ts timestamptz NULL,

  -- What fraction of the clip's duration has detection boxes on it. Recorded for every clip
  -- the pass looks at, including the ones it decides to skip: the thresholds that decide are
  -- guesses until there is a distribution from real cameras to read them off, and this column
  -- is how that distribution gets collected. Null means the pass has not looked yet.
  roi_coverage        real        NULL,

  -- Plan 47d §3: the camera assignment revision that produced the fact. Ownership is fenced by
  -- revision, not wall-clock time; a late edge import into an older time range is valid.
  assignment_revision bigint      NOT NULL DEFAULT 1 CHECK (assignment_revision > 0)
);

CREATE INDEX clips_camera_stream_time_idx
  ON clips (camera_id, stream_name, start_ts, end_ts);

CREATE INDEX idx_clips_camera_stream_start_retained
  ON clips (camera_id, stream_name, start_ts DESC) WHERE retained = TRUE;

CREATE INDEX idx_clips_retained_cleanup
  ON clips (retained, start_ts ASC);

-- StorageSpaceCleaner's query: closed clips of one storage in eviction order. Includes clip_uid so
-- the keyset cursor ORDER BY retained, start_ts, clip_uid is served by the index end to end.
CREATE INDEX idx_clips_storage_cleanup
  ON clips (storage_id, retained, start_ts ASC, clip_uid)
  WHERE end_ts IS NOT NULL;

-- Partial: only pending rows are ever scanned, and they are the minority once a deployment
-- has been running for a while.
CREATE INDEX clips_roi_pending_idx
  ON clips (camera_id, end_ts)
  WHERE roi_state = 'pending';

-- Two-level event identity: event_uuid = one episode (a single open->close retention cycle, the row
-- a user selects); event_id = the group label (a time-clustered session of one object, possibly
-- spanning cameras). object_id is the re-identification label of the physical object.
CREATE TABLE retention_events (
  event_uuid     uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  event_id       text        NOT NULL,
  camera_id      uuid        NOT NULL,
  stream_name    text        NULL,
  alarm_start_ts timestamptz NOT NULL,
  alarm_end_ts   timestamptz NOT NULL,
  object_id      text        NULL,
  -- What set the alarm off, in the producer's own words: the ONVIF topic for an ONVIF alarm
  -- ("tns1:RuleEngine/CellMotionDetector/Motion"), NULL for anything that does not name a
  -- cause. Without it an episode records only that something happened on a camera, which
  -- cannot distinguish motion from tamper when several alarm filters are armed at once.
  trigger        text        NULL,
  -- Whether this episode is an alarm to the map's operator. False keeps the recording and the
  -- retention journal entry but raises no alarm and sets no ALARM state: analytics motion that
  -- was retained for another reason is footage, not something anybody has to acknowledge. A
  -- renewal never changes it.
  raise_alarm    boolean     NOT NULL DEFAULT true,
  -- The retention window is fixed when the episode is created; camera profile changes and a
  -- removed camera never move an existing episode's boundaries. No defaults: code writes both.
  pre_record_seconds  integer NOT NULL,
  post_record_seconds integer NOT NULL,
  -- Plan 47g: monotonic revision of this episode's outbound fact snapshot (1 on create).
  revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0)
);

CREATE INDEX idx_retention_events_camera_time
  ON retention_events (camera_id, alarm_start_ts DESC, alarm_end_ts);

-- Supports the "latest episode for (event_id, camera_id)" lookup in RetainEvent and grouped listing.
CREATE INDEX idx_retention_events_group
  ON retention_events (event_id, camera_id, alarm_start_ts DESC);

-- Supports the global retention-events listing order and composite keyset cursor:
-- (alarm_start_ts DESC, event_id COLLATE "C" ASC, event_uuid ASC). The local query pages by
-- (alarm_start_ts, event_id) before the gateway merges and groups instances.
CREATE INDEX idx_retention_events_listing
  ON retention_events (alarm_start_ts DESC, event_id COLLATE "C", event_uuid);

-- Intervals in which a camera's video source was silent, derived from video_srv heartbeats.
--
-- One table on purpose: a heartbeat gap carrying "recording was supposed to be running" IS an
-- archive gap, so there is no second table of gaps, no clip-based scanner and no retro-computed
-- expectation. The flag is observed at the time, which is strictly better than reconstructing it --
-- override and alarm history is not stored anywhere and could not be reconstructed at all.
--
-- Only outages that cost footage are stored at all. One while recording is off -- no schedule
-- window, no arming, no alarm -- costs nothing: there is nothing to restore from the camera's card
-- because nothing was going to be written. Those rows were the bulk of the table and answered a
-- question nobody asks, so they are not written rather than written and filtered on read.
CREATE TABLE source_outages (
  outage_uid  uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  camera_id   uuid        NOT NULL,
  stream_name text        NOT NULL DEFAULT '',
  -- Last frame actually received. Never the moment the silence was noticed: that would put every
  -- boundary up to one heartbeat period late and make a backfill re-pull footage we already have.
  started_ts  timestamptz NOT NULL,
  -- NULL while the source is still silent. The only rows the cleaner never removes.
  ended_ts    timestamptz NULL,
  cause       text        NOT NULL,   -- 'link_lost' | 'server_down'

  -- Backfill lifecycle.
  --   open | filling | filled | exhausted | partial | held | ignored
  -- exhausted = the camera confirmed it no longer holds the footage. Irreversible: the card is a
  -- ring buffer, material only ever disappears from it.
  state         text        NOT NULL DEFAULT 'open',
  -- Display cache, recomputed after each job. NOT a source of truth: what is actually covered is
  -- decided from the clips table, because retention can delete patched footage and this would lie.
  filled_ms     bigint      NOT NULL DEFAULT 0,
  -- Consecutive fruitless attempts; reset on any progress, so a long gap patched piece by piece
  -- does not exhaust its budget precisely because it is succeeding.
  attempts      integer     NOT NULL DEFAULT 0,
  next_retry_ts timestamptz NULL,
  message       text        NOT NULL DEFAULT '',
  -- Plan 47g: monotonic revision of this interval's outbound fact snapshot (1 on create).
  revision      bigint      NOT NULL DEFAULT 1 CHECK (revision > 0),

  UNIQUE (camera_id, stream_name, started_ts)
);

CREATE INDEX idx_source_outages_camera_time
  ON source_outages (camera_id, stream_name, started_ts DESC);

-- "Is this stream silent right now" — also what the tracker reads on startup to rebuild its state.
CREATE INDEX idx_source_outages_open
  ON source_outages (camera_id, stream_name) WHERE ended_ts IS NULL;

-- The scheduler's only query. A closed gap drops out of it for good, so nothing ever rescans
-- everything.
CREATE INDEX idx_source_outages_pending
  ON source_outages (state, next_retry_ts) WHERE state = 'open';

-- Durable queue of camera-side imports.
--
-- A run used to live only in the scheduler's process: a restart mid-pull left the gap marked as
-- being filled with nothing behind it, and the work had to be rediscovered by timing out. The queue
-- makes the unit of work a row, so a restart resumes it instead of losing it — and makes room for
-- the manual button to use the same path rather than driving the media server on its own.
CREATE TABLE edge_import_jobs (
  job_uid        uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  camera_id      uuid        NOT NULL,
  stream_name    text        NOT NULL DEFAULT '',
  range_start_ts timestamptz NOT NULL,
  range_end_ts   timestamptz NOT NULL,
  -- The gap this serves. Kept when the gap is cleaned up: the job's own history is still readable.
  outage_uid     uuid        NULL REFERENCES source_outages(outage_uid) ON DELETE SET NULL,
  state          text        NOT NULL DEFAULT 'queued',  -- queued|running|succeeded|failed|cancelled
  attempts       integer     NOT NULL DEFAULT 0,
  message        text        NOT NULL DEFAULT '',
  -- Held by whoever is running it. A lease in the past means the runner is gone and the job is free
  -- again — that is the whole point of the table.
  lease_until    timestamptz NULL,
  -- The media server's own job id while running, so a resumed scheduler can find its work again.
  media_job_id   text        NOT NULL DEFAULT '',
  -- Read by the cleaner below; there is no other reason to keep a finished job around.
  updated_ts     timestamptz NOT NULL DEFAULT now(),

  -- One job per stretch of a gap: re-planning the same piece must not queue it twice.
  UNIQUE (camera_id, stream_name, range_start_ts, range_end_ts)
);

-- The scheduler's only query: what is free to run.
CREATE INDEX idx_edge_jobs_runnable
  ON edge_import_jobs (camera_id, range_start_ts)
  WHERE state IN ('queued', 'running');

-- The cleaner's query.
CREATE INDEX idx_edge_jobs_finished
  ON edge_import_jobs (updated_ts)
  WHERE state NOT IN ('queued', 'running');

-- Per-timestamp analytics geometry (bounding boxes) recorded alongside the video it describes, so
-- the archive player can draw the same boxes the live overlay draws.
--
-- Owned by the clip, not by the camera: a box is only ever useful while the frame it sits on still
-- exists, so ON DELETE CASCADE ties its lifetime to the recording. That is the whole retention
-- policy — ClipCleaner deletes a clip, the geometry goes with it, and there is no janitor to keep
-- in sync with the retention rules.
--
-- Deliberately not the `detections` table in ta_analytics: that one is debounced (one row per
-- track/kind per 10s), keyed by camera only, and carries no geometry. It answers "what happened";
-- this answers "how did it look, frame by frame". Merging them would break both.
CREATE TABLE clip_metadata_chunks (
  chunk_id    bigserial   PRIMARY KEY,
  clip_uid    uuid        NOT NULL REFERENCES clips(clip_uid) ON DELETE CASCADE,
  -- Denormalized from the clip: reads are addressed by a wall-clock window, not by a list of clips.
  -- Going through the join would mean repeating the range-limiting rules that live in ClipStorage
  -- inside every metadata query, and then keeping the two in step.
  camera_id   uuid        NOT NULL,
  stream_name text        NOT NULL DEFAULT '',
  source      text        NOT NULL CHECK (source IN ('cv', 'onvif')),
  from_ts     timestamptz NOT NULL,
  to_ts       timestamptz NOT NULL,
  -- One row holds one flush batch (~1s of frames), never updated after insert. Time inside the
  -- chunk is an offset in ms from from_ts, so the instant is not repeated on every frame:
  --   [{"t":0,"b":[{"i":7,"k":"person","c":0.82,"x":0.11,"y":0.2,"w":0.09,"h":0.31,"l":"Truck","p":"A123BC"}]}]
  -- i=track_id, k=kind (DetectionKinds.ToDbString), c=confidence, x/y/w/h normalized 0..1 from the
  -- top-left corner (same convention as LiveDetection), l=label, p=plate_text (both optional).
  --
  -- jsonb rather than a normalized box table because there is never a predicate on geometry: the
  -- only access pattern is "give me everything in this wall-clock window", which the from_ts index
  -- already serves. A row per box would mean 30-75 inserts/s per camera and turn each cleanup tick
  -- into a delete of hundreds of thousands of rows.
  samples     jsonb       NOT NULL
);

-- Postgres does not index a foreign key automatically, and ClipCleaner deletes in batches of 100
-- every 5s — without this the cascade degrades linearly with the size of this table.
CREATE INDEX clip_metadata_chunks_clip_idx
  ON clip_metadata_chunks (clip_uid);

CREATE INDEX clip_metadata_chunks_lookup_idx
  ON clip_metadata_chunks (camera_id, stream_name, from_ts);

-- A clip row is keyed by file_path, so a path written a second time (an edge import over a live
-- segment, a re-run of a job) reuses the same clip_uid — and the cascade never fires. Geometry
-- recorded against the previous file describes a picture that is no longer there, exactly the
-- argument that already makes IngestAsync drop frag_index on a rewrite.
--
-- Purging by window rather than by "was the file rewritten", and that distinction was learned the
-- expensive way. Deleting a clip's geometry whenever start_ts changed threw away almost every box
-- ever recorded: a clip is ingested twice, and the two ingests legitimately disagree about
-- start_ts. open_new_segment() reports the moment the file was opened, while the writer is still
-- waiting for a keyframe; the first packet actually written then re-stamps m_segment_start_ts to
-- its own wall clock (segment_writer.cpp), and close_segment() reports that corrected value. So
-- start_ts moves on every ordinary segment close, and a rewrite test fires there.
--
-- The durable question is not "was the file rewritten" but "does this chunk still describe footage
-- this clip holds". An ordinary close nudges start_ts by the keyframe wait and drops nothing that
-- is inside; a genuine rewrite moves the window somewhere else entirely and takes all of the old
-- geometry with it. The margin matches MetadataSampleStore.BoundaryGrace, which is what allows a
-- frame to attach just outside a clip in the first place.
CREATE FUNCTION clip_metadata_purge_on_rewrite() RETURNS trigger AS $$
BEGIN
  IF NEW.start_ts IS DISTINCT FROM OLD.start_ts OR NEW.end_ts IS DISTINCT FROM OLD.end_ts THEN
    DELETE FROM clip_metadata_chunks
    WHERE clip_uid = OLD.clip_uid
      AND (to_ts < NEW.start_ts - interval '1500 milliseconds'
           OR (NEW.end_ts IS NOT NULL AND from_ts > NEW.end_ts + interval '1500 milliseconds'));
  END IF;
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER clips_metadata_purge_on_rewrite
  BEFORE UPDATE ON clips
  FOR EACH ROW
  EXECUTE FUNCTION clip_metadata_purge_on_rewrite();

-- Idempotency of RetainEvent by the caller's stable delivery key. One row per applied call:
-- several deliveries with different keys can extend the same episode, so the key cannot live as
-- a single column on retention_events. Plan 47g: the saved outcome is independent of the episode
-- row (no cascade), so a repeat within the repeat window still answers with the saved result
-- after the episode was cleaned up, and a repeat outside the window is rejected as stale instead
-- of opening a new episode.
CREATE TABLE retention_event_deliveries (
  delivery_key   text        PRIMARY KEY,
  event_uuid     uuid        NOT NULL,
  override_until timestamptz NOT NULL,
  raise_alarm    boolean     NOT NULL,
  recorded_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_retention_event_deliveries_recorded
  ON retention_event_deliveries (recorded_at);

-- The last known recording policy of each camera stream. The archive must answer questions about
-- a camera VmsCfg no longer describes or cannot describe right now; the snapshot is kept after
-- the camera is removed. state is the last confirmed state (active | removed).
CREATE TABLE camera_policy_snapshots (
  camera_id           uuid     NOT NULL,
  stream_name         text     NOT NULL DEFAULT '',
  pre_record_seconds  integer  NOT NULL,
  post_record_seconds integer  NOT NULL,
  recording_mode      integer  NOT NULL,             -- Vms.Cfg.RecordingMode: 0 off, 1 continuous, 2 prealarm
  state               text     NOT NULL CHECK (state IN ('active', 'removed')),
  PRIMARY KEY (camera_id, stream_name)
);


-- Plan 47g §1: durable outbound journal of store facts. A fact change and its journal row commit
-- in the same transaction. Stream identity is (membership_id, producer, receiver, partition); its
-- dense seq is allocated under the counter row lock, never nextval or time.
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

-- One row per transport position. A fact larger than one batch part is split into verified parts
-- that share the fact UUID and revision: each part has its own dense seq and change UUID, carries
-- the hash of the whole snapshot and the hash of its own bytes.
CREATE TABLE outbound_change (
  membership_id        text        NOT NULL,
  producer             text        NOT NULL,
  receiver             text        NOT NULL,
  partition            text        NOT NULL,
  seq                  bigint      NOT NULL CHECK (seq > 0),
  change_uid           uuid        NOT NULL,
  fact_kind            text        NOT NULL,
  fact_uuid            uuid        NOT NULL,
  fact_revision        bigint      NOT NULL,
  part_index           integer     NOT NULL DEFAULT 0 CHECK (part_index >= 0),
  part_count           integer     NOT NULL DEFAULT 1 CHECK (part_count > 0 AND part_index < part_count),
  payload              bytea       NOT NULL CHECK (octet_length(payload) > 0),
  part_sha256          text        NOT NULL CHECK (part_sha256 ~ '^[0-9a-f]{64}$'),
  payload_sha256       text        NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  total_length         bigint      NOT NULL CHECK (total_length > 0),
  occurred_at          timestamptz NOT NULL,
  source_session_number bigint     NOT NULL DEFAULT 0 CHECK (source_session_number >= 0),
  assignment_revision  bigint      NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  config_generation    bigint      NOT NULL DEFAULT 0 CHECK (config_generation >= 0),
  target_parent        text        NOT NULL DEFAULT '',
  epoch                text        NOT NULL,
  origin               text        NOT NULL,
  -- A purge that could not replace this row yet because it may already have been sent; resolved
  -- by reconciliation with the receiver before the row is rewritten or released.
  purge_requested      boolean     NOT NULL DEFAULT false,
  purge_result         text        NOT NULL DEFAULT '',
  created_at           timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition, seq),
  UNIQUE (membership_id, producer, receiver, partition, change_uid)
);
CREATE UNIQUE INDEX ux_outbound_change_fact_part
  ON outbound_change
    (membership_id, producer, receiver, partition, fact_kind, fact_uuid, fact_revision, part_index)
  WHERE fact_kind NOT LIKE '%.tombstone';
CREATE INDEX idx_outbound_change_fact
  ON outbound_change (fact_kind, fact_uuid);

-- Source-side session barrier: a newer session number replaces an older one, and allowed=false is
-- irreversible for its number; a stale session can neither pull nor acknowledge.
CREATE TABLE outbound_barrier (
  producer       text        NOT NULL,
  membership_id  text        NOT NULL,
  session_number bigint      NOT NULL DEFAULT 0 CHECK (session_number >= 0),
  allowed        boolean     NOT NULL DEFAULT false,
  updated_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (producer, membership_id)
);

-- Plan 47g §1: addressing of the producer's journal. The current membership epoch receives new
-- facts; when it changes, an addressing barrier freezes every previous epoch's stream so its
-- unconfirmed tail stays local instead of flowing to the new store (47h reconciliation).
CREATE TABLE outbound_addressing (
  producer      text        PRIMARY KEY,
  authority_id  text        NOT NULL,
  membership_id text        NOT NULL,
  updated_at    timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE outbound_addressing_barrier (
  producer      text        NOT NULL,
  membership_id text        NOT NULL,
  reason        text        NOT NULL DEFAULT '',
  frozen_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (producer, membership_id)
);

-- Facts written while no active membership addressing exists (no live membership or an
-- unavailable source context). They are preserved locally without a receiver assignment until an
-- explicit reconciliation (plan 47h) addresses or disposes of them; they are never sent blindly to
-- a new store.
CREATE TABLE outbound_unassigned (
  change_uid            uuid        PRIMARY KEY,
  producer              text        NOT NULL,
  fact_kind             text        NOT NULL,
  fact_uuid             uuid        NOT NULL,
  fact_revision         bigint        NOT NULL,
  part_index            integer       NOT NULL DEFAULT 0 CHECK (part_index >= 0),
  part_count            integer       NOT NULL DEFAULT 1 CHECK (part_count > 0 AND part_index < part_count),
  payload               bytea         NOT NULL CHECK (octet_length(payload) > 0),
  part_sha256           text          NOT NULL CHECK (part_sha256 ~ '^[0-9a-f]{64}$'),
  payload_sha256        text          NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
  total_length          bigint        NOT NULL CHECK (total_length > 0),
  occurred_at           timestamptz   NOT NULL,
  source_session_number bigint        NOT NULL DEFAULT 0 CHECK (source_session_number >= 0),
  assignment_revision   bigint        NOT NULL DEFAULT 0 CHECK (assignment_revision >= 0),
  config_generation     bigint        NOT NULL DEFAULT 0 CHECK (config_generation >= 0),
  origin                text          NOT NULL,
  reason                text          NOT NULL DEFAULT '',
  created_at            timestamptz   NOT NULL DEFAULT now()
);
CREATE INDEX idx_outbound_unassigned_fact
  ON outbound_unassigned (fact_kind, fact_uuid);

-- Explicit gap report for recovery_required: which positions are missing, what the owner journal
-- still holds and whether the Node backup journal contains candidate positions for the gap.
CREATE TABLE outbound_recovery_report (
  membership_id  text        NOT NULL,
  producer       text        NOT NULL,
  receiver       text        NOT NULL,
  partition      text        NOT NULL,
  receiver_cursor bigint     NOT NULL DEFAULT 0,
  acked_seq      bigint      NOT NULL DEFAULT 0,
  next_seq       bigint      NOT NULL DEFAULT 0,
  gap_from       bigint      NOT NULL DEFAULT 0,
  gap_to         bigint      NOT NULL DEFAULT 0,
  reason         text        NOT NULL DEFAULT '',
  owner_rows     bigint      NOT NULL DEFAULT 0,
  backup_rows    bigint      NOT NULL DEFAULT 0,
  hint           text        NOT NULL DEFAULT '',
  created_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition)
);

-- Plan 47d §3: a durable owner checkpoint and change journal for Node local backups. The backup
-- task reads the mark inside a REPEATABLE READ snapshot of ta_fs and, after all databases are
-- dumped, saves the journal rows between that snapshot mark and the coordinated final mark as a
-- tail part. The mark is dense and transactional: the trigger locks the single owner row, so a
-- rolled-back change gives its number back and a committed change is visible together with its
-- journal row.
CREATE TABLE node_backup_mark (
  owner      text        PRIMARY KEY,
  seq        bigint      NOT NULL DEFAULT 0,
  updated_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO node_backup_mark (owner, seq, updated_at) VALUES ('vmsfs', 0, now());

CREATE TABLE node_backup_journal (
  seq        bigint      PRIMARY KEY,
  table_name text        NOT NULL,
  op         text        NOT NULL CHECK (op IN ('I', 'U', 'D')),
  row_data   jsonb       NOT NULL,
  at         timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX idx_node_backup_journal_at ON node_backup_journal (at);

CREATE FUNCTION node_backup_journal_row() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  next_seq bigint;
  row_json jsonb;
BEGIN
  UPDATE node_backup_mark SET seq = seq + 1, updated_at = now()
  WHERE owner = 'vmsfs'
  RETURNING seq INTO next_seq;
  IF next_seq IS NULL THEN
    RAISE EXCEPTION 'node_backup_mark row for vmsfs is missing';
  END IF;
  IF TG_OP = 'DELETE' THEN
    row_json := to_jsonb(OLD);
  ELSE
    row_json := to_jsonb(NEW);
  END IF;
  INSERT INTO node_backup_journal (seq, table_name, op, row_data)
  VALUES (next_seq, TG_TABLE_NAME, left(TG_OP, 1), row_json);
  -- A backup publishes the tail it needs and prunes older entries; this periodic prune keeps the
  -- journal bounded on an installation that never runs a Node backup.
  IF next_seq % 1000 = 0 THEN
    DELETE FROM node_backup_journal WHERE at < now() - interval '14 days';
  END IF;
  RETURN COALESCE(NEW, OLD);
END;
$$;

CREATE TRIGGER node_backup_journal_clips
  AFTER INSERT OR UPDATE OR DELETE ON clips
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_retention_events
  AFTER INSERT OR UPDATE OR DELETE ON retention_events
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_source_outages
  AFTER INSERT OR UPDATE OR DELETE ON source_outages
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_edge_import_jobs
  AFTER INSERT OR UPDATE OR DELETE ON edge_import_jobs
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_stream
  AFTER INSERT OR UPDATE OR DELETE ON outbound_stream
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_change
  AFTER INSERT OR UPDATE OR DELETE ON outbound_change
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_barrier
  AFTER INSERT OR UPDATE OR DELETE ON outbound_barrier
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_addressing
  AFTER INSERT OR UPDATE OR DELETE ON outbound_addressing
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_addressing_barrier
  AFTER INSERT OR UPDATE OR DELETE ON outbound_addressing_barrier
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_unassigned
  AFTER INSERT OR UPDATE OR DELETE ON outbound_unassigned
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_recovery_report
  AFTER INSERT OR UPDATE OR DELETE ON outbound_recovery_report
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_retention_event_deliveries
  AFTER INSERT OR UPDATE OR DELETE ON retention_event_deliveries
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();

-- Plan 47g §2: outbound queue storage budget, local change numbering and per-stream loss record.
-- The queue budget is separate from the recording reserve and is enforced before inserting a new
-- transport position; accepted positions are never evicted to make room. The loss row exists
-- from the moment the stream is created so exhaustion updates it instead of allocating a position.
CREATE TABLE outbound_storage_budget (
  id           smallint    PRIMARY KEY CHECK (id = 1),
  limit_bytes  bigint      NOT NULL DEFAULT 0 CHECK (limit_bytes >= 0),
  used_bytes   bigint      NOT NULL DEFAULT 0 CHECK (used_bytes >= 0),
  updated_at   timestamptz NOT NULL DEFAULT now()
);
INSERT INTO outbound_storage_budget (id, limit_bytes, used_bytes) VALUES (1, 0, 0);

CREATE TABLE outbound_local_counter (
  producer   text        PRIMARY KEY,
  next_local bigint      NOT NULL DEFAULT 0 CHECK (next_local >= 0),
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE outbound_stream_loss (
  membership_id        text        NOT NULL,
  producer             text        NOT NULL,
  receiver             text        NOT NULL,
  partition            text        NOT NULL,
  active               boolean     NOT NULL DEFAULT false,
  first_local_change   bigint      NOT NULL DEFAULT 0 CHECK (first_local_change >= 0),
  last_local_change    bigint      NOT NULL DEFAULT 0 CHECK (last_local_change >= 0),
  loss_count           bigint      NOT NULL DEFAULT 0 CHECK (loss_count >= 0),
  reason               text        NOT NULL DEFAULT '',
  first_at             timestamptz NULL,
  last_at              timestamptz NULL,
  gap_seq              bigint      NOT NULL DEFAULT 0 CHECK (gap_seq >= 0),
  updated_at           timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (membership_id, producer, receiver, partition)
);

-- Every outbound_change row and unassigned fact counts its payload plus the fixed entry overhead.
-- The trigger keeps the shared budget row exact under concurrent streams and ack/purge deletes.
CREATE FUNCTION outbound_storage_budget_adjust() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
  delta bigint;
BEGIN
  IF TG_OP = 'INSERT' THEN
    delta := octet_length(NEW.payload) + 2048;
  ELSIF TG_OP = 'DELETE' THEN
    delta := -(octet_length(OLD.payload) + 2048);
  ELSE
    delta := (octet_length(NEW.payload) + 2048) - (octet_length(OLD.payload) + 2048);
  END IF;
  UPDATE outbound_storage_budget
  SET used_bytes = GREATEST(0, used_bytes + delta), updated_at = now()
  WHERE id = 1;
  RETURN COALESCE(NEW, OLD);
END;
$$;

CREATE TRIGGER outbound_change_storage_budget
  AFTER INSERT OR UPDATE OF payload OR DELETE ON outbound_change
  FOR EACH ROW EXECUTE FUNCTION outbound_storage_budget_adjust();
CREATE TRIGGER outbound_unassigned_storage_budget
  AFTER INSERT OR UPDATE OF payload OR DELETE ON outbound_unassigned
  FOR EACH ROW EXECUTE FUNCTION outbound_storage_budget_adjust();

CREATE TRIGGER node_backup_journal_outbound_local_counter
  AFTER INSERT OR UPDATE OR DELETE ON outbound_local_counter
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
CREATE TRIGGER node_backup_journal_outbound_stream_loss
  AFTER INSERT OR UPDATE OR DELETE ON outbound_stream_loss
  FOR EACH ROW EXECUTE FUNCTION node_backup_journal_row();
