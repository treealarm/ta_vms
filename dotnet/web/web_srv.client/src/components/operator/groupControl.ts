import { setNodeArming } from '../../api/controlApi'
import { errorText } from '../../api/requestJson'
import type { ArmMode, ControlCapabilitiesDto, ControlObjectDto, NodeArmingDto } from '../../dto/dtos'
import type { MapMarker, MapNodeCapabilities } from '../../dto/mapDtos'
import { setRelayOutputState } from '../../hooks/useRelayToggle'

/**
 * Group control is read off the object's capabilities, not off its kind: a card is a slice of the
 * parent's subtree by type, but what its buttons offer is the intersection of what its rows can be
 * asked to do. A new controllable kind joins by declaring capabilities the client already knows.
 */

/** The kinds a card holds. One type per card, so a card never mixes two ways of being driven. */
export type GroupCardType = 'device' | 'digital_input' | 'relay'

/** The cards a parent offers: a container holds all three, a device only its own parts. */
export const GROUP_CARD_TYPES = {
  space: ['device', 'digital_input', 'relay'],
  device: ['digital_input', 'relay'],
} as const satisfies Record<'space' | 'device', readonly GroupCardType[]>

/**
 * Where a card's rows come from. The space filter walks the whole subtree; the device filter names
 * one device's parts wherever they stand, because a part's node is not under the device's.
 */
export type GroupParentFilter =
  | { scope: 'space'; spaceId: string; types: readonly GroupCardType[] }
  | { scope: 'device'; deviceId: string; types: readonly GroupCardType[] }

type ParentInput = {
  nodeId: string | null
  /** The selection's own control row, when it has one. */
  row: ControlObjectDto | null
  /** The selected node's capabilities; `undefined` until the read answers. */
  capabilities: MapNodeCapabilities | null | undefined
  marker: MapMarker | undefined
}

const deviceFilter = (deviceId: string): GroupParentFilter => ({
  scope: 'device',
  deviceId,
  types: GROUP_CARD_TYPES.device,
})

/**
 * The parent a selection makes: a container is a group parent for everything under it, a device
 * for its own parts, and a sensor or relay for nothing — it is a leaf. A diagram of a device is
 * not a parent either: its parts do not stand under its node, and the device's reference replica
 * stands in a space.
 */
export function parentFilter({
  nodeId, row, capabilities, marker,
}: ParentInput): GroupParentFilter | null {
  if (row?.kind === 'device') return deviceFilter(row.sourceId)
  if (row) return null
  if (!nodeId) return null
  // A deep link to a camera whose row has not answered yet: the marker still names the device.
  if (marker?.nodeKind === 'camera' && marker.cameraId) return deviceFilter(marker.cameraId)
  if ((marker?.nodeKind === 'space' || marker?.nodeKind === 'figure')
      && capabilities?.armable === true) {
    return { scope: 'space', spaceId: nodeId, types: GROUP_CARD_TYPES.space }
  }
  return null
}

export type GroupOperationId =
  | 'arm'
  | 'disarm'
  | 'bypass'
  | 'inherit'
  | 'relayOn'
  | 'relayOff'

/**
 * What a write addresses: a node for a guard operation, a device part for a relay one. A control
 * row carries all of them; a container has only the node and uses the guard operations alone.
 */
export type OperationTarget = {
  objectId?: string
  sourceId?: string
  partToken?: string
}

const nodeId = (target: OperationTarget): string => {
  if (!target.objectId) throw new Error('The guard operation needs a node id')
  return target.objectId
}

const relayAddress = (target: OperationTarget): [string, string] => {
  if (!target.sourceId || !target.partToken) {
    throw new Error('The relay operation needs a device address')
  }
  return [target.sourceId, target.partToken]
}

export type GroupOperation = {
  id: GroupOperationId
  /** The button's label on one object's own surface. */
  labelKey: string
  /** The card's label when a group needs a different word ("Turn all on" vs "Turn on"). */
  groupLabelKey?: string
  /** The write needs a deadline: the picker opens before sending it. */
  needsUntil?: boolean
  /** Whether a row declares the capability the operation runs on. */
  supportedBy: (capabilities: ControlCapabilitiesDto) => boolean
  write: (target: OperationTarget, until?: string | null) => Promise<NodeArmingDto | void>
}

