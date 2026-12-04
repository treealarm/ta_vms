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
  kind?: string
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
 */
export function useControlObjects({ spaceId, kind }: ControlObjectsParams): ControlObjectsState {
  const [rows, setRows] = useState<ControlObjectDto[]>([])
  // The cursors the loaded pages were asked with, so a reload rebuilds the same view.
  const [cursors, setCursors] = useState<(ControlObjectCursorDto | null)[]>([null])
  const [next, setNext] = useState<ControlObjectCursorDto | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)

  // A page that answers after the area changed belongs to the old area and is dropped.
  const generation = useRef(0)

  const fetchPage = useCallback(
    (cursor: ControlObjectCursorDto | null) =>
      listControlObjects({ spaceId, kind, pageSize: CONTROL_PAGE_SIZE, after: cursor }),
    [spaceId, kind],
  )

  const loadFirst = useCallback(async () => {
    const request = ++generation.current
    setLoading(true)
    setError(null)
    try {
      const page = await fetchPage(null)
      if (request !== generation.current) return
      setRows(page.objects)
      setCursors([null])
      setNext(page.next ?? null)
    } catch (e) {
      if (request !== generation.current) return
      setRows([])
      setNext(null)
      setError(errorText(e))
    } finally {
      if (request === generation.current) setLoading(false)
    }
  }, [fetchPage])

  useEffect(() => {
    void loadFirst()
  }, [loadFirst])

  const reload = useCallback(async (silent = false) => {
    const request = ++generation.current
    if (!silent) {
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
    } catch (e) {
      if (request === generation.current && !silent) setError(errorText(e))
    } finally {
      if (request === generation.current && !silent) setLoading(false)
    }
  }, [cursors, fetchPage])

  const reloadRef = useRef(reload)
  useEffect(() => { reloadRef.current = reload }, [reload])
  useEffect(() => {
    const timer = window.setInterval(() => void reloadRef.current(true), POLL_MS)
    return () => window.clearInterval(timer)
  }, [])

  const more = useCallback(async () => {
    if (!next || loading) return
    const request = ++generation.current
    setLoading(true)
    setError(null)
    try {
      const page = await fetchPage(next)
      if (request !== generation.current) return
      setRows((current) => [...current, ...page.objects])
      setNext(page.next ?? null)
      setCursors((current) => [...current, next])
    } catch (e) {
      if (request === generation.current) setError(errorText(e))
    } finally {
      if (request === generation.current) setLoading(false)
    }
  }, [fetchPage, loading, next])

  return { rows, loading, error, hasMore: !!next, more, reload }
}
