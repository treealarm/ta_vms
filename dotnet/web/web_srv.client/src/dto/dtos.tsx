export const toIsoUtc = (value: string) => {
  const date = new Date(value)
  return isNaN(date.getTime()) ? null : date.toISOString()
}

export function toLocalDatetimeInputValue(date: Date) {
  const pad = (n: number) => n.toString().padStart(2, '0')

  return (
    date.getFullYear() +
    '-' +
    pad(date.getMonth() + 1) +
    '-' +
    pad(date.getDate()) +
    'T' +
    pad(date.getHours()) +
    ':' +
    pad(date.getMinutes()) +
    ':' +
    pad(date.getSeconds())
  )
}

// sessionId.ts
export function getTabId(): string {
  const key = 'tab_id'

  let tabId = sessionStorage.getItem(key)
  if (!tabId) {
    tabId = crypto.randomUUID()
    sessionStorage.setItem(key, tabId)
  }

  return tabId
}

export type ApiResponseDto = {
  success: boolean
  message: string
}

export type PlayerStateDto = {
  camera_id: string
  client_id: string
  position_ts?: string
  position_ms?: number|null
}

export type PlayerCommand = 'play' | 'pause' | 'stop' | 'step' | 'step_back' | 'step_forward'

export type PlayerMode = 'unspecified' | 'playing' | 'paused' | 'stopped'

export type PlayerCommandDto = {
  camera_id: string
  client_id: string
  command: PlayerCommand
  step_frames?: number
  speed?: number
}

export type PlayerProgressStateDto = {
  camera_id: string
  client_id: string
  position_ts?: string
  file_path?: string
  start_ts?: string
  duration_ms: number
  position_ms: number
  mode: PlayerMode
}

export type CredentialsDto = {
  user: string
  pass: string
}

export type OnvifConnectionDto = {
  ip: string
  port: number
  xaddr?: string
}

export type DiscoveredDeviceDto = {
  ip: string
  port: number
  endpointUuid: string
  xaddrs: string[]
  hardware?: string
  name?: string
}

export type RecordingMode = 'off' | 'continuous' | 'prealarm'

export type RecordingProfileDto = {
  id: string
  name: string
  mode: RecordingMode
  preRecordSeconds: number
  postRecordSeconds: number
  segmentSeconds: number
  isOverridePreset: boolean
  isBuiltin: boolean
}

// Well-known built-in recording-profile preset IDs (see VmsCfg migration 0001_init.sql)
export const RECORDING_PROFILE_CONTINUOUS_ID = '00000000-0000-0000-0000-000000000001'
export const RECORDING_PROFILE_PREALARM_ID = '00000000-0000-0000-0000-000000000002'
export const RECORDING_PROFILE_OFF_ID = '00000000-0000-0000-0000-000000000003'

export type ScheduleWindowKind = 'weekly' | 'date'

/** Seconds are counted from local midnight in the schedule's timezone (0..86400); endSecond is
 *  exclusive and endSecond <= startSecond means the window wraps past midnight. */
export type ScheduleWindowDto = {
  kind: ScheduleWindowKind
  /** 0=Sunday..6=Saturday; used for 'weekly' windows */
  dayOfWeek: number
  /** 'YYYY-MM-DD'; used for 'date' windows */
  date: string
  startSecond: number
  endSecond: number
}

export type RecordingScheduleDto = {
  id?: string
  name: string
  /** IANA timezone id, e.g. 'America/New_York' */
  timezone: string
  /** Seconds before a window start at which recording is switched on */
  leadInSeconds: number
  windows: ScheduleWindowDto[]
}

/** What video_srv last measured on a running stream. Absent means nothing was measured
 *  recently: the snapshot carries a TTL, so "gone" and "stale" are the same case. */
export type StreamStatsDto = {
  width: number
  height: number
  codec: string
  fps: number
  bitrateBps: number
  /** Unix milliseconds; 0 when the publisher could not say. */
  observedAtMs: number
  /** Which encoder the WebRTC path re-compresses this stream with ("vaapi", "x264"). Empty means
   *  nothing is re-encoded: nobody is watching, or the camera already sends H.264. */
  transcodeEncoder?: string
}

export type CameraStreamDto = {
  streamName: string
  profileToken: string
  path: string
  webRtc: boolean
  recordingProfile?: RecordingProfileDto
  overrideProfile?: RecordingProfileDto
  disabled?: boolean
  /** Whether this stream may be recorded at all. Orthogonal to `webRtc`: watching a stream and
   *  archiving it are separate decisions. Absent means true — an older payload must not be able to
   *  take a stream out of the archive by omission. Use `isRecordable` rather than reading it raw. */
  recordable?: boolean
  /** Resolution the camera declares for this stream's ONVIF profile; 0/absent when not declared.
   *  A seed for adaptive stream choice, never the truth — observed parameters win. */
  declaredWidth?: number
  declaredHeight?: number
  /** Observed parameters, when a fresh measurement exists. These win over `declaredWidth`/
   *  `declaredHeight`, which can go stale without anyone editing the configuration. */
  stats?: StreamStatsDto
  /** Relative URL to our WHEP gateway (proxies to MediaMTX); set by backend when webRtc=true */
  whepUrl?: string
}

/** A stream counts as recordable unless it says otherwise; see `CameraStreamDto.recordable`. */
export const isRecordable = (s: CameraStreamDto): boolean => s.recordable !== false

/** Enabled streams of this camera that are allowed into the archive — the target of every
 *  camera-level recording action, and what the monitor's record button acts on. */
export const recordableStreams = (camera: { streams?: CameraStreamDto[] }): CameraStreamDto[] =>
  (camera.streams ?? []).filter((s) => !s.disabled && isRecordable(s))

/** A stream's frame size and where the number came from. */
export type StreamSize = { width: number; height: number; observed: boolean }

/**
 * The best available frame size for a stream: what video_srv measured, or failing that what the
 * camera declares for its ONVIF profile. Null when neither is known — a stream nobody has watched
 * on a camera that was configured with a plain RTSP path.
 *
 * The order is the point. A declared resolution can go stale without anyone editing the
 * configuration (a different ONVIF profile, a different file), so it is only ever a seed.
 */
export const streamSize = (s: CameraStreamDto): StreamSize | null => {
  if (s.stats && s.stats.width > 0 && s.stats.height > 0)
    return { width: s.stats.width, height: s.stats.height, observed: true }
  if ((s.declaredWidth ?? 0) > 0 && (s.declaredHeight ?? 0) > 0)
    return { width: s.declaredWidth as number, height: s.declaredHeight as number, observed: false }
  return null
}

/**
 * What this stream actually records — the client's statement of the precedence the server applies
 * (`RecordingRules.Effective` in web_srv.Types, `recording_policy_for_stream` in video_srv):
 * a stream that may not be recorded never records, then an open schedule window forces continuous
 * recording, then an override profile, then the base profile.
 *
 * Getting this wrong is visible: the card outlines itself red to say "recording", so a mode that
 * claims more than the server does shows a recording that is not happening.
 */
export const effectiveStreamMode = (
  stream: CameraStreamDto,
  scheduleActive: boolean,
): RecordingMode => {
  if (!isRecordable(stream)) return 'off'
  if (scheduleActive) return 'continuous'
  return (stream.overrideProfile ?? stream.recordingProfile)?.mode ?? 'off'
}