/**
 * How to execute and label each operation. The table knows capability kinds, never object kinds:
 * `armingModes` names the guard operations and `relayOutput` the relay ones. A bypass is not a
 * fourth mode — it is `disarmed` with a deadline, so it runs off the same `disarmed` capability.
 */
export const GROUP_OPERATIONS: readonly GroupOperation[] = [
  {
    id: 'arm',
    labelKey: 'operator.group.arm',
    supportedBy: (capabilities) => capabilities.armingModes.includes('armed'),
    write: (target) => setNodeArming(nodeId(target), 'armed'),
  },
  {
    id: 'disarm',
    labelKey: 'operator.group.disarm',
    supportedBy: (capabilities) => capabilities.armingModes.includes('disarmed'),
    write: (target) => setNodeArming(nodeId(target), 'disarmed'),
  },
  {
    id: 'bypass',
    labelKey: 'control.bypassUntil',
    needsUntil: true,
    supportedBy: (capabilities) => capabilities.armingModes.includes('disarmed'),
    write: (target, until) => setNodeArming(nodeId(target), 'disarmed', until ?? null),
  },
  {
    // The device hands its guard back to its parent; the container surface already calls this
    // mode "Inherit", so the group button uses the same word rather than a second one.
    id: 'inherit',
    labelKey: 'control.guardInherit',
    supportedBy: (capabilities) => capabilities.armingModes.includes('inherit'),
    write: (target) => setNodeArming(nodeId(target), 'inherit'),
  },
  {
    id: 'relayOn',
    labelKey: 'control.relayOn',
    groupLabelKey: 'operator.group.relayOn',
    supportedBy: (capabilities) => capabilities.relayOutput,
    write: (target) => {
      const [sourceId, partToken] = relayAddress(target)
      return setRelayOutputState(sourceId, partToken, true)
    },
  },
  {
    id: 'relayOff',
    labelKey: 'control.relayOff',
    groupLabelKey: 'operator.group.relayOff',
    supportedBy: (capabilities) => capabilities.relayOutput,
    write: (target) => {
      const [sourceId, partToken] = relayAddress(target)
      return setRelayOutputState(sourceId, partToken, false)
    },
  },
]

/** The operations one row declares, in the table's canonical order. */
export function operationsFor(row: ControlObjectDto): GroupOperation[] {
  return GROUP_OPERATIONS.filter((operation) => operation.supportedBy(row.capabilities))
}

/** What every row of the group declares, so a card never offers something one row cannot do. */
export function groupOperations(rows: readonly ControlObjectDto[]): GroupOperation[] {
  if (rows.length === 0) return []
  return GROUP_OPERATIONS.filter(
    (operation) => rows.every((row) => operation.supportedBy(row.capabilities)))
}

/** The guard operations a node accepts, for a container that has a node but no control row. */
export function guardOperationsFor(modes: readonly ArmMode[]): GroupOperation[] {
  const capabilities = { armingModes: [...modes], relayOutput: false }
  return GROUP_OPERATIONS.filter(
    (operation) => operation.id !== 'relayOn' && operation.id !== 'relayOff'
      && operation.supportedBy(capabilities))
}

/**
 * Why this row cannot be acted on now, as a translation key; null when it can. Capability is not
 * availability: an unconfigured sensor still declares its modes, it just has nothing to write.
 */
export function blockedReason(row: ControlObjectDto): string | null {
  if (row.capabilities.armingModes.length > 0 && !row.configured) return 'control.notConfigured'
  if (!row.canControl) return 'onvifSettings.deviceIoNoControl'
  return null
}

export type OperationTargets = {
  /** The rows the write is sent to. */
  writable: ControlObjectDto[]
  /** The rows the client does not send, with the reason it shows instead of a request. */
  refused: { row: ControlObjectDto; reason: string }[]
}

