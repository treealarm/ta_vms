import { useCallback, useEffect, useRef, useState, type Dispatch, type SetStateAction } from 'react'
import { listDevices, type DeviceListQuery } from '../api/devicesApi'
import { errorText } from '../api/requestJson'
import type { DeviceDto } from '../dto/dtos'

export type DeviceListState = {
  devices: DeviceDto[]
  /** Puts a fresh copy of one row in place — after an edit — or adds it at the top. */
  putDevice: (device: DeviceDto) => void
  /** Drops a deleted row without refetching the page it came from. */
  dropDevice: (id: string) => void
  loading: boolean
  loadingMore: boolean
  error: string | null
  setError: Dispatch<SetStateAction<string | null>>
  nextToken: string
  loadMore: () => Promise<void>
  reload: () => Promise<void>
}

/**
 * One registry list, paged on the server and followed as the reader scrolls. The query object is
 * the whole filter: when it changes, the pages it produced mean nothing. A generation number
 * discards every answer — first page or next one — that was asked for under another filter, and
 * the cursor is cleared at once so a page still in flight cannot ask for the next page of a
 * search nobody is looking at any more.
 *
 * The "one more page at a time" guard is per generation, not global: a next-page request left over
 * from the previous filter must not stop the new search from filling its own second page while the
 * stale request finishes. The stale answer is then dropped by the generation check.
 *
 * The caller must pass a memoised query: its identity is what says "the filters changed".
 *
 * `enabled` lets the page hold a query it is not showing yet — the tree's group level asks for no
 * devices at all — without paying for a request whose answer would only be thrown away.
 */
export function useDeviceList(query: DeviceListQuery, enabled = true): DeviceListState {
  const [devices, setDevices] = useState<DeviceDto[]>([])
  const [nextToken, setNextToken] = useState('')
  const [loading, setLoading] = useState(true)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const generation = useRef(0)
  const inFlightGeneration = useRef<number | null>(null)

  const reload = useCallback(async () => {
    const id = ++generation.current
    if (!enabled) {
      setDevices([])
      setNextToken('')
      setLoading(false)
      setError(null)
      return
    }
    setLoading(true)
    setError(null)
    setNextToken('')
    try {
      const page = await listDevices(query)
      if (generation.current !== id) return
      setDevices(page.devices)
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      if (generation.current === id) setError(errorText(e))
    } finally {
      if (generation.current === id) setLoading(false)
    }
  }, [query, enabled])

  useEffect(() => {
    void reload()
  }, [reload])

  const loadMore = useCallback(async () => {
    if (!nextToken || inFlightGeneration.current === generation.current) return
    const id = generation.current
    inFlightGeneration.current = id
    setLoadingMore(true)
    try {
      const page = await listDevices({ ...query, pageToken: nextToken })
      if (generation.current !== id) return
      setDevices((previous) => [...previous, ...page.devices])
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      if (generation.current === id) setError(errorText(e))
    } finally {
      // Only the request that owns the slot clears it: a stale answer from the previous filter
      // must not hide the spinner of the page the current search is already loading.
      if (inFlightGeneration.current === id) {
        inFlightGeneration.current = null
        setLoadingMore(false)
      }
    }
  }, [nextToken, query])

  const putDevice = useCallback((device: DeviceDto) => {
    setDevices((previous) => {
      const index = previous.findIndex((known) => known.id === device.id)
      if (index < 0) return [device, ...previous]
      const next = [...previous]
      next[index] = device
      return next
    })
  }, [])

  const dropDevice = useCallback((id: string) => {
    setDevices((previous) => previous.filter((device) => device.id !== id))
  }, [])

  return {
    devices, putDevice, dropDevice, loading, loadingMore, error, setError, nextToken, loadMore,
    reload,
  }
}