export type CameraSetupDto = {
  cameraId: string
  name: string
  serverId?: string
  /** The camera's recording state: the strongest effective mode across its enabled streams that
   *  are available for recording. */
  recording?: boolean
  recordingMode: RecordingMode
  webRtc: boolean
  path: string
  cred?: CredentialsDto
  onvifConn?: OnvifConnectionDto
  /** True while camera is inside a retention episode from FS (wall clock in [retain_from, retain_until]); new clips ingest as retained */
  activeRetentionWindow?: boolean
  /** An active retention window with no specific stream retains every stream. */
  allStreamsRetained?: boolean
  /** Specific stream names currently retained (an alarm scoped to those streams). */
  retainedStreams?: string[]
  streams?: CameraStreamDto[]
  /** Explicit per-camera MediaMTX override; undefined/null inherits the node default. */
  mediaMtxServerId?: string
  /** Read-only effective MediaMTX destination: explicit override -> node default -> none. */
  effectiveMediaMtxServerId?: string | null
  /** Read-only mirror of the assigned media router's STUN URL, used to build the WHEP ICE config.
   *  undefined/null = no router assigned; empty string = no STUN (LAN only). */
  effectiveWebrtcStunUrl?: string | null
  onvifEventsEnabled?: boolean
  hasOnvifFilters?: boolean
  onvifManaged?: boolean
  armed?: boolean
  enabled?: boolean
  /** True when the camera has an enabled CV watch; gates the live bbox overlay toggle. Not the
   *  device's own ONVIF Analytics service — that is `hasAnalyticsService` on the capabilities. */
  cvWatchEnabled?: boolean
  /** Recording schedules assigned to this camera (uuids). */
  scheduleIds?: string[]
  /** True while one of the assigned schedule windows is open. Recomputed server-side from the wall
   *  clock; while true the camera records continuously, overriding profile and overrides. */
  scheduleActive?: boolean
  /** Which stream to recover from the camera's own storage when the archive has a gap; empty = off. */
  edgeBackfillStream?: string
  /** Drop the object boxes this camera puts in its own RTSP metadata track, before they are
   *  parsed: nothing reaches the archive, the live overlay or the ROI pass. Separate from
   *  switching analytics off on the device, which lives in the camera's ONVIF settings. */
  onvifMetadataDisabled?: boolean
  /** This camera really can move, so it may be driven — manually or by object tracking. An
   *  administrator's word, not the device's: firmware advertises the ONVIF PTZ service whether or
   *  not there is a motor behind it. */
  hasTelemetry?: boolean
  /** Take this camera's place on the map from its own ONVIF position. Off by default: a
   *  hand-placed camera must not drift, and while on, geographic calibration and aiming refuse. */
  geoFromDevice?: boolean
  /** Record where this camera sees moving objects and keep it for the map's history. On by
   *  default; absent in a save means "no opinion", so an older client cannot switch it off. */
  storeTracks?: boolean
  /** Re-encode finished clips with ROI, keeping detector boxes sharp. */
  roiTranscode?: boolean
  /** Hours before a closed clip may be re-encoded; 0 means as soon as possible. */
  roiDelayHours?: number
  roiMinCoverage?: number
  roiMaxCoverage?: number
}

/** What a user may do with a camera. All false = no access. */

/** Effective permission on a camera is the OR of allCameras and the matching cameras entry. */

/** Answer to "what may I do", used to hide affordances. The server still checks every request. */

// GET /api/deployment: anonymous, what a machine looking for its core is told.
export type DeploymentDto = {
  product: string
  distributed: boolean
  coreAddress: string
  enrollmentOpen: boolean
  machine: string
  // SHA-256 of the core's certificate authority, when this web speaks HTTPS on the LAN.
  caFingerprint: string | null
  // The store's durable identity and the roles of its deployment profile.
  siteId: string
  roles: string[]
  // True only for the legacy core/standalone layout that still issues node packages and tokens.
  legacyJoin: boolean
}

export type DeploymentNodeDto = {
  serverId: string
  name: string
  address: string
  mediaMtx: boolean
  // Listed in the core's MEDIA_SERVER_PAIRS: the core itself, or a node joined with a package
  // before the registry existed. It comes back on every start, so it cannot be removed.
  configured: boolean
  enrolledAt: string
  status: string
  // Active rows serve routing and assignment; registered-without-admission rows stay listed.
  active: boolean
  /** The node's default MediaMTX destination, or empty for none. */
  mediaMtxServerId?: string
  /** Node configuration state reported over the link; empty before the first report. */
  configStatus: string
  configDetail: string
  /** Site desired generation and the generation from the Node's last applied state report. */
  configAuthorityGeneration: number
  configAppliedGeneration: number
  configConsumers: DeploymentNodeConsumerDto[]
  /** When the Node activated its applied configuration copy. */
  configAppliedAt?: string | null
  /** Latest local runtime decision observed upward: time, activation reason and effective mode. */
  runtimeActivatedAt?: string | null
  runtimeActivationReason?: string
  runtimeEffectiveMode?: string
}

export type DeploymentNodeConsumerDto = {
  consumerId: string
  generation: number
  /** Execution problem reported by the consumer after a correct reconciliation, if any. */
  error: string
  updatedAt: string | null
}

export type BackupStateDto = {
  enabled: boolean
  periodDays: number
  targetPath: string
  targetVerified: boolean
  targetVerifiedAt: string | null
  ready: boolean
  executorState: string
  executorDetail: string
  executorCheckedAt: string | null
  targetState: string
  targetDetail: string
  targetCheckedAt: string | null
  currentPeriodKey: string
  lastSuccessPeriodKey: string | null
  lastSuccessAt: string | null
  lastSuccessBundlePath: string | null
  lastAttemptPeriodKey: string | null
  lastAttemptState: string | null
  lastAttemptStartedAt: string | null
  lastAttemptError: string | null
  lastAttemptBarrierConfirmed: boolean
}

export type NodeBackupStateDto = {
  serverId: string
  enabled: boolean
  periodDays: number
  targetPath: string
  targetVerified: boolean
  targetVerifiedPath: string
  targetVerifiedAt: string | null
  ready: boolean
  executorState: string
  executorDetail: string
  targetState: string
  targetDetail: string
  lastPeriodKey: string
  lastRunState: string
  lastRunAt: string | null
  lastBundlePath: string
  lastError: string
  observedAt: string | null
}

export type MediaServerNodeDto = {
  serverId: string
  status: string
  /** The VmsOnvif instance on this node; a builtin ONVIF instance's app id matches it. */
  onvifId: string
  /** The node's default MediaMTX destination, or empty; cameras without an override inherit it. */
  mediaMtxServerId?: string
}

export type MediaMtxServerDto = {
  id: string
  name: string
  host: string
  webrtcHost: string
  rtspPort: number
  webrtcPort: number
  apiPort: number
  /** STUN server the browser uses for WHEP; empty = no STUN, LAN host candidates only */
  stunUrl: string
  /** Allowed-node restriction: empty = shared for any node, otherwise only this node; never a default selector. */
  serverId: string
  publishUser: string
  publishPass: string
  readUser: string
  readPass: string
  /** Re-encode HEVC cameras to H.264 before publishing here. False passes H.265 through, which
   *  MediaMTX carries over WebRTC to browsers that can decode it. */
  transcodeHevc: boolean
  /** External server registered by the operator: no Control API / viewer counts. */
  external: boolean
  /** Explicitly shared with other Sites: paths are prefixed with sitePrefix. */
  sharedAcrossSites: boolean
  /** Read-only prefix assigned by VmsCfg: this Site's durable id when shared, else empty. */
  sitePrefix: string
}

/** Built client-side from servers + cameras for Settings tree */
export type ServerInstanceDto = {
  serverId: string
  address: string
  cameras: CameraSetupDto[]
}

export type RecordingDto = {
  filePath: string
  streamName?: string
  startTime: string
  endTime?: string
  sizeBytes: number
  clipUid: string
  /** `live`, or `edge` for a range recovered from the camera's own storage. */
  origin?: string
  /** Re-encoded with ROI: sharp where the detector saw something, compressed harder elsewhere. */
  /** What the ROI pass did: re-encoded it, looked and left it alone because the result
   *  was no smaller, or nothing (never examined, skipped, given up on). */
  roiState?: 'original' | 'recompressed' | 'no_gain'
}

export type RecordingRangeDto = {
  recordings: RecordingDto[]
}

export type RecordingRangesResponseDto = {
  ranges: RecordingRangeDto[]
}

