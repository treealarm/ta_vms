import { describe, expect, it } from 'vitest'
import { mergeFsActivityEvents, type FsActivityEvent } from './fsActivity'

const CLIP_1 = 'clip-1'
const CLIP_2 = 'clip-2'
const CLIP_3 = 'clip-3'
const CAMERA = 'camera-a'

const event = (clipUid: string, occurredAt: string, eventType: 'ingested' | 'deleted' = 'ingested'): FsActivityEvent => ({
  clipUid,
  filePath: `${clipUid}.mp4`,
  cameraId: CAMERA,
  streamName: 'main',
  retained: true,
  sizeBytes: 100,
  occurredAt,
  eventType,
})

describe('fs activity merge', () => {
  it('keeps previously confirmed events missing from a partial answer and lets fresh rows win', () => {
    const previous = [
      event(CLIP_1, '2026-12-29T10:00:00Z'),
      event(CLIP_2, '2026-12-29T09:55:00Z'),
    ]
    const fresh = [
      { ...event(CLIP_1, '2026-12-29T10:00:00Z'), retained: false },
      event(CLIP_3, '2026-12-29T09:50:00Z'),
    ]

    const merged = mergeFsActivityEvents(previous, fresh)

    expect(merged.map((e) => e.clipUid)).toEqual([CLIP_1, CLIP_2, CLIP_3])
    expect(merged.find((e) => e.clipUid === CLIP_1)?.retained).toBe(false)
  })

  it('keeps an ingested and a deleted row for the same clip as separate entries', () => {
    const merged = mergeFsActivityEvents(
      [event(CLIP_1, '2026-12-29T10:00:00Z', 'ingested')],
      [event(CLIP_1, '2026-12-29T10:05:00Z', 'deleted')],
    )

    expect(merged).toHaveLength(2)
    expect(merged[0].eventType).toBe('deleted')
  })
})
