import type { MapNodeCapabilities, MapNodeKind } from '../../dto/mapDtos'
import type { OperatorTab } from './operatorRoute'

/**
 * The tabs one node offers, built from its structural capabilities and its kind — never from
 * whether its data is empty right now. A camera that stands nowhere has no map tab; a space always
 * has one because it is a canvas itself; a relay is driven from its own card, so no part and no
 * camera gets a control tab of its own.
 *
 * `undefined` capabilities mean "not read yet": only the tabs that do not depend on them appear.
 * A failed read is `null`, which hides the same ones — a structural tab must fail closed, while
 * States and Alarms never depend on it.
 *
 * The Control tab is a list of equipment, never a per-device pane: a camera's own switch lives on
 * its card and a part's on its Overview, so neither gets this tab.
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

export function tabsForNode(
  kind: MapNodeKind | undefined,
  capabilities: MapNodeCapabilities | null | undefined,
): TabDefinition[] {
  const canLocate = capabilities?.canLocate === true
  const armable = capabilities?.armable === true

  switch (kind) {
    case 'space':
      // A canvas of its own, and its own control surface: an empty list is explained in the tab.
      return [OVERVIEW, mapTab(kind), STATES, ALARMS, CONTROL]
    case 'diagram':
    case 'figure':
      // A canvas of its own: the Map tab is true by definition. Control needs an armable node.
      return armable
        ? [OVERVIEW, mapTab(kind), STATES, ALARMS, CONTROL]
        : [OVERVIEW, mapTab(kind), STATES, ALARMS]
    case 'camera':
    case 'part':
      return canLocate
        ? [OVERVIEW, STATES, ALARMS, mapTab(kind)]
        : [OVERVIEW, STATES, ALARMS]
    case 'landmark':
      return [OVERVIEW, mapTab(kind)]
    case 'object':
    default:
      return armable
        ? [OVERVIEW, STATES, ALARMS, CONTROL]
        : [OVERVIEW, STATES, ALARMS]
  }
}

/** The first tab of the list, which is the default for the node. */
export function defaultTabFor(tabs: readonly TabDefinition[]): OperatorTab {
  return tabs[0]?.key ?? 'overview'
}