export type RecordingsQueryDto = {
  cameraId: string
  streamName?: string
  timestamp?: string
  fromUtc?: string
  toUtc?: string
  limit?: number
}

export type RecordingsResponseDto = {
  recordings: RecordingDto[]
  nearest?: RecordingDto
}

export type RecordingCoverageGranularity = 'Year' | 'Month' | 'Day'

export type RecordingCoverageQueryDto = {
  cameraId: string
  granularity: RecordingCoverageGranularity
  fromUtc?: string
  toUtc?: string
}

export type RecordingCoverageResponseDto = {
  buckets: string[]
}

/**
 * Timeline coverage: continuous stretches of archive, several cameras per call.
 * Unlike recording-ranges this carries no clips — the timeline only ever needs boundaries.
 */
export type RecordingTimelineQueryDto = {
  cameraIds: string[]
  streamName?: string
  fromUtc: string
  toUtc: string
  /** Gaps at or below this are drawn as continuous — normally the wall time of one screen pixel. */
  minGapMs: number
}

export type RecordingIntervalDto = {
  startTime: string
  endTime: string
  /** `live`, or `edge` for footage recovered from the camera's own storage. */
  origin?: string
  /** Re-encoded with ROI: kept sharp where the detector saw something, compressed harder elsewhere. */
  /** What the ROI pass did: re-encoded it, looked and left it alone because the result
   *  was no smaller, or nothing (never examined, skipped, given up on). */
  roiState?: 'original' | 'recompressed' | 'no_gain'
}

export type RecordingTimelineTrackDto = {
  cameraId: string
  intervals: RecordingIntervalDto[]
}

export type RecordingTimelineResponseDto = {
  tracks: RecordingTimelineTrackDto[]
}

/**
 * One interval a camera's source was unavailable — why the archive has a hole there.
 *
 * Only streams that were supposed to be recording produce one: with recording off nothing was going
 * to be written, so there is nothing to restore from the camera and no gap to report.
 */
export type SourceOutageDto = {
  outageUid: string
  cameraId: string
  streamName?: string
  startedTs: string
  /** Absent = the source is down right now. */
  endedTs?: string
  /** `link_lost` (this camera) or `server_down` (the whole node went quiet). */
  cause: string
  /** `open|filling|filled|exhausted|partial|held|ignored`. */
  state: string
  /** Covered by clips, for display only — decisions are made from the archive itself. */
  filledMs: number
  attempts: number
  message: string
}

export type RetentionEventDto = {
  eventId?: string
  cameraId: string
  streamName?: string
  alarmStartTs: string
  alarmEndTs?: string
  timeoutSeconds?: number
}

export type RetentionEventRowDto = {
  eventId: string
  cameraId: string
  streamName?: string
  alarmStartTs: string
  alarmEndTs?: string
  /**
   * What set the alarm off, in the producer's own words — the ONVIF topic
   * ('tns1:RuleEngine/CellMotionDetector/Motion') for an ONVIF alarm. Absent for producers that
   * name no cause.
   */
  trigger?: string
}

export type RetentionEventsListDto = {
  events: RetentionEventRowDto[]
  hasMore: boolean
  nextBeforeAlarmStart?: string
  nextBeforeEventId?: string
}

// One episode = one retention open->close cycle. Selected by the user; archive/details load by eventUuid.
export type EpisodeDto = {
  eventUuid: string
  eventId: string
  objectId?: string
  cameraId: string
  streamName?: string
  alarmStartTs: string
  alarmEndTs?: string
  /** What set the alarm off — the ONVIF topic for an ONVIF alarm. Absent when none was named. */
  trigger?: string
}

/** An alarm episode as the operator's map sees it. */

/** Alarms running now and those that ended within the window, newest first, with the server's clock. */

// A group = all episodes sharing one eventId (a time-clustered session of one object, possibly
// across cameras). Rendered as a tree row with a "+N" badge; episodes ordered oldest-first.
export type EventGroupDto = {
  eventId: string
  objectId?: string
  representativeCameraId: string
  earliestAlarmStart: string
  latestAlarmStart: string
  episodes: EpisodeDto[]
}

export type RetentionEventGroupsListDto = {
  groups: EventGroupDto[]
  hasMore: boolean
  nextBeforeAlarmStart?: string
  nextBeforeEventId?: string
  incomplete?: boolean
  unavailableSources?: string[]
  retryBeforeAlarmStart?: string
  retryBeforeEventId?: string
}

export type EventClipsResponseDto = {
  clips: RecordingDto[]
}

export type StorageDto = {
  storageId: string
  rootPath: string
  reservedBytes: number
  /** Out of service: kept, with its camera assignments, but taking no new recordings. */
  disabled?: boolean
  /** Cameras recording here. They lose their assignment if it is deleted — the FK cascades. */
  cameraCount?: number
  /** The node that owns the disk. A storage belongs to exactly one node. */
  ownerServerId: string
  /** The UUID the owning node uses for this volume; the Site keeps the mapping stable. */
  localStorageId?: string
}

/** One writable directory on a recording node's disk. `path` is that node's own path style. */
export type DirectoryEntryDto = {
  path: string
  name: string
  freeBytes: number
  totalBytes: number
  /** Only a writable directory can be picked. The rest are listed so their contents stay reachable
   *  — a volume root is routinely off limits while the directory to record into sits inside it. */
  writable: boolean
  /** A file rather than a directory; only present when the caller asked for files. Then totalBytes
   *  is the file's own size and freeBytes is 0. */
  isFile?: boolean
}

export type DirectoryListingDto = {
  path: string
  /** Empty means "up goes back to the volume roots" — also the case for a volume root itself. */
  parentPath: string
  entries: DirectoryEntryDto[]
  /** Non-fatal note from the node: truncated listing, unreadable path, nothing writable found. */
  message: string
  /** Whether `path` itself can be picked as a storage root. */
  writable: boolean
}

export type CameraStorageAssignmentDto = {
  cameraId: string
  storageId: string
  priority: number
}

export type LogQueryDto = {
  from?: string
  to?: string
  limit?: number
  level?: string
  source?: string
  appId?: string
}

export type LogEntryDto = {
  timestamp: string
  level: string
  appId: string
  file: string
  function: string
  message: string
}

export type LogSourceFailureDto = {
  sourceKey: string
  loggerId: string
  serverId?: string | null
  isLocal: boolean
  error: string
}

export type LogResponseDto = {
  logs: LogEntryDto[]
  hasMore: boolean
  unavailableSources?: LogSourceFailureDto[]
}

export type EntityStateDto = {
  service: string
  entityType: string
  entityId: string
  stateJson: string
  lastSeen: string
  stale: boolean
}

/**
 * Uniform grids, plus the classic "feature" layouts: one large cell with smaller ones filling the
 * remaining column and row. '1+5' is a 3x3 with a 2x2 feature, '1+7' a 4x4 with a 3x3 feature —
 * the counts are the usual VMS naming (one big, N small).
 */
export type MonitorLayout = '1x1' | '1x2' | '2x2' | '1+5' | '1+7' | '3x3' | '4x3' | '4x4'

export const MONITOR_LAYOUTS: MonitorLayout[] = ['1x1', '1x2', '2x2', '1+5', '1+7', '3x3', '4x3', '4x4']

export function layoutSlotCount(layout: MonitorLayout): number {
  switch (layout) {
    case '1x1': return 1
    case '1x2': return 2
    case '2x2': return 4
    case '1+5': return 6
    case '1+7': return 8
    case '3x3': return 9
    case '4x3': return 12
    case '4x4': return 16
  }
}

export function layoutColumns(layout: MonitorLayout): number {
  switch (layout) {
    case '1x1': return 1
    case '1x2': return 2
    case '2x2': return 2
    case '1+5': return 3
    case '1+7': return 4
    case '3x3': return 3
    case '4x3': return 4
    case '4x4': return 4
  }
}

export function layoutRows(layout: MonitorLayout): number {
  switch (layout) {
    case '1x1': return 1
    case '1x2': return 1
    case '2x2': return 2
    case '1+5': return 3
    case '1+7': return 4
    case '3x3': return 3
    case '4x3': return 3
    case '4x4': return 4
  }
}

