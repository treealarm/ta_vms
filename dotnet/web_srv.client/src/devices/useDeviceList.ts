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
 * The caller must pass a memoised query: its identity is what says "the filters changed".
 */
export function useDeviceList(query: DeviceListQuery): DeviceListState {
  const [devices, setDevices] = useState<DeviceDto[]>([])
  const [nextToken, setNextToken] = useState('')
  const [loading, setLoading] = useState(true)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const generation = useRef(0)
  const loadingMoreRef = useRef(false)

  const reload = useCallback(async () => {
    const id = ++generation.current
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
  }, [query])

  useEffect(() => {
    void reload()
  }, [reload])

  const loadMore = useCallback(async () => {
    if (!nextToken || loadingMoreRef.current) return
    const id = generation.current
    loadingMoreRef.current = true
    setLoadingMore(true)
    try {
      const page = await listDevices({ ...query, pageToken: nextToken })
      if (generation.current !== id) return
      setDevices((previous) => [...previous, ...page.devices])
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      if (generation.current === id) setError(errorText(e))
    } finally {
      loadingMoreRef.current = false
      setLoadingMore(false)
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
