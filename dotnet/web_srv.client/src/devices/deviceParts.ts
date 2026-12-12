import type {
  ControlObjectCursorDto,
  ControlObjectDto,
  ControlObjectPageDto,
} from '../dto/dtos'

/**
 * Every object one device's control list holds, all pages of them. The server caps a page at 200,
 * which is a page size, not the device's own number of parts: a panel with 250 zones is an ordinary
 * thing. The cursor decides when the list ends, and a cursor that does not advance ends it too.
 */
export async function loadAllControlObjects(
  fetchPage: (after: ControlObjectCursorDto | null) => Promise<ControlObjectPageDto>,
): Promise<ControlObjectDto[]> {
  const rows: ControlObjectDto[] = []
  let after: ControlObjectCursorDto | null = null
  for (;;) {
    const page = await fetchPage(after)
    // A cursor that returns the position it was sent cannot be trusted to have advanced: the page
    // it answered with may be the one already read. Drop it and end, rather than repeat rows.
    if (after
        && page.next
        && page.next.afterName === after.afterName
        && page.next.afterId === after.afterId) {
      return rows
    }
    rows.push(...(page.objects ?? []))
    if (!page.hasMore || !page.next) return rows
    after = page.next
  }
}