/**
 * How many rows and columns the first slot spans, or 0 for a uniform grid.
 *
 * Only the first slot is placed explicitly; the rest are left to CSS grid auto-placement, which
 * fills the leftover column and bottom row in slot order — exactly the classic arrangement, with
 * no per-slot coordinate table to keep in step with the layout list.
 */
export function layoutFeatureSpan(layout: MonitorLayout): number {
  switch (layout) {
    case '1+5': return 2
    case '1+7': return 3
    default: return 0
  }
}

export type MonitorSlotDto = {
  slotIndex: number
  cameraId: string
  /** Stream this slot is pinned to for the current user; empty means the tile picks one from its
   *  own size. Per operator, unlike `cameraId` — pinning on a shared wall is a private choice. */
  streamName?: string
}

/**
 * 'wall' — the shared, admin-defined video wall. 'investigation' — a private board an operator
 * creates while working through an incident: same grid and timeline, but its own camera set,
 * visible only to its owner, and always in playback.
 */
export type MonitorKind = 'wall' | 'investigation'

export type MonitorDto = {
  monitorId: string
  name: string
  layout: MonitorLayout
  cameraIds: string[]
  slots: MonitorSlotDto[]
  kind: MonitorKind
  /** Server-assigned; empty when authentication is disabled. Ignored on writes. */
  owner: string
}

/**
 * The next larger layout, or null when there is nowhere left to grow — boards grow as cameras are
 * added to them. A feature layout grows into the next feature layout rather than flattening into a
 * uniform grid: growing a board should add room, not silently rearrange what the operator chose.
 */
export function nextLayoutUp(layout: MonitorLayout): MonitorLayout | null {
  switch (layout) {
    case '1x1': return '1x2'
    case '1x2': return '2x2'
    case '2x2': return '3x3'
    case '1+5': return '1+7'
    case '1+7': return '3x3'
    case '3x3': return '4x3'
    case '4x3': return '4x4'
    case '4x4': return null
  }
}

export type OnvifCameraEntryDto = {
  cameraId: string
  subscribed: boolean
  pollTimeoutSeconds: number
  messageLimit: number
}

export type CameraArmedDto = {
  cameraId: string
  armed: boolean
}

/** Classes the CV detector can be configured to look for — the choices offered on a watch. */
export type AnalyticsDetectionClass = 'person' | 'face' | 'vehicle' | 'license_plate'

/**
 * Every class a detection can actually arrive with. A superset of the watch classes: a camera's own
 * analytics reports kinds the CV detector has no model for ('animal' is part of ONVIF's own
 * vocabulary), and anything it cannot place at all still gets drawn as 'unknown'.
 */
export type AnalyticsDetectionKind = AnalyticsDetectionClass | 'animal' | 'unknown'

export const ANALYTICS_DETECTION_CLASSES: AnalyticsDetectionClass[] = ['person', 'face', 'vehicle', 'license_plate']

export type AnalyticsWatchDto = {
  cameraId: string
  streamName: string
  enabled: boolean
  classes: AnalyticsDetectionClass[]
  minConfidence: number
  sampleFps: number
  /** Read-only; populated from camera armed state */
  armed: boolean
  /** Debug: video_a attaches a JPEG of each detection to the event stream */
  attachDebugCrops: boolean
  /** Seconds of recording kept after the last detection before the event closes itself. */
  timeoutSeconds: number
  /** Persist this camera's detection embeddings for forensic similarity search. */
  storeEmbeddings: boolean
}

export type PtzCalibrationDto = {
  cameraId: string
  panDx: number
  panDy: number
  tiltDx: number
  tiltDy: number
  confidence: number
  calibratedAt?: string
  method: string
}

export type AnalyticsDetectionDto = {
  uid: string
  eventId: string
  eventUuid: string
  objectId?: string
  cameraId: string
  trackId: number
  kind: AnalyticsDetectionKind
  confidence: number
  detectedAt: string
  plateText?: string
  hasCrop: boolean
}

export type DetectionIdProbeDto = {
  detectionUid: string
}

export type ArchiveTrackProbeDto = {
  cameraId: string
  trackId: number
  ts: string
  kind?: AnalyticsDetectionKind
}

export type SearchSimilarDetectionsRequestDto = {
  detection?: DetectionIdProbeDto
  archive?: ArchiveTrackProbeDto
  image?: ImageProbeDto
  fromTs: string
  toTs: string
  minScore?: number
  limit?: number
  cameraIds?: string[]
}

export type BoundingBoxDto = {
  x: number
  y: number
  width: number
  height: number
}

export type ImageProbeDto = {
  jpegBase64: string
  kind: AnalyticsDetectionKind
  bbox?: BoundingBoxDto
  detectFirst?: boolean
}

export type SimilarDetectionHitDto = {
  detection: AnalyticsDetectionDto
  score: number
}

export type AnalyticsActivityEntryDto = {
  cameraId: string
  trackId: number
  kind: AnalyticsDetectionKind
  confidence: number
  bboxX: number
  bboxY: number
  bboxWidth: number
  bboxHeight: number
  detectedAt: string
  plateText?: string
  /** Base64 JPEG; absent when the watch has no debug crops enabled */
  cropJpegBase64?: string
  /** false = seen by the detector but dropped by debounce/armed check */
  persisted: boolean
  /** Re-identification label of the physical object, when resolved for this track */
  objectId?: string
  /**
   * Where the box came from: 'cv' (the video_a detector) or 'onvif' (the camera's own Scene
   * Description). The two number their tracks independently, so a camera running both needs this
   * in the overlay's key or the boxes overwrite each other.
   */
  source: AnalyticsDetectionSource
  /**
   * The producer's own word for the class when it says more than `kind` does — 'Truck' under
   * vehicle, 'Bag' under unknown. ONVIF lets cameras report free-form classes alongside its
   * five-value enum, so this is where the detail that does not fit `kind` survives.
   */
  label?: string
}

export type AnalyticsDetectionSource = 'cv' | 'onvif'

/** One object as its producer saw it, normalized 0..1 from the top-left corner. */
export type ArchiveMetadataBoxDto = {
  trackId: number
  kind: AnalyticsDetectionKind
  confidence: number
  bboxX: number
  bboxY: number
  bboxWidth: number
  bboxHeight: number
  label?: string
  plateText?: string
}

/** Everything one producer saw at one instant, on the same wall clock the playlist's PDT carries. */
export type ArchiveMetadataFrameDto = {
  ts: string
  boxes: ArchiveMetadataBoxDto[]
}

/**
 * Frames from one producer, ascending by time. The two sources stay apart all the way to the
 * renderer: they number their tracks independently, and their timestamps come off different clocks.
 */
export type ArchiveMetadataSourceDto = {
  source: AnalyticsDetectionSource
  frames: ArchiveMetadataFrameDto[]
}

export type ArchiveMetadataResponseDto = {
  sources: ArchiveMetadataSourceDto[]
}

export type ArchiveMetadataCoverageDto = {
  hasCv: boolean
  hasOnvif: boolean
}

/**
 * An ONVIF event shown over live video. Carries no geometry: cameras whose analytics is cell motion
 * or tamper have nothing to outline, and the event is the whole statement they can make.
 */
export type LiveCameraEventDto = {
  cameraId: string
  /** Full ONVIF topic, the same string the alarm filters are written against. */
  topic: string
  /** Short name from the last topic segment ('Motion', 'Tamper'). */
  label: string
  /** True when the condition started, false when it cleared. */
  active: boolean
  /** True when the event matched one of the camera's alarm filters. Subscribing is what puts an
   *  event on this stream; matching is only what makes it worth keeping a clip for. */
  matched: boolean
  receivedAt: string
}

/** The server-side CV detector (video_a) watching this camera. */
export type CvSourceDto = {
  enabled: boolean
  streamName: string
  classes: string[]
  minConfidence: number
  sampleFps: number
  timeoutSeconds: number
  attachDebugCrops: boolean
  storeEmbeddings: boolean
}

