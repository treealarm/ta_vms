-- The last known recording policy of each camera stream, as this node's archive needs it.
--
-- The archive has to answer questions about a camera that VmsCfg no longer describes (a deleted
-- camera) or cannot describe right now (VmsCfg unreachable): which clips are still inside the
-- pre-record window, and how a clip is retained. That is the node's own archive-maintenance data,
-- not a copy of the configuration: one row per stream, written through whenever the live
-- configuration is read, and kept after the camera is removed.
--
-- state is the last confirmed state of the camera (active | removed) and is updated for every row
-- of the camera together. It exists for diagnostics; cleanup applies the last known policy in
-- both states.
CREATE TABLE camera_policy_snapshots (
  camera_id           uuid     NOT NULL,
  stream_name         text     NOT NULL DEFAULT '',  -- '' when the camera has no streams
  pre_record_seconds  integer  NOT NULL,
  post_record_seconds integer  NOT NULL,
  recording_mode      integer  NOT NULL,             -- Vms.Cfg.RecordingMode: 0 off, 1 continuous, 2 prealarm
  state               text     NOT NULL CHECK (state IN ('active', 'removed')),
  PRIMARY KEY (camera_id, stream_name)
);
