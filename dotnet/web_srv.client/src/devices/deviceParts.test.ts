import { describe, expect, it } from 'vitest'
import type { ControlObjectCursorDto, ControlObjectDto, ControlObjectPageDto } from '../dto/dtos'
import { loadAllControlObjects } from './deviceParts'

// The server caps one page at 200; a panel with more zones than that is the case this guards.
const PageSize = 200
const Remaining = 50

const row = (name: string): ControlObjectDto => ({ objectId: name, name, kind: 'zone' } as ControlObjectDto)

const page = (rows: ControlObjectDto[], next: ControlObjectCursorDto | null): ControlObjectPageDto => ({
  objects: rows,
  hasMore: next !== null,
  next,
})

const names = (from: number, count: number): ControlObjectDto[] =>
  Array.from({ length: count }, (_, index) => row(`zone ${from + index}`))

describe('loadAllControlObjects', () => {
  it('reads every page past the server cap', async () => {
    const firstCursor: ControlObjectCursorDto = { afterName: 'zone 200', afterId: '200' }
    const answers = [
      page(names(1, PageSize), firstCursor),
      page(names(PageSize + 1, Remaining), null),
    ]
    const asked: (ControlObjectCursorDto | null)[] = []

    const rows = await loadAllControlObjects(async (after) => {
      asked.push(after)
      return answers[asked.length - 1]!
    })

    expect(asked).toEqual([null, firstCursor])
    expect(rows).toHaveLength(PageSize + Remaining)
    expect(rows[rows.length - 1].name).toBe(`zone ${PageSize + Remaining}`)
  })

  it('stops when the cursor does not advance', async () => {
    const stuck: ControlObjectCursorDto = { afterName: 'zone 1', afterId: '1' }
    const asked: (ControlObjectCursorDto | null)[] = []

    const rows = await loadAllControlObjects(async (after) => {
      asked.push(after)
      return page(names(1, 1), stuck)
    })

    // The first answer has no cursor to compare with, so it is read; the second repeats it, and
    // its page is dropped instead of adding the same row again.
    expect(asked).toHaveLength(2)
    expect(rows).toHaveLength(1)
  })
})