/** The camera's own object boxes. Two halves that must not be collapsed into one. */
export type OnvifMetadataSourceDto = {
  /** Whether we consume the boxes the camera sends. */
  accepted: boolean
  /** Whether the device is configured to stream boxes at all. Null = not probed yet, which is
   *  deliberately distinct from a confident "no". */
  deviceEmits: boolean | null
}

export type OnvifEventsSourceDto = {
  /** False when the camera has no subscription row at all — not the same as managed-but-off. */
  managed: boolean
  subscribed: boolean
  pollTimeoutSeconds: number
  messageLimit: number
  filterCount: number
}

/** Every source that can raise a detection for one camera, as the Detections tab renders it. */
export type CameraAnalyticsSourcesDto = {
  cameraId: string
  /** Null when the camera has no analytics watch at all — different from having one switched off. */
  cv: CvSourceDto | null
  onvifMetadata: OnvifMetadataSourceDto
  onvifEvents: OnvifEventsSourceDto
}

export type OnvifAlarmFilterDto = {
  id?: string
  cameraId: string
  filterText: string
  textFilter?: string
  timeoutSeconds: number
}

export type OnvifEventRecordDto = {
  receivedAt: string
  topic: string
  payloadXml: string
  cameraId?: string
}

export type ObservedTopicDto = {
  topic: string
  firstSeen: string
  lastSeen: string
}

export type VideoEncoderConfigDto = {
  token: string
  name: string
  encoding: string
  width: number
  height: number
  frameRateLimit: number
  bitrateLimit: number
  govLength: number
  h264Profile: string
  quality: number
}

export type VideoEncoderConfigOptionsDto = {
  encoding: string
  resolutions: { width: number; height: number }[]
  minFrameRate: number
  maxFrameRate: number
  minBitrate: number
  maxBitrate: number
  minGovLength: number
  maxGovLength: number
  h264Profiles: string[]
}

export type AudioEncoderConfigDto = {
  token: string
  name: string
  encoding: string
  bitrate: number
  sampleRate: number
}

export type AudioEncoderConfigOptionsDto = {
  encoding: string
  bitrates: number[]
  sampleRates: number[]
}

export type PtzPresetDto = {
  token: string
  name: string
}

export type DeviceInfoDto = {
  manufacturer: string
  model: string
  firmwareVersion: string
  serialNumber: string
  hardwareId: string
}

export type DeviceCapabilitiesDto = {
  hasPtz: boolean
  hasImaging: boolean
  hasEvents: boolean
  hasAudio: boolean
  hasRelayOutputs: boolean
  hasDigitalInputs: boolean
  /** Camera runs its own analytics engine (ONVIF ver20 Analytics) — gates the Metadata tab. */
  hasAnalyticsService: boolean
}

// ── ONVIF Profile M: metadata / analytics ───────────────────────────────────

export type MetadataConfigDto = {
  token: string
  name: string
  /** The flag that decides whether the metadata track carries object boxes at all. */
  analytics: boolean
  ptzStatus: boolean
  events: boolean
  geoLocation: boolean
  shapePolygon: boolean
  sessionTimeout?: string
  compressionType?: string
  /** Profiles this configuration is attached to; empty means it changes no stream. */
  attachedProfileTokens: string[]
}

export type MetadataConfigsResponseDto = {
  configs: MetadataConfigDto[]
  /** The camera's own wording when it refused; the list is empty in that case. */
  error?: string
}

export type MetadataConfigOptionsDto = {
  supportsPtzStatus: boolean
  compressionTypes: string[]
  error?: string
}

export type OnvifAnalyticsConfigDto = {
  token: string
  name: string
  attachedProfileTokens: string[]
}

export type OnvifAnalyticsConfigsResponseDto = {
  configs: OnvifAnalyticsConfigDto[]
  error?: string
}

export type AnalyticsSimpleItemDto = {
  name: string
  value: string
}

/** A configured analytics module or rule on the camera. */
export type OnvifAnalyticsModuleDto = {
  name: string
  type: string
  simpleItems: AnalyticsSimpleItemDto[]
  /**
   * Structured parameters (polygons, line segments, schedules). Not modelled beyond name + XML:
   * they have no fixed schema across vendors, and they must round-trip untouched or a Modify would
   * silently drop whatever the UI did not understand. The name is the camera's label for the slot
   * ('Field') and is independent of the XML inside it ('Polygon') — deriving one from the other
   * renames the parameter.
   */
  elementItems: AnalyticsElementItemDto[]
}

export type AnalyticsElementItemDto = {
  name: string
  xml: string
}

export type OnvifAnalyticsModulesResponseDto = {
  modules: OnvifAnalyticsModuleDto[]
  error?: string
}

export type AnalyticsParameterDescriptionDto = {
  name: string
  type: string
}

/**
 * How the camera lays out its motion-detection cells. An ActiveCells bitmask is a flat run of bits;
 * only these two numbers say which cell is where. Optional in ONVIF and absent on many firmwares,
 * so a UI must be able to do without it.
 */
export type AnalyticsCellLayoutDto = {
  columns: number
  rows: number
}

export type OnvifAnalyticsModuleDescriptionDto = {
  type: string
  maxInstances?: string
  parameters: AnalyticsParameterDescriptionDto[]
  cellLayout?: AnalyticsCellLayoutDto
}

export type OnvifAnalyticsModuleDescriptionsResponseDto = {
  descriptions: OnvifAnalyticsModuleDescriptionDto[]
  error?: string
}

export type RelayMode = 'monostable' | 'bistable'
export type IdleState = 'open' | 'closed'

// ONVIF has no getter for a relay's current logical (active/inactive) state: the getter returns
// configuration only. The state travels as Device/Trigger property events, which VmsOnvif caches
// and serves back as `liveActive`. It is null until the camera has reported the device — which is
// not the same as inactive, and must not be presented as such.
export type RelayOutputDto = {
  token: string
  mode: RelayMode
  idleState: IdleState
  delayMs: number
  /** The state the relay has, or — while `livePending` — the state it was told to take. */
  liveActive: boolean | null
  /** The camera has not confirmed the command yet; `liveActive` is the wish, not a report. */
  livePending: boolean
  /** False when the caller has no control right on this camera. */
  canControl: boolean
}

export type RelayOutputOptionsDto = {
  token: string
  supportedModes: RelayMode[]
  discrete: boolean
  minDelayMs: number
  maxDelayMs: number
  discreteDelaysMs?: number[]
}

// idleState is null when the camera didn't report it at all. liveActive is the logical state the
// camera last announced (Device/Trigger/DigitalInput), null until it has announced one.
/** Where an input's effective arming came from: its own mode, an armed zone, or the camera. */
// Where an effective arming came from. A device answers "explicit" (its own mode or flag),
// "space" (the zone above the camera's reference replica) or "camera" (the flag standing in for an
// input). A container answers "explicit" (set on its own node), "inherited" (set on an ancestor)
// or "none" (nobody above it is armed).
export type ArmSource = 'explicit' | 'space' | 'camera' | 'inherited' | 'none'

export type DigitalInputDto = {
  token: string
  idleState: IdleState | null
  liveActive: boolean | null
  /** The configured mode, null when no administrator configured this input. */
  armMode: DeviceArmMode | null
  /** Whether a contact raises an alarm; null when there is no settings row to follow. */
  alarmEnabled: boolean | null
  /** What the mode actually resolves to. null means unknown, never "off guard". */
  armed: boolean | null
  armingSource: ArmSource | null
  /** Excluded from an armed zone rather than simply off. */
  bypassed: boolean
  /** When the exclusion ends; null for an indefinite one. */
  bypassUntil: string | null
  /** False when the caller has no control right on this camera: the switch is shown, not usable. */
  canControl: boolean
}

/** What kind of object the control list holds: the camera itself, or one of its parts. */
export type ControlObjectKind = 'device' | 'digital_input' | 'relay' | (string & {})

