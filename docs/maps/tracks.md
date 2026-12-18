# Recorded tracks

Where and when a camera saw a moving object, drawn on the map. The camera's existing ground
calibration turns the bottom centre of a detection box into a point, the recorder keeps a sampled
history of it, and the operator opens a layer that connects the points into lines.

**It shows where something was seen, not who it is.** A line answers "something of this kind was
here at this time". It never promises that a person who disappears for ten minutes, or appears on
another camera, is the same person. That is the MVP's deliberate boundary, not an omission; the
next levels are listed at the end.

## Identity

One track is `(camera_id, source, detector_track_id)`, plus continuity in time:

- `camera_id` — the camera that saw the object;
- `source` — `cv` or `onvif`; the two detectors number their tracks independently;
- `detector_track_id` — the IoU tracker's number, already present in the live detection stream;
- continuity — a pause longer than 60 s starts a new line on the client. The threshold is above the
  recorder's 30 s heartbeat, so a standing object does not cut its own line.

A detection with `track_id <= 0` is not recorded: without an identity every box of one kind would
merge into one line. If the detector restarts and later reuses the same id with a pause no longer
than 60 s, two different objects share a line. That is accepted here; a stream generation in
`extra_props` is the fix when it becomes a real problem.

## Storage

There is no track table of its own and no schema change. Points live in `track_points`, which the
map already had:

| Column | Track's meaning |
|---|---|
| `object_id` | the camera's node — the anchor of rights, cascade and the tooltip's name |
| `timestamp` | the detection's `DetectedAt` |
| `figure` | the ground point in WGS84 (SRID 4326) |
| `extra_props` | `track_id`, `source`, `kind`, and `label` when the detector sent one |

The producer sends the camera id on the write path (`TrackPoint.camera_id`); VmsMap resolves it
with `CameraObjectId.For` and drops points whose camera has no node, with one warning per batch. A
point written without a camera id keeps the old path: its owner is whatever id it named. Because
the owner is the camera's node, the existing rights filter, cascade delete and object search work
unchanged.

A point without `track_id` is drawn as a single point, never joined to anything.

## Recording

The producer is a hosted service in `VmsPtzTrackingSingleton` (`DetectionTrackRecorder`), the only
service that already holds a detection stream client, the camera's spatial model and a VmsMap
client. It runs its own `ConsumeAsync` for the life of the service; the broadcaster lives in
another process, so a second stream is the only way in. PTZ tracking keeps its own pump untouched.

A detection is written when all of these hold:

- the camera's `store_tracks` is on (see below);
- its kind is `person`, `vehicle` or `animal` — faces and plates sit on a person or a vehicle that
  is already there, and their boxes do not touch the ground;
- it has a box, and the camera has a ground fit that maps the box's bottom centre
  `(x + w/2, y + h)` of the normalised frame to a place. A point beyond the horizon has no ground
  point and is dropped. `placement.range_m` is not used for this: it is the drawing radius of the
  view cone, not the limit of a trustworthy projection.

Sampling keeps a line legible without a point per frame:

- the first point of a track is written immediately;
- the next one needs both a move of at least 1 m and 2 s since the last written point;
- a standing object writes a heartbeat every 30 s, but only while detections keep arriving — it is
  not a presence timer. An object that leaves the frame produces nothing; the client cuts the line
  if the pause exceeds 60 s.

Points are queued in a bounded channel (4096, drop-oldest) whose losses are counted through the
`itemDropped` callback and logged at most once a minute, and written in batches once a second with
a 10 s deadline. A failed batch is logged with its point count and lost; the queue with retries is
out of scope for the MVP. On shutdown the queue drains with a 10 s grace and the remainder is
logged.

The sampling state is updated before the write is confirmed. A lost batch therefore suppresses the
next points of the same track until the object moves — accepted, and noted under risks in the
plan.

## The setting

`CameraSetup.store_tracks` (`optional bool`, field 29) is on for every camera unless an
administrator turns it off in the camera's setup panel. `optional` matters: proto3 cannot tell an
absent bool from `false`, so absence means "no opinion" — a camera created without the field gets
`true`, and an update without it leaves the stored value alone. The column is
`camera_setup.store_tracks boolean NOT NULL DEFAULT true`; the SQL applies the absence with
`COALESCE`. `TrackSettingsCache` caches the camera setup for a minute and invalidates it on
`device-config-changed`. A failed read is not an answer: if an invalidation is followed by an
unreadable VmsCfg, recording stops until the configuration can be read again rather than trusting
the previous, possibly switched-off value.

## Reading and the map

`GetTracksByBox` returns at most 10 000 points, ordered by time with the row id as a second key, so
the cut boundary is stable between identical requests. The query reads one row beyond the limit;
its presence raises `TrackPointList.truncated` and the row is dropped. A newest-first read
therefore always cuts the oldest points of the window, and the map says the picture is incomplete.

The operator's Map tab has a **Tracks** switch beside **Detections** (off by default, remembered in
`localStorage`). With it on, `LiveTracks` asks for the last 15 minutes every 5 s, aborting the
previous request on every tick and on a space change; the store keeps the active request id, so a
late answer cannot overwrite a newer one. A space drawn in made-up coordinates shows a notice
instead of asking. While the live layer is on, the manual period search in the same panel is
disabled — two owners of one track list would race.

The client groups points by `figure.id | source | track_id`, sorts them in time and starts a new
segment after a gap longer than `TRACK_GAP_MS = 60000`. A point without a `track_id` is a group of
its own. Lines are coloured by kind — person purple, vehicle teal, animal amber — and the newest
point of each segment is marked. The tooltip names the camera, the kind and the time range.

## Retention

`TrackRetentionService` in VmsMap runs once an hour and deletes points older than 30 days in
batches of 10 000 rows. It reads the rows to delete by id a batch at a time and deletes them by EF,
avoiding one long transaction on a large table. The pass logs how many it deleted and how long it
took; a database error does not stop the service — the next hour tries again. There is no
partitioning and no volume metric in the MVP.

## Not in the MVP

- Associating detections by distance when the detector's `track_id` changes (level B);
- re-identification between cameras (level C);
- the mobile camera's own route (`geo_from_device`);
- track started/ended events, zone entry and routing;
- search and filtering by `track_id` or class — that would add a column and an index;
- partitioning, volume metrics and live point streaming instead of polling.

## Where it lives

| Part | File |
|---|---|
| recorder, sampling, projection | `dotnet/video/VmsPtzTrackingSingleton/DetectionTrackRecorder.cs`, `TrackSamplingPolicy.cs`, `TrackRecording.cs`, `MapTrackPointSink.cs` |
| setting and its cache | `proto/vms_cfg.proto` (`store_tracks`), `dotnet/core/VmsCfg/Grpc/migrations/0000_init.sql` (`camera_setup.store_tracks`), `TrackSettingsCache.cs` |
| storage, reads, retention | `dotnet/core/VmsMap/Db/Services/TrackService.cs`, `dotnet/core/VmsMap/Db/TrackRetentionService.cs`, `dotnet/core/VmsMap/Domain/GeoDTO/TrackPointPage.cs` |
| map layer, grouping, live layer | `dotnet/web/web_srv.client/src/map/tracks.ts`, `map/TracksLayer.tsx`, `components/operator/tabs/LiveTracks.tsx`, `store/tracksSlice.ts` |

The plan and its decisions: [plans/archive/object-tracks.md](../plans/archive/object-tracks.md).