/** Splits a page into the rows this operation will write and the rows it will report unchanged. */
export function operationTargets(
  rows: readonly ControlObjectDto[], operation: GroupOperation,
): OperationTargets {
  const supported = rows.filter((row) => operation.supportedBy(row.capabilities))
  const writable: ControlObjectDto[] = []
  const refused: OperationTargets['refused'] = []
  for (const row of supported) {
    const reason = blockedReason(row)
    if (reason === null) writable.push(row)
    else refused.push({ row, reason })
  }
  return { writable, refused }
}

export type GroupScope = {
  /** Which sentence names how far the action reaches. */
  key: 'operator.group.scopeAll' | 'operator.group.scopePage' | 'operator.group.scopePartial'
  /** The rows the action will be sent to. */
  count: number
  /** The rows on the page, when the action reaches fewer of them. */
  total?: number
  /** The group continues past this page: the operator pages and repeats. */
  pageHint: boolean
}

/**
 * What the action reaches, said honestly: the writable rows, not the rows on screen. A single
 * page whose rows are all writable may say "all"; a paginated group never does — the last page
 * included — because another page exists outside the operator's reach.
 */
export function groupScope(
  rows: readonly ControlObjectDto[],
  operation: GroupOperation,
  options: { paginated: boolean; hasMore: boolean },
): GroupScope {
  const { writable } = operationTargets(rows, operation)
  const count = writable.length
  const total = rows.length
  const key = count < total
    ? 'operator.group.scopePartial'
    : options.paginated
      ? 'operator.group.scopePage'
      : 'operator.group.scopeAll'
  return {
    key,
    count,
    total: count < total ? total : undefined,
    pageHint: options.hasMore,
  }
}

export type RowStateCategory =
  | 'guarded'
  | 'unguarded'
  | 'active'
  | 'inactive'
  | 'notReported'

/**
 * The category a row is summed under, chosen by capability: a guarded object is always resolved
 * by the server, and a relay is what the camera last reported. A row that declares neither has
 * nothing to report.
 */
export function rowStateCategory(row: ControlObjectDto): RowStateCategory {
  if (row.capabilities.armingModes.length > 0) return row.armed ? 'guarded' : 'unguarded'
  if (row.capabilities.relayOutput) {
    if (row.state === 'active') return 'active'
    if (row.state === 'inactive') return 'inactive'
    return 'notReported'
  }
  return 'notReported'
}

export type GroupSummary = {
  counts: Record<RowStateCategory, number>
  /** Rows that cannot be acted on now: a management limit, not a missing reading. */
  unavailable: number
}

/** The page's state, counted by category, with the unavailable rows kept apart. */
export function groupSummary(rows: readonly ControlObjectDto[]): GroupSummary {
  const counts: GroupSummary['counts'] = {
    guarded: 0, unguarded: 0, active: 0, inactive: 0, notReported: 0,
  }
  let unavailable = 0
  for (const row of rows) {
    if (blockedReason(row) !== null) {
      unavailable += 1
      continue
    }
    counts[rowStateCategory(row)] += 1
  }
  return { counts, unavailable }
}

export type GroupResult = {
  applied: number
  /** Rows the client did not send, with the reason key it shows. */
  refused: { name: string; reasonKey: string }[]
  /** Rows the server rejected, with its own message. */
  failed: { name: string; message: string }[]
}

/**
 * What one press of a group button did. Every row is written on its own, so partial success is
 * the normal answer: a refused row keeps its reason and one row's failure does not cancel the rest.
 */
export function summarizeGroupResults(
  targets: readonly ControlObjectDto[],
  refused: OperationTargets['refused'],
  settled: readonly PromiseSettledResult<unknown>[],
): GroupResult {
  const failed: GroupResult['failed'] = []
  let applied = 0
  settled.forEach((outcome, index) => {
    if (outcome.status === 'fulfilled') {
      applied += 1
      return
    }
    failed.push({ name: targets[index].name, message: errorText(outcome.reason) })
  })

  return {
    applied,
    refused: refused.map(({ row, reason }) => ({ name: row.name, reasonKey: reason })),
    failed,
  }
}