/** What a part reports right now; '' means the device has not reported one (or it is a camera). */
export type ControlObjectState = '' | 'open' | 'closed' | 'active' | 'inactive'

/**
 * What an object can be asked to do. Capability, not availability: `configured` and `canControl`
 * say whether it may be asked right now, and both surfaces — the object's own and its group's —
 * read this one description.
 */
export type ControlCapabilitiesDto = {
  /** The arming modes the object accepts; empty when it takes no part in arming (a relay). */
  armingModes: ArmMode[]
  /** The part is a relay output, which is switched rather than guarded. */
  relayOutput: boolean
}

// One row of the operator's control panel: an object of a space, what it is configured as and what
// it currently resolves to. Addressed by source, not by camera: a fire panel's loops will arrive
// with a source_kind of their own.
export type ControlObjectDto = {
  objectId: string
  kind: ControlObjectKind
  sourceKind: string
  sourceId: string
  partKind: string
  partToken: string
  name: string
  deviceName: string
  spaceId: string
  spaceName: string
  state: ControlObjectState
  /** The administrator's mode; 'inherit' also when no settings row exists — see `configured`. */
  armMode: DeviceArmMode
  alarmEnabled: boolean
  /** False when no administrator configured this part: there is no row to write a mode to. */
  configured: boolean
  /** What the row can be asked to do; the availability around it is `configured`/`canControl`. */
  capabilities: ControlCapabilitiesDto
  /** What it resolves to right now: a camera and a sensor answer the same scheme. */
  armed: boolean
  armingSource: ArmSource | ''
  /** The zone this arming answer belongs to, including one a bypass excludes it from. */
  armingSourceObjectId: string
  canControl: boolean
  /** Excluded from an armed zone rather than simply off. */
  bypassed: boolean
  /** When the exclusion ends; null for an indefinite one. */
  bypassUntil: string | null
}

export type ControlObjectCursorDto = {
  afterName: string
  afterId: string
}

export type ControlObjectPageDto = {
  objects: ControlObjectDto[]
  hasMore: boolean
  next?: ControlObjectCursorDto | null
}

/** The three modes a node is written with; `inherit` is the absence of a property on a container. */
export type ArmMode = 'inherit' | 'armed' | 'disarmed'

/** What one node's guard switch needs. `mode` is what is set on the node itself, `armed`/`source`
 * what it actually resolves to, and `sourceObjectId` names the zone that settled it. */
export type NodeArmingDto = {
  objectId: string
  armable: boolean
  configured: boolean
  mode: ArmMode | ''
  armed: boolean
  source: ArmSource | ''
  sourceObjectId: string
  /** Excluded from an armed zone rather than simply off. */
  bypassed: boolean
  /** When the exclusion ends; null for an indefinite one. */
  bypassUntil: string | null
  modes: ArmMode[]
}

export type AlarmRejectionDto = {
  alarmId: string
  reason: 'armed' | 'already_acknowledged' | 'closed' | 'not_found'
}

export type AcknowledgeZoneResultDto = {
  acknowledged: number
  rejected: AlarmRejectionDto[]
}

// Where the camera says it stands. found=false means it reports no location at all; an individual
// coordinate the camera omitted stays null rather than becoming zero.
export type CameraGeoLocationDto = {
  found: boolean
  lat: number | null
  lon: number | null
  elevationM: number | null
}

export type DigitalInputOptionsDto = {
  token: string
  idleStateConfigurable: boolean
}

// What the operator configured for one part. A missing row means the defaults: inherit the
// camera's arming, no alarm. Arming fields are inputs-only — a relay is driven, not watched.
export type DeviceArmMode = 'inherit' | 'armed' | 'disarmed'

/**
 * A camera's arming the way a sensor's is decided: `inherit` follows the zone the camera stands in,
 * the other two are explicit. Its flag is what VmsOnvif and the routing gateway read.
 */
export type CameraArmMode = 'inherit' | 'armed' | 'disarmed'

export type CameraArmStateDto = {
  armed: boolean
}

/**
 * The settings of a logical device object: the mode its arming is decided with and, for a digital
 * input, the contact state that raises an alarm. `armed` and `armingSource` are what they resolve
 * to right now, so the card can say "via the zone" without computing it.
 */
export type ObjectSettingsDto = {
  objectId: string
  sourceKind: string
  sourceId: string
  partKind: 'device' | 'digital_input' | 'relay' | string
  partToken: string
  armMode: CameraArmMode
  armModes: CameraArmMode[]
  triggerOn: 'open' | 'closed' | null
  triggerModes: Array<'open' | 'closed'>
  alarmEnabled: boolean
  configured: boolean
  armed: boolean
  armingSource: ArmSource | ''
  armingSourceObjectId: string
  bypassed: boolean
  bypassUntil: string | null
}

export type ObjectSettingsBody = {
  /** Empty leaves the mode as it is: a card that edits only the alarm rule sends nothing about it. */
  armMode?: CameraArmMode | ''
  triggerOn?: 'open' | 'closed' | ''
  alarmEnabled?: boolean
}

export type DeviceSettingsDto = {
  cameraId: string
  kind: 'digital_input' | 'relay'
  token: string
  name: string
  armMode: DeviceArmMode
  triggerOn: IdleState | null
  alarmEnabled: boolean
}

// ── Event routing ─────────────────────────────────────────────────────────
// A reaction configured in Admin → Event routing. The selector and each action's parameters are
// JSON strings: VmsCfg validates them on save, so an unknown key is refused there instead of being
// silently ignored by the router at run time.

export type SubscriptionActionDto = {
  position?: number
  /** "retain_recording" | "set_relay" | "emit_event" | "raise_alarm". */
  kind?: string
  params?: string
}

export type EventSubscriptionDto = {
  id?: string
  name?: string
  enabled?: boolean
  /** A name from the map's journal dictionary: sensor, relay, analytics, device_state, alarm_* or alarm. */
  eventName?: string
  /** JSON selector: {"object_ids":[],"camera_ids":[],"kinds":[],"tokens":[],"props":{}}. */
  sourceFilter?: string
  /** "any" | "armed" | "disarmed". */
  armedCondition?: string
  cooldownMs?: number
  version?: number
  actions?: SubscriptionActionDto[]
  /** Where the subscription runs: "local" (on a Node) or "site_only" (plan 47e §3.3). */
  executionScope?: string
  /** Why: node:<server_id>, any_node, or a site-only reason code such as cross_node. */
  executionDetail?: string
}

export type FloatRangeDto = { min: number; max: number }

export type ImagingSettingsDto = {
  brightness?: number | null
  contrast?: number | null
  colorSaturation?: number | null
  sharpness?: number | null
}

export type ImagingOptionsDto = {
  brightness?: FloatRangeDto | null
  contrast?: FloatRangeDto | null
  colorSaturation?: FloatRangeDto | null
  sharpness?: FloatRangeDto | null
}

// ── Camera-side (SD card) archive, ONVIF Profile G ────────────────────────────
// Timestamps stay ISO 8601 strings: they come from the device and are only displayed or echoed
// back, so parsing them into Date would invent precision the camera never reported.

export type EdgeCapabilitiesDto = {
  recording: boolean
  search: boolean
  replay: boolean
  /** Both search and replay — the minimum for browsing and importing. */
  supported: boolean
  dynamicRecordings: boolean
  dynamicTracks: boolean
  storageConfiguration: boolean
  auxiliaryCommands: boolean
  maxRecordings: number
  supportedAuxiliaryCommands: string[]
  /** Why Profile G is unavailable, when it is. Shown instead of empty panels. */
  message: string
}

export type EdgeSummaryDto = {
  dataFrom: string
  dataUntil: string
  numberRecordings: number
  supported: boolean
  message: string
  /** Camera clock minus ours, in ms, measured while answering. Null = the camera does not report
   *  its time, and then these timestamps are the camera's own uncorrected scale. */
  clockOffsetMs?: number | null
}

