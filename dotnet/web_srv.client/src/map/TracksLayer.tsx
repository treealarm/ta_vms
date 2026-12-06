import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import type { TFunction } from 'i18next'
import type { PathOptions } from 'leaflet'
import { CircleMarker, Polyline, Tooltip } from 'react-leaflet'
import type { MapMarker, MapTrackPoint } from '../dto/mapDtos'
import { groupTracks, trackColor, type TrackGroup, type TrackSegment } from './tracks'

type Props = {
  tracks: MapTrackPoint[]
  /** Names of the nodes the track points belong to, for the tooltip, where they are known. */
  markers?: Record<string, MapMarker>
}

/**
 * The track points recorded in the open space over the period the operator asked for, drawn as
 * lines: one line per detector track, cut where the object was gone longer than the client's gap.
 * `figure.id` ties a point to the camera's node, which is how its name reaches the tooltip; the
 * track's identity is the detector's `track_id`, which is why lines of one camera do not merge.
 */
export default function TracksLayer({ tracks, markers }: Props) {
  const { t } = useTranslation()
  const groups = useMemo(() => groupTracks(tracks), [tracks])

  return (
    <>
      {groups.flatMap((group) => group.segments.map((segment) =>
        renderSegment(group, segment, markers, t)))}
    </>
  )
}

function renderSegment(
  group: TrackGroup,
  segment: TrackSegment,
  markers: Record<string, MapMarker> | undefined,
  t: TFunction,
) {
  const colour = trackColor(group.kind)
  const label = [
    markers?.[group.cameraId]?.name ?? group.cameraId,
    kindWord(group.kind, t),
    period(segment),
  ].filter(Boolean).join(' · ')

  const pathOptions: PathOptions = {
    color: colour,
    weight: 2,
    opacity: 0.8,
    fillColor: colour,
    fillOpacity: 0.2,
    dashArray: '4 4',
  }

  const positions = segment.points.map((point) => [point.lat, point.lon] as [number, number])
  const last = positions[positions.length - 1]

  return (
    <Paths
      key={segment.key}
      positions={positions}
      last={last}
      pathOptions={pathOptions}
      label={label}
    />
  )
}

/** One segment: a line for a run of points, a dot for a track that was seen once. The newest
 *  point is always marked, so the eye finds where the observation ended. */
function Paths({
  positions, last, pathOptions, label,
}: {
  positions: [number, number][]
  last: [number, number]
  pathOptions: PathOptions
  label: string
}) {
  return (
    <>
      {positions.length > 1 ? (
        <Polyline positions={positions} pathOptions={pathOptions}>
          <Tooltip>{label}</Tooltip>
        </Polyline>
      ) : null}
      <CircleMarker
        center={last}
        radius={4}
        pathOptions={{ ...pathOptions, fillOpacity: 0.9, dashArray: undefined }}
      >
        <Tooltip>{label}</Tooltip>
      </CircleMarker>
    </>
  )
}

function kindWord(kind: string | null, t: TFunction): string | undefined {
  return kind === 'person' || kind === 'vehicle' || kind === 'animal'
    ? t(`maps.tracks.kind.${kind}`)
    : kind ?? undefined
}

function period(segment: TrackSegment): string {
  const first = segment.points[0]
  const last = segment.points[segment.points.length - 1]
  const from = new Date(first.at).toLocaleString()
  return first.at === last.at ? from : `${from} – ${new Date(last.at).toLocaleString()}`
}
