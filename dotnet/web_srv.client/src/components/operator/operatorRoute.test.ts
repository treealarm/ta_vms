import { describe, expect, it } from 'vitest'
import { buildOperatorSearch, parseOperatorRoute, routeChanges } from './operatorRoute'

const routeOf = (search: string) => new URLSearchParams(search)

describe('operator route', () => {
  it('reads a node, a tab and a scope', () => {
    expect(parseOperatorRoute(routeOf('?node=floor&tab=alarms&scope=all'))).toEqual({
      node: 'floor',
      tab: 'alarms',
      scope: 'all',
    })
  })

  it('ignores a tab it does not know', () => {
    expect(parseOperatorRoute(routeOf('?node=floor&tab=nonsense')).tab).toBeNull()
  })

  it('drops a scope on a tab that has no two modes', () => {
    expect(parseOperatorRoute(routeOf('?node=floor&tab=overview&scope=all')).scope).toBeNull()
    expect(parseOperatorRoute(routeOf('?node=floor&tab=states&scope=all')).scope).toBeNull()
  })

  it('keeps the scope on the tab that owns it', () => {
    expect(parseOperatorRoute(routeOf('?tab=alarms&scope=all')).scope).toBe('all')
    // The control tab acts on the selected object alone; a scope there is another tab's leftovers.
    expect(parseOperatorRoute(routeOf('?tab=control&scope=all')).scope).toBeNull()
  })

  it('builds a scope only beside the tabs that have one', () => {
    expect(buildOperatorSearch({ node: 'floor', tab: 'alarms', scope: 'all' }).toString())
      .toBe('node=floor&tab=alarms&scope=all')
    expect(buildOperatorSearch({ node: 'floor', tab: 'overview', scope: 'all' }).toString())
      .toBe('node=floor&tab=overview')
    expect(buildOperatorSearch({ node: null, tab: 'control', scope: 'all' }).toString())
      .toBe('tab=control')
  })

  it('round-trips what it builds', () => {
    const built = buildOperatorSearch({ node: 'camera', tab: 'states', scope: null })
    expect(parseOperatorRoute(built)).toEqual({ node: 'camera', tab: 'states', scope: null })
  })
})

describe('an externally changed URL', () => {
  const current = { node: 'floor', tab: 'alarms' as const }

  it('enters and leaves the all mode, not only enters it', () => {
    expect(routeChanges(parseOperatorRoute(routeOf('?node=floor&tab=alarms&scope=all')), current))
      .toEqual({ scope: 'all' })
    expect(routeChanges(parseOperatorRoute(routeOf('?node=floor&tab=alarms')), current))
      .toEqual({ scope: 'context' })
  })

  it('leaves the current tab alone when the URL names no tab', () => {
    expect(routeChanges(parseOperatorRoute(routeOf('?node=floor')), current))
      .toEqual({ scope: 'context' })
  })

  it('takes a deep-linked node and tab', () => {
    expect(routeChanges(
      parseOperatorRoute(routeOf('?node=floor&tab=states')),
      { node: 'building', tab: 'overview' },
    )).toEqual({ node: 'floor', tab: 'states' })
  })

  it('gives a tab with no two modes no scope', () => {
    expect(routeChanges(
      parseOperatorRoute(routeOf('?node=floor&tab=overview&scope=all')),
      current,
    )).toEqual({ tab: 'overview' })
  })
})