export type EdgeTrackDto = {
  trackToken: string
  trackType: string
  description: string
  dataFrom: string
  dataTo: string
}

export type EdgeRecordingDto = {
  recordingToken: string
  sourceName: string
  sourceDescription: string
  earliestRecording: string
  latestRecording: string
  content: string
  recordingStatus: string
  tracks: EdgeTrackDto[]
}

export type EdgeRecordingsDto = {
  recordings: EdgeRecordingDto[]
  message: string
  /** Camera clock minus ours, in ms, measured while answering. Null = the camera does not report
   *  its time, and then these timestamps are the camera's own uncorrected scale. */
  clockOffsetMs?: number | null
}

export type EdgeIntervalDto = {
  recordingToken: string
  trackToken: string
  startTime: string
  endTime: string
}

export type EdgeIntervalsDto = {
  intervals: EdgeIntervalDto[]
  searched: boolean
  message: string
  /** Camera clock minus ours, in ms, measured while answering. Null = the camera does not report
   *  its time, and then these timestamps are the camera's own uncorrected scale. */
  clockOffsetMs?: number | null
}

export type EdgeRecordingJobDto = {
  jobToken: string
  recordingToken: string
  mode: string
  sourceToken: string
}

export type EdgeRecordingConfigurationDto = {
  recordingToken: string
  sourceId: string
  sourceName: string
  sourceLocation: string
  sourceDescription: string
  sourceAddress: string
  content: string
  /** ISO 8601 duration; PT0S means unlimited retention on the device. */
  maximumRetentionTime: string
}

export type EdgeRecordingJobsDto = {
  jobs: EdgeRecordingJobDto[]
  configurations: EdgeRecordingConfigurationDto[]
  message: string
}

export type EdgeStorageConfigurationDto = {
  token: string
  type: string
  localPath: string
  storageUri: string
  user: string
}

export type EdgeStorageDto = {
  configurations: EdgeStorageConfigurationDto[]
  supported: boolean
  formatSupported: boolean
  /** The exact vendor auxiliary command a format would send — shown before confirming. */
  formatCommand: string
  message: string
}

export type EdgeImportRequestDto = {
  recordingToken: string
  streamName?: string
  startTime: string
  endTime: string
  /** Start of the recording the token addresses; the RTSP seek is an offset from it. */
  recordingStartTime: string
  exportToFile?: boolean
  segmentSeconds?: number
}

export type EdgeImportJobState = 'running' | 'completed' | 'failed' | 'cancelled' | 'unknown'

export type EdgeImportJobDto = {
  jobId: string
  cameraId: string
  streamName: string
  state: EdgeImportJobState
  startTime: string | null
  endTime: string | null
  /** Wall clock reached so far; progress is its position within [startTime, endTime]. */
  position: string | null
  clipsWritten: number
  bytesWritten: number
  message: string
  exportPath: string
}

export type EdgeExportDto = {
  relPath: string
  cameraId: string
  sizeBytes: number
  createdAt: string | null
}

export type EdgeExportLinkDto = {
  /** Relative URL carrying a sealed grant; usable directly as a media element source. */
  url: string
  expiresAt: string
}

/** One box on the live overlay, as the tracking service names it. */
export interface TrackingTargetDto {
  source: AnalyticsDetectionSource
  trackId: number
  kind: string
}

/** What the automatic "keep this object centred" loop is doing on one camera. */
export interface PtzTrackingStateDto {
  cameraId: string
  active: boolean
  /** Absent while the mode is armed but nothing has been acquired yet. */
  target?: TrackingTargetDto | null
  /** The operator named this target, rather than it being picked up automatically. */
  explicitTarget: boolean
  targetSeenAt?: string | null
  /** Last PTZ failure; empty while the camera is obeying. */
  lastError: string
  /** Whose picture this camera follows; absent when it is its own. */
  masterCameraId?: string | null
}

/**
 * Whether a camera follows objects on its own, and which ones it prefers.
 *
 * Configuration rather than a control: a camera with this on moves by itself around the clock,
 * whether or not anyone has the monitor open, and comes back doing so after a restart.
 */
export interface PtzTrackingPolicyDto {
  enabled: boolean
  /** In priority order; the first of these in the picture is followed. Empty means any object. */
  kinds: string[]
  /** Which producers of boxes to follow: "cv" and/or "onvif". Empty means either. */
  sources: AnalyticsDetectionSource[]
  /** Whose objects to follow. Null/absent is the camera's own picture. */
  masterCameraId?: string | null
}

/** Which way a slave is driven to the place a master's object maps to. */
export type PtzSlaveBindingMethod = 'absolute' | 'presets' | 'geo'

/**
 * One marked correspondence: a spot in the master's frame, and where the slave was pointing.
 *
 * Both a position and a preset is the normal case, not redundancy — one trip to the spot yields
 * both — and it is what lets the method be changed later without marking the zones out again.
 */
export interface PtzSlaveBindingPointDto {
  /** 0..1 from the left of the master's frame. */
  masterX: number
  /** 0..1 from the top. The spot on the ground, not the middle of an object. */
  masterY: number
  /** Where the slave looked, if the camera would say. Its own units, uninterpreted. */
  pan?: number | null
  tilt?: number | null
  presetToken?: string | null
  presetName?: string | null
  /**
   * How far the rest of the survey lands from this point when it is left out of the fit — so a
   * point that stands out is one marked wrong. Null where the survey is too small to check it, or
   * the point has no position. Read-only: computed on the way out, ignored on the way in.
   */
  residual?: number | null
}

/** How a slave is aimed at the objects its master sees. */
export interface PtzSlaveBindingDto {
  masterCameraId: string
  method: PtzSlaveBindingMethod
  calibratedAt?: string | null
  points: PtzSlaveBindingPointDto[]
  /** Why this binding cannot aim the camera as it stands; null when it can. */
  unusable?: string | null
}

/** Where a test aim sent the camera. */
export interface PtzSlaveAimResultDto {
  pan?: number | null
  tilt?: number | null
  presetToken?: string | null
  presetName?: string | null
  /** Outside the marked area, so the mapping is continuing the measurements rather than interpolating. */
  extrapolated: boolean
  /** The zoom it was sent with, on a method that commands a position. */
  zoom?: number | null
}

/** Where a camera says it is pointing. Its own units. */
export interface PtzStatusDto {
  /** False when the camera would not answer. Answering is not proof the numbers move with it. */
  available: boolean
  pan: number
  tilt: number
  zoom: number
  moving: boolean
  error: string
}

// ── Maps & plans ────────────────────────────────────────────────────────────
// A space is one world things are placed in: a real map, or a plan nested in another space. Every
// position is WGS84 plus a height in metres above the floor of its space; a space's elevationM is
// that floor's height above the ground. A plan in made-up coordinates uses WGS84 made up around (0, 0).

export type GeoPointDto = { lat: number; lon: number }

/** Three corners of a plan image in its space — an affine placement. */
export type PlanCornersDto = { topLeft: GeoPointDto; topRight: GeoPointDto; bottomLeft: GeoPointDto }

export type SpacePlanDto = {
  corners: PlanCornersDto
  widthPx: number
  heightPx: number
  mime: string
  /** Changes whenever the image does; part of the image URL so a cached copy is never stale. */
  etag: string
}

/** 'map' is a root over map tiles, in real coordinates; 'plan' is drawn on its own picture. */
export type SpaceKind = 'map' | 'plan'

/** A rectangle, by its south-west and north-east corners. */
export type GeoBoundsDto = { southWest: GeoPointDto; northEast: GeoPointDto }

export type SpaceDto = {
  id?: string | null
  /** Null for a root. */
  parentId?: string | null
  name: string
  kind: SpaceKind
  /** Spaces share geometry when they are the same one or both are real. */
  realCoordinates: boolean
  /** Order among siblings: the floors of a building, bottom to top. */
  ordinal: number
  elevationM: number
  /** What the space shows when it is opened. */
  view: GeoBoundsDto
  /** Where it lies on its parent, in the parent's coordinates; empty when none is drawn. */
  footprint: GeoPointDto[]
  /** Read-only here: a plan is uploaded and aligned through its own endpoints. */
  plan?: SpacePlanDto | null
}

