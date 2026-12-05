import { describe, expect, it } from 'vitest'
import { nextSyncStep, type OperatorSyncState } from './operatorSync'

const floor = 'floor'
const current: OperatorSyncState = { node: floor, tab: 'overview', scope: 'context' }

/** The search string as `useSearchParams().toString()` hands it: no leading question mark. */
const at = (search: string) => search

describe('url sync', () => {
  it('does nothing while the workplace is closed', () => {
    expect(nextSyncStep(false, at('node=floor'), null, current)).toEqual({ kind: 'inactive' })
    expect(nextSyncStep(false, at('node=floor'), at('node=floor'), current))
      .toEqual({ kind: 'inactive' })
  })

  it('enters by reading the url first, applied included', () => {
    const incoming = at('node=floor&tab=alarms')
    expect(nextSyncStep(true, incoming, null, current)).toEqual({
      kind: 'hydrate',
      changes: { tab: 'alarms', scope: 'context' },
      effective: true,
      applied: incoming,
    })
  })

  it('reads the url even when it names nothing new', () => {
    const incoming = at(`node=${floor}`)
    const step = nextSyncStep(true, incoming, null, current)
    expect(step).toEqual({ kind: 'hydrate', changes: {}, effective: false, applied: incoming })
  })

  it('takes an external change of the url over the state', () => {
    const incoming = at('node=other&tab=states')
    const step = nextSyncStep(true, incoming, at(`node=${floor}&tab=overview`), current)
    expect(step).toEqual({
      kind: 'hydrate',
      changes: { node: 'other', tab: 'states' },
      effective: true,
      applied: incoming,
    })
  })

  it('treats a stale applied url after another route as an external change', () => {
    const incoming = at('node=other&tab=overview')
    const step = nextSyncStep(true, incoming, at(`node=${floor}&tab=overview`), current)
    expect(step).toMatchObject({ kind: 'hydrate', changes: { node: 'other' }, effective: true })
  })

  it('writes the state when its url is the one it was applied to', () => {
    const incoming = at(`node=${floor}&tab=overview`)
    expect(nextSyncStep(true, incoming, incoming, { ...current, tab: 'alarms' })).toEqual({
      kind: 'write',
      search: at(`node=${floor}&tab=alarms`),
      applied: at(`node=${floor}&tab=alarms`),
    })
  })

  it('canonicalises a url that spells the same context differently', () => {
    // A scope on a tab that has no two modes is dropped, not carried.
    const incoming = at(`node=${floor}&tab=overview&scope=all`)
    expect(nextSyncStep(true, incoming, incoming, current)).toEqual({
      kind: 'write',
      search: at(`node=${floor}&tab=overview`),
      applied: at(`node=${floor}&tab=overview`),
    })
  })

  it('settles when the state and its url agree', () => {
    const incoming = at(`node=${floor}&tab=overview`)
    expect(nextSyncStep(true, incoming, incoming, current)).toEqual({ kind: 'settled', applied: incoming })
  })

  it('runs hydrate, then write, then settled without reading its own write back', () => {
    // A URL spelling the same context differently: the scope is legal nowhere on States.
    const incoming = at('node=floor&tab=states&scope=all')
    const first = nextSyncStep(true, incoming, null, current)
    expect(first).toMatchObject({ kind: 'hydrate', effective: true, applied: incoming })
    if (first.kind !== 'hydrate') throw new Error('expected a hydrate step')

    // The next commit sees the state the hydrate produced; the URL still is the applied one.
    const hydrated: OperatorSyncState = { node: floor, tab: 'states', scope: 'context' }
    const second = nextSyncStep(true, incoming, first.applied, hydrated)
    expect(second).toEqual({
      kind: 'write',
      search: at(`node=${floor}&tab=states`),
      applied: at(`node=${floor}&tab=states`),
    })

    const third = nextSyncStep(
      true, at('node=floor&tab=states'), at('node=floor&tab=states'), hydrated,
    )
    expect(third.kind).toBe('settled')
  })
})
