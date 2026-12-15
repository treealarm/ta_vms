import type {
  MapAlarmState, MapContextStateRow, MapMarker, MapObjectState,
} from '../../dto/mapDtos'

/**
 * A node ticked in the tree as a table row, plus the canonical node whose states the row shows.
 * The tree and the canvas already hold its live states, so the row costs no request; it is shaped
 * like the context page's row so one table renders both.
 */
export type CheckedStateRow = MapContextStateRow & { canonicalId: string }

export function checkedRow(
  marker: MapMarker,
  state: MapObjectState | undefined,
  alarm: MapAlarmState | undefined,
): CheckedStateRow {
  return {
    id: marker.id,
    // A replica draws its owner's states, and the context page names the owner rather than the
    // drawing: one object must not appear twice because it is placed on two spaces.
    canonicalId: marker.ownerId ?? marker.id,
    name: marker.name,
    nodeKind: marker.nodeKind,
    states: state?.states ?? [],
    timestamp: state?.timestamp,
    version: state?.version,
    alarm: !!alarm?.alarm,
    childrenAlarms: alarm?.childrenAlarms ?? 0,
    present: marker.present,
  }
}

/**
 * The States tab's one list: the nodes ticked in the tree, then the page of the selected object's
 * area without the ones already shown. A ticked node keeps the live row and its place at the top —
 * it is a deliberate pick, and the page's snapshot of it would be the older answer.
 */
export function mergeStateRows(
  checked: readonly CheckedStateRow[],
  page: readonly MapContextStateRow[],
): MapContextStateRow[] {
  // Two ticked drawings of one camera are one object: the first tick picked its row, and the page
  // names the object by its canonical id, so the same key settles both duplicates.
  const shown = new Map<string, CheckedStateRow>()
  for (const row of checked) if (!shown.has(row.canonicalId)) shown.set(row.canonicalId, row)

  return [...shown.values(), ...page.filter((row) => !row.id || !shown.has(row.id))]
}