export type DevicePlacementDto = {
  deviceId: string
  /** The registry kind: camera, fire_panel, ... */
  kind: string
  /** The replica carrying the placement: the node the editor selects and removes. */
  nodeId: string
  /** The device's canonical node; a non-camera kind's rights are checked against it. */
  deviceNodeId: string
  spaceId: string
  /** Where the device really stands. For a camera, aiming and calibration go by it; its other
   *  placements are pictures of it. */
  isReference: boolean
  lat: number
  lon: number
  /** A camera's, like the three fields below it; absent for another kind. */
  heightM?: number | null
  /** Compass bearing of the optical axis: 0 = north, clockwise. */
  headingDeg?: number | null
  /** Only draw the view cone, like rangeM. */
  hfovDeg?: number | null
  rangeM?: number | null
}

/** A named point with a known position, used to calibrate cameras. */
export type LandmarkDto = {
  id?: string | null
  spaceId: string
  name: string
  lat: number
  lon: number
  heightM: number
}

export type PtzGeoObservationDto = {
  landmarkId: string
  /** The camera's own units, as /api/ptz/status reported them. */
  pan: number
  tilt: number
  /** The zoom a slave uses for an object at this landmark's distance, camera units; absent when none was recorded. */
  zoom?: number | null
  /** Leave-one-out miss; null/absent when the rest cannot be fitted without this one. */
  panResidual?: number | null
  tiltResidual?: number | null
  /** From the camera to the landmark. Read-only, like the residuals. */
  distanceM?: number | null
}

export type PtzGeoCalibrationDto = {
  observations: PtzGeoObservationDto[]
  /** Null when the tracking service could not be asked. */
  fitted?: boolean | null
  error?: string | null
}

/** Where a landmark stands on the ground in a fixed camera's picture, 0..1 across and down the frame. */
export type GroundObservationDto = {
  landmarkId: string
  x: number
  y: number
  /** How far the fit of all the marks puts this landmark, in metres; absent with only four marks. */
  residualM?: number | null
}

/**
 * Row-major 3×3 from the normalised frame to WGS84: (x, y, 1) maps to (lat·w, lon·w, w); a point
 * with w ≤ 0 is beyond the horizon.
 */
export type GroundMatrix = number[]

export type GroundCalibrationDto = {
  observations: GroundObservationDto[]
  /** Null when the tracking service could not be asked. */
  fitted?: boolean | null
  error?: string | null
  matrix?: GroundMatrix | null
}

export type GroundProjectionDto = {
  cameraId: string
  matrix: GroundMatrix
}

export type PtzGeoAimResultDto = {
  pan: number
  tilt: number
  azimuthDeg: number
  elevationDeg: number
  distanceM: number
  extrapolated: boolean
  /** From the camera's zoom samples by that distance; 0, the wide end, without any. */
  zoom: number
}

/** An integration as the device tree groups it. */
export type IntegrationDto = {
  id: string
  apiVersion: number
  lastSeenAt: string | null
  /** At least one instance is fresh; it does not promise a route for a particular device. */
  available: boolean
  /** There are no instances: the built-in manifest, which is neither up nor down. */
  builtin: boolean
  instances: number
  availableInstances: number
  versions: string[]
  kinds: IntegrationKindDto[]
  /** The group's title; empty falls back to the integration id. */
  titleKey: string
  /** The schema of an instance's configuration. */
  instanceFields: IntegrationFieldDto[]
}

export type IntegrationKindDto = {
  kind: string
  integration: string
  titleKey: string
  icon: string
  container: string
  connectionLossState: string
  fields: IntegrationFieldDto[]
  capabilities: IntegrationCapabilityDto[]
  states: IntegrationStateDto[]
  commands: IntegrationCommandDto[]
  extensions: IntegrationExtensionDto[]
  features: string[]
  configStorage: string
  placeable: boolean
  childrenPlaceable: boolean
  identity: IntegrationIdentityDto | null
  objectTypes: IntegrationObjectTypeDto[]
  configSchemaVersion: number
}

export type IntegrationFieldDto = {
  name: string
  type: string
  required: boolean
  defaultValue: string
  enumValues: string[]
  editableOnUpdate: boolean
  pattern: string
  min: string
  max: string
}

export type IntegrationCapabilityDto = { id: string; version: number }
export type IntegrationStateDto = { code: string; class: string }
export type IntegrationExtensionDto = { id: string; version: number; schema: string }
export type IntegrationIdentityDto = { rule: string; namespace: string; fields: string[] }
export type IntegrationObjectTypeDto = { kind: string; titleKey: string; parent: string }

export type IntegrationCommandDto = {
  id: string
  titleKey: string
  idempotent: boolean
  params: IntegrationFieldDto[]
  timeoutSeconds: number
}

// ── Device registry ──────────────────────────────────────────────────────────────────────────

/** A device as the registry lists it. app_id is deliberately absent. */
export type DeviceDto = {
  id: string
  kind: string
  integration: string
  name: string
  enabled: boolean
  generation: string
  configRevision: number
  createdAt?: string | null
  containerId: string
  /** The integration instance that owns this device; empty when it has none. */
  instanceAppId: string
}

/** The summary plus the manifest-driven configuration; a camera's detail carries none. */
export type DeviceDetailDto = DeviceDto & {
  config?: Record<string, unknown> | null
}

export type DeviceListDto = {
  devices: DeviceDto[]
  nextPageToken: string
}

export type DeviceCreateRequest = {
  kind: string
  integration: string
  name: string
  config: Record<string, unknown>
  instanceAppId?: string
}

export type DevicePurgeOwnerDto = {
  serverId: string
  executorId: string
  confirmed: boolean
  error: string
  retired: boolean
  disposition: string
  confirmedBy: string
}

export type TrashedDeviceDto = {
  id: string
  kind: string
  integration: string
  name: string
  trashedAt?: string | null
  status: 'trashed' | 'deleting' | string
  purgeReady: boolean
  purgeOwners: DevicePurgeOwnerDto[]
}

export type TrashListDto = {
  devices: TrashedDeviceDto[]
  nextPageToken: string
}

export type DeviceUpdateRequest = {
  name?: string
  enabled?: boolean
  fields?: Record<string, unknown>
  expectedRevision: number
}

/** One instance: a definition or a fact. displayName and appId are the tree's two lines. */
export type IntegrationInstanceDto = {
  appId: string
  displayName: string
  version: string
  lastSeenAt?: string | null
  /** A fresh heartbeat, or for a builtin instance the node's online status (merged by web_srv). */
  available: boolean
  /** The deployment machine that applies this definition; empty when unplaced. */
  placementNode: string
  desiredState: 'running' | 'stopped' | string
  managedBy: 'registered' | 'defined' | 'builtin' | string
  config?: Record<string, unknown> | null
}

export type IntegrationInstanceCreateRequest = {
  appId: string
  displayName?: string
  placementNode?: string
  config?: Record<string, unknown> | null
}

export type IntegrationInstanceUpdateRequest = {
  displayName?: string
  placementNode?: string
  config?: Record<string, unknown> | null
}

export type IntegrationHealthDto = {
  status: string
  probed: number
  failed: number
  activeDevices: number
  lastError?: string | null
  checkedAt?: string | null
  invalidConfigs: IntegrationInvalidConfigDto[]
}

export type IntegrationInvalidConfigDto = {
  deviceId: string
  errors: IntegrationConfigErrorDto[]
}

export type IntegrationConfigErrorDto = {
  field: string
  code: string
  message: string
}

export type DeviceCommandRequest = {
  params?: Record<string, unknown>
  requestId?: string
}

export type DeviceCommandResultDto = {
  accepted: boolean
  result?: Record<string, unknown> | null
  error: string
  requestId: string
}
