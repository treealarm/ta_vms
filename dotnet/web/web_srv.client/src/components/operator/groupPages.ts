import { listControlObjects } from '../../api/controlApi'
import type { ControlObjectCursorDto, ControlObjectDto } from '../../dto/dtos'
import type { GroupCardType, GroupParentFilter } from './groupControl'

/** One card's page size: the same default the list uses, and one page is what an action reaches. */
export const GROUP_PAGE_SIZE = 50

export type GroupPage = {
  rows: ControlObjectDto[]
  hasMore: boolean
  /** The position to read the next page from; null when there is none. */
  next: ControlObjectCursorDto | null
}

/** One page of one card. The parent decides the filter and the card its type; nothing else. */
export async function loadGroupPage(
  parent: GroupParentFilter,
  type: GroupCardType,
  after: ControlObjectCursorDto | null = null,
): Promise<GroupPage> {
  const page = await listControlObjects({
    ...(parent.scope === 'space' ? { spaceId: parent.spaceId } : { deviceId: parent.deviceId }),
    kinds: [type],
    pageSize: GROUP_PAGE_SIZE,
    after,
  })
  return { rows: page.objects, hasMore: page.hasMore, next: page.next ?? null }
}
