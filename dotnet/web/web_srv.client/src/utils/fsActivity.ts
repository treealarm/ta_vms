export type FsActivityEvent = {
  clipUid: string
  filePath: string
  cameraId: string
  streamName: string
  retained: boolean
  sizeBytes: number
  occurredAt: string
  eventType: 'ingested' | 'deleted'
  endTs?: string
}

export const fsActivityKey = (event: FsActivityEvent) =>
  `${event.clipUid}|${event.eventType}|${event.occurredAt}`

/**
 * A partial activity response still carries events from healthy sources. Keep previously loaded
 * events the partial answer no longer includes rather than dropping rows from the unavailable
 * source, with the fresh answer winning on the same clip event; the caller marks the list stale.
 */
export function mergeFsActivityEvents(
  previous: readonly FsActivityEvent[],
  incoming: readonly FsActivityEvent[]
): FsActivityEvent[] {
  const byKey = new Map<string, FsActivityEvent>()
  for (const event of previous) byKey.set(fsActivityKey(event), event)
  for (const event of incoming) byKey.set(fsActivityKey(event), event)
  return [...byKey.values()].sort(
    (a, b) => Date.parse(b.occurredAt) - Date.parse(a.occurredAt)
      || a.clipUid.localeCompare(b.clipUid)
      || a.eventType.localeCompare(b.eventType)
  )
}
