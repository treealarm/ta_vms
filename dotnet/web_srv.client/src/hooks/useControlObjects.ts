import { useCallback, useEffect, useRef, useState } from 'react'
import { listControlObjects } from '../api/controlApi'
import { errorText } from '../api/requestJson'
import type { ControlObjectCursorDto, ControlObjectDto } from '../dto/dtos'

/** Rows per page; the server caps a page at 200. */
export const CONTROL_PAGE_SIZE = 50
/** The list has no stream of its own: a relay's report and another operator's action arrive by poll. */
const POLL_MS = 5000

export type ControlObjectsParams = {
  /** A space's subtree; undefined asks for everything the caller may see. */
  spaceId?: string
  /** The kinds to show; empty shows every kind. */
  kinds?: readonly string[]
}

export type ControlObjectsState = {
  rows: ControlObjectDto[]
  loading: boolean
  error: string | null
  hasMore: boolean
  /** One more page after the loaded ones. */
  more: () => Promise<void>
  /** Read the loaded pages again; `silent` is the poll's own reload, which shows no spinner. */
  reload: (silent?: boolean) => Promise<void>
}

/**
 * The server-side control list of one area. Everything the page shows — filter, visibility,
 * arming — is VmsMap's; this hook only keeps the loaded pages, the cursors that produced them and
 * one poll that keeps a relay's reported state from going stale.
 *
 * The rows carry the area they were read for: a switch of space or kind shows the new area's load,
 * not the previous area's rows, so an action is never offered against an object of the area the
 * operator has just left.
 */
export function useControlObjects({ spaceId, kinds }: ControlObjectsParams): ControlObjectsState {
  const [rows, setRows] = useState<ControlObjectDto[]>([])
  // The cursors the loaded pages were asked with, so a reload rebuilds the same view.
  const [cursors, setCursors] = useState<(ControlObjectCursorDto | null)[]>([null])
  const [next, setNext] = useState<ControlObjectCursorDto | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  // The area the rows above were read for; rows of another area are never shown under this one.
  const [loadedKey, setLoadedKey] = useState<string | null>(null)

  const requestKey = `${spaceId ?? ''}|${(kinds ?? []).join(',')}`
  const current = loadedKey === requestKey

  // A page that answers after the area changed belongs to the old area and is dropped.
  const generation = useRef(0)
  // Set the moment an operation starts, not when React renders: the poll reads it between a
  // click and the render that would otherwise carry a stale `loading`.
  const inFlight = useRef(false)

  const fetchPage = useCallback(
    (cursor: ControlObjectCursorDto | null) =>
      listControlObjects({ spaceId, kinds, pageSize: CONTROL_PAGE_SIZE, after: cursor }),
    [spaceId, kinds],
  )

  const loadFirst = useCallback(async () => {
    const key = requestKey
    const request = ++generation.current
    inFlight.current = true
    setLoading(true)
    setError(null)
    try {
      const page = await fetchPage(null)
      if (request !== generation.current) return
      setRows(page.objects)
      setCursors([null])
      setNext(page.next ?? null)
      setLoadedKey(key)
    } catch (e) {
      if (request !== generation.current) return
      setRows([])
      setCursors([null])
      setNext(null)
      setLoadedKey(key)
      setError(errorText(e))
    } finally {
      if (request === generation.current) {
        inFlight.current = false
        setLoading(false)
      }
    }
  }, [fetchPage, requestKey])

  useEffect(() => {
    void loadFirst()
  }, [loadFirst])

  const reload = useCallback(async (silent = false) => {
    // The first page of this area is still arriving; that load owns the list.
    if (!current) return
    // The poll must not cancel a page a reader is waiting for.
    if (silent && inFlight.current) return

    const key = requestKey
    const request = ++generation.current
    if (!silent) {
      inFlight.current = true
      setLoading(true)
      setError(null)
    }
    try {
      const collected: ControlObjectDto[] = []
      let lastNext: ControlObjectCursorDto | null = null
      for (const cursor of cursors) {
        const page = await fetchPage(cursor)
        if (request !== generation.current) return
        collected.push(...page.objects)
        lastNext = page.hasMore ? page.next ?? null : null
        if (!page.hasMore) break
      }
      setRows(collected)
      setNext(lastNext)
      setCursors(lastNext ? cursors : [null])
      setLoadedKey(key)
    } catch (e) {
      if (request === generation.current && !silent) setError(errorText(e))
    } finally {
      if (request === generation.current && !silent) {
        inFlight.current = false
        setLoading(false)
      }
    }
  }, [cursors, fetchPage, requestKey, current])

  const reloadRef = useRef(reload)
  useEffect(() => { reloadRef.current = reload }, [reload])
  useEffect(() => {
    const timer = window.setInterval(() => void reloadRef.current(true), POLL_MS)
    return () => window.clearInterval(timer)
  }, [])

  const more = useCallback(async () => {
    if (!current || !next || inFlight.current) return
    const request = ++generation.current
    inFlight.current = true
    setLoading(true)
    setError(null)
    try {
      const page = await fetchPage(next)
      if (request !== generation.current) return
      setRows((loaded) => [...loaded, ...page.objects])
      setNext(page.next ?? null)
      setCursors((loaded) => [...loaded, next])
    } catch (e) {
      if (request === generation.current) setError(errorText(e))
    } finally {
      if (request === generation.current) {
        inFlight.current = false
        setLoading(false)
      }
    }
  }, [current, next, fetchPage])

  return {
    rows: current ? rows : [],
    loading: loading || !current,
    error: current ? error : null,
    hasMore: current && !!next,
    more,
    reload,
  }
}
