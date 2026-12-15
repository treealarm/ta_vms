import { describe, expect, it } from 'vitest'
import type { MapExtraProperty, MapTrackPoint } from '../dto/mapDtos'
import { TRACK_GAP_MS, groupTracks } from './tracks'

// One detector track seen by one camera from one source; the fixtures below vary one thing at a
// time from these.
const CAMERA = 'camera-1'
const OTHER_CAMERA = 'camera-2'
const TRACK = '7'
const LAT = 41.3
const LON = 69.24
const START = Date.parse('2026-12-06T12:00:00Z')

const at = (milliseconds: number) => new Date(START + milliseconds).toISOString()

const prop = (name: string, value: string): MapExtraProperty => ({ propName: name, strVal: value })

const track = (
  seconds: number,
  options: {
    trackId?: string | null
    source?: string
    camera?: string
    lat?: number
    lon?: number
    kind?: string
  } = {},
): MapTrackPoint => {
  const {
    trackId = TRACK, source = 'cv', camera = CAMERA, lat = LAT, lon = LON, kind = 'person',
  } = options
  return {
    figure: { id: camera, location: { type: 'Point', coord: [{ lat, lon }] } },
    timestamp: at(seconds * 1000),
    extraProps: [
      ...(trackId === null ? [] : [prop('track_id', trackId)]),
      prop('source', source),
      prop('kind', kind),
    ],
  }
}

describe('grouping recorded points into lines', () => {
  it('joins the points of one detector track into one line, oldest first', () => {
    const groups = groupTracks([track(2), track(0)])

    expect(groups).toHaveLength(1)
    expect(groups[0].segments).toHaveLength(1)
    expect(groups[0].segments[0].points.map((point) => point.at)).toEqual([
      START, START + 2000,
    ])
  })

  it('starts a new segment after a pause longer than the gap', () => {
    const groups = groupTracks([track(0), track(TRACK_GAP_MS / 1000 + 1)])

    expect(groups).toHaveLength(1)
    expect(groups[0].segments).toHaveLength(2)
    expect(groups[0].segments.map((segment) => segment.points.length)).toEqual([1, 1])
  })

  it('keeps a line whole at exactly the gap, where the recorder still writes a heartbeat', () => {
    const groups = groupTracks([track(0), track(TRACK_GAP_MS / 1000)])

    expect(groups[0].segments).toHaveLength(1)
    expect(groups[0].segments[0].points).toHaveLength(2)
  })

  it('keeps the tracks of two sources apart, even under one track id', () => {
    const groups = groupTracks([track(0, { source: 'cv' }), track(2, { source: 'onvif' })])

    expect(groups).toHaveLength(2)
    expect(groups.map((group) => group.key).sort()).toEqual([
      `${CAMERA}|cv|${TRACK}`,
      `${CAMERA}|onvif|${TRACK}`,
    ])
  })

  it('keeps one track id seen on two cameras apart', () => {
    const groups = groupTracks([track(0, { camera: CAMERA }), track(2, { camera: OTHER_CAMERA })])

    expect(groups.map((group) => group.cameraId).sort()).toEqual([CAMERA, OTHER_CAMERA])
  })

  it('draws a point without a detector track on its own', () => {
    const groups = groupTracks([track(0, { trackId: null }), track(2, { trackId: null })])

    // No identity means no line: two unrelated observations must never be joined.
    expect(groups).toHaveLength(2)
    expect(groups.map((group) => group.segments[0].points.length)).toEqual([1, 1])
  })

  it('drops a point that names no place', () => {
    const groups = groupTracks([track(0, { lat: Number.NaN }), track(2)])

    expect(groups).toHaveLength(1)
    expect(groups[0].segments[0].points).toHaveLength(1)
  })

  it('gives every group and every segment its own key', () => {
    const groups = groupTracks([
      track(0),
      track(2),
      track(TRACK_GAP_MS / 1000 + 10),
      track(0, { trackId: '8' }),
    ])

    const groupKeys = groups.map((group) => group.key)
    expect(new Set(groupKeys).size).toBe(groupKeys.length)

    const segmentKeys = groups.flatMap((group) => group.segments.map((segment) => segment.key))
    expect(new Set(segmentKeys).size).toBe(segmentKeys.length)
  })

  it('carries the kind of the track for its colour', () => {
    const groups = groupTracks([track(0, { kind: 'vehicle' })])
    expect(groups[0].kind).toBe('vehicle')
  })
})
