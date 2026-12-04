import { describe, expect, it } from 'vitest'
import { buildOperatorSearch, parseOperatorRoute } from './operatorRoute'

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

  it('keeps the scope on the tabs that own it', () => {
    expect(parseOperatorRoute(routeOf('?tab=alarms&scope=all')).scope).toBe('all')
    expect(parseOperatorRoute(routeOf('?tab=control&scope=all')).scope).toBe('all')
  })

  it('builds a scope only beside the tabs that have one', () => {
    expect(buildOperatorSearch({ node: 'floor', tab: 'alarms', scope: 'all' }).toString())
      .toBe('node=floor&tab=alarms&scope=all')
    expect(buildOperatorSearch({ node: 'floor', tab: 'overview', scope: 'all' }).toString())
      .toBe('node=floor&tab=overview')
    expect(buildOperatorSearch({ node: null, tab: 'control', scope: 'all' }).toString())
      .toBe('tab=control&scope=all')
  })

  it('round-trips what it builds', () => {
    const built = buildOperatorSearch({ node: 'camera', tab: 'states', scope: null })
    expect(parseOperatorRoute(built)).toEqual({ node: 'camera', tab: 'states', scope: null })
  })
})
