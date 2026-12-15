import type { MapNodeKind } from '../../dto/mapDtos'
import type { OperatorTab } from './operatorRoute'

/**
 * The workplace's five ways of working, in the order the navigation lists them. Every object
 * offers all of them: the navigation is the operator's outline and does not change shape with the
 * object under it, so a view that has nothing to show for a node says so in place — an empty
 * states table, an empty alarm list — instead of vanishing from the outline and leaving the next
 * object's outline different from the last one's.
 *
 * The Map tab is the same canvas named for what it draws: a diagram calls it a schema.
 */
export type TabDefinition = { key: OperatorTab; labelKey: string }

const OVERVIEW: TabDefinition = { key: 'overview', labelKey: 'operator.tab.overview' }
const STATES: TabDefinition = { key: 'states', labelKey: 'operator.tab.states' }
const ALARMS: TabDefinition = { key: 'alarms', labelKey: 'operator.tab.alarms' }
const CONTROL: TabDefinition = { key: 'control', labelKey: 'operator.tab.control' }

const mapTab = (kind: MapNodeKind | undefined): TabDefinition => ({
  key: 'map',
  labelKey: kind === 'diagram' ? 'operator.tab.diagram' : 'operator.tab.map',
})

export function operatorTabs(kind: MapNodeKind | undefined): TabDefinition[] {
  return [OVERVIEW, mapTab(kind), STATES, ALARMS, CONTROL]
}
