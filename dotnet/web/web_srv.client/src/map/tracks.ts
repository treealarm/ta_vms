import type { MapTrackPoint } from '../dto/mapDtos'

/**
 * A pause longer than this starts a new segment. It is above the recorder's 30 s heartbeat, so a
 * standing object — which still writes a point every half minute — keeps one unbroken line, and
 * only a real disappearance cuts it.
 */
export const TRACK_GAP_MS = 60_000

/** A point of a line, as the canvas draws it: a place and the moment it was seen. */
export type TrackPointAt = { lat: number; lon: number; at: number }

/** One uninterrupted run of one detector track. */
export type TrackSegment = {
  /** Unique in the layer: the group's key plus the segment's ordinal. */
  key: string
  points: TrackPointAt[]
}

export type TrackGroup = {
  /** `figure.id | source | track_id`: one detector track seen by one camera from one source. */
  key: string
  /** The camera's node — the anchor of the rights and the name in the tooltip. `figure.id` is
   *  shared by every track of a camera and is not an identity of its own. */
  cameraId: string
  /** `person`, `vehicle` or `animal`, as the recorder wrote it; null for a legacy point. */
  kind: string | null
  segments: TrackSegment[]
}

/** Tracks answer "where was it seen", not "what state is it in", so they carry colours of their
 *  own, one per kind of thing that walks the ground. */
const KIND_COLORS: Record<string, string> = {
  person: '#ab47bc',
  vehicle: '#26a69a',
  animal: '#ffb300',
}

export const TRACK_COLOR = KIND_COLORS.person

export function trackColor(kind: string | null | undefined): string {
  return KIND_COLORS[kind ?? ''] ?? TRACK_COLOR
}

/**
 * Turns the points of a box read into lines. The answer comes newest-first; a line is drawn
 * oldest-first, and a gap longer than `TRACK_GAP_MS` starts a new segment. A point with no
 * `track_id` is not part of any track — it is drawn as a point of its own, the way a point
 * recorded before the recorder existed must be.
 */
export function groupTracks(tracks: MapTrackPoint[]): TrackGroup[] {
  type Collected = { key: string; cameraId: string; kind: string | null; points: TrackPointAt[] }
  const collected = new Map<string, Collected>()

  tracks.forEach((track, index) => {
    const point = pointOf(track)
    // A point that names no place or no moment cannot be drawn, and keeping it would only stretch
    // a line to nowhere.
    if (!point) return

    const props = new Map((track.extraProps ?? []).map((prop) => [prop.propName ?? '', prop.strVal ?? '']))
    const cameraId = track.figure?.id ?? ''
    const source = props.get('source') ?? ''
    const trackId = props.get('track_id')
    const kind = props.get('kind') || null

    // A point with no detector track is not part of any track: it gets a group of its own, so no
    // two unrelated objects are ever joined into one line.
    const key = trackId
      ? `${cameraId}|${source}|${trackId}`
      : `${cameraId}|point|${index}`

    const group = collected.get(key) ?? { key, cameraId, kind, points: [] }
    group.kind = group.kind ?? kind
    group.points.push(point)
    collected.set(key, group)
  })

  return [...collected.values()].map((group) => ({
    key: group.key,
    cameraId: group.cameraId,
    kind: group.kind,
    segments: splitAtGaps(group.points, group.key),
  }))
}

/** Sorts a group's points in time and cuts the run wherever the object was gone for too long. */
function splitAtGaps(points: TrackPointAt[], groupKey: string): TrackSegment[] {
  const ordered = [...points].sort((a, b) => a.at - b.at)
  const segments: TrackSegment[] = []
  let current: TrackPointAt[] = []

  for (const point of ordered) {
    const last = current[current.length - 1]
    if (last && point.at - last.at > TRACK_GAP_MS) {
      segments.push({ key: `${groupKey}#${segments.length}`, points: current })
      current = []
    }
    current.push(point)
  }
  if (current.length > 0) segments.push({ key: `${groupKey}#${segments.length}`, points: current })

  return segments
}

function pointOf(track: MapTrackPoint): TrackPointAt | null {
  const coord = track.figure?.location?.coord?.[0]
  const at = Date.parse(track.timestamp ?? '')
  if (typeof coord?.lat !== 'number' || typeof coord.lon !== 'number') return null
  if (!Number.isFinite(coord.lat) || !Number.isFinite(coord.lon) || !Number.isFinite(at)) return null
  return { lat: coord.lat, lon: coord.lon, at }
}
