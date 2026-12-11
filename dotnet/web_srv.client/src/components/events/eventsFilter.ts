import { toIsoUtc } from '../../dto/dtos'
import { DEFAULT_EVENT_COUNT } from '../../store/eventsSlice'
import type { EventsFilter } from '../../store/eventsSlice'
import { ALARM_EVENT_NAMES, type EventKindName } from './eventPresentation'

/** The kinds the journal can filter to; 'all' is the absence of the filter. */
export type KindFilter = 'all' | Exclude<EventKindName, 'other'>

/** What each kind means on the wire: the server takes a whitelist of event names. */
export const EVENT_NAMES_BY_KIND: Record<Exclude<KindFilter, 'all'>, readonly string[]> = {
  sensor: ['sensor'],
  relay: ['relay'],
  analytics: ['analytics'],
  alarm: ALARM_EVENT_NAMES,
  arming: ['arming'],
  command: ['device_command'],
}

export type EventsFilterState = {
  /** The datetime-input values as the operator typed them, in local time. */
  start: string
  end: string
  /** `?node=` from a wall link: the page-wide subtree, which wins over a picked object. */
  subtree?: string | null
  /** A node picked in the journal's own field. */
  objectId?: string | null
  imagesOnly: boolean
  param0: string
  param1: string
  /** The type selected in the first filter row. */
  kind: KindFilter
  /** The text typed in the search field. */
  text: string
}

/**
 * What Apply sends. One object, never both: a link's subtree already names the page, and a picked
 * node picked afterwards only matters where no subtree was given.
 */
export function eventsFilterFromState(state: EventsFilterState): EventsFilter {
  return {
    timeStart: toIsoUtc(state.start) ?? undefined,
    timeEnd: toIsoUtc(state.end) ?? undefined,
    objects: state.subtree ? [state.subtree] : state.objectId ? [state.objectId] : [],
    imagesOnly: state.imagesOnly,
    param0: state.param0,
    param1: state.param1,
    eventNames: state.kind === 'all' ? [] : [...EVENT_NAMES_BY_KIND[state.kind]],
    search: state.text,
    count: DEFAULT_EVENT_COUNT,
  }
}
