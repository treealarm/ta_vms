import type { DeviceListQuery } from '../api/devicesApi'
import type {
  DeviceDto, IntegrationDto, IntegrationInstanceDto, MediaServerNodeDto,
} from '../dto/dtos'

/**
 * The device tree's state and the rules that turn it into a registry query.
 *
 * The tree is three levels deep: a group (an integration, or "Unassigned"), an instance of that
 * integration, and the devices of that instance. Nothing is loaded for a level that is not open —
 * a group shows its few instances, an instance shows its devices a page at a time — so the
 * structure stays the same size at a hundred thousand devices.
 */
export type GroupSelection =
  | { kind: 'none' }
  | { kind: 'unassigned' }
  | { kind: 'integration'; integration: string }

export type InstanceKey = { integration: string; appId: string }

export type TreeState = {
  group: GroupSelection
  instance: InstanceKey | null
  deviceId: string | null
}

export type TreeAction =
  | { type: 'selectGroup'; group: GroupSelection }
  | { type: 'selectInstance'; instance: InstanceKey | null }
  | { type: 'selectDevice'; deviceId: string | null }

export const initialTreeState: TreeState = {
  group: { kind: 'none' },
  instance: null,
  deviceId: null,
}

/**
 * The generation number behind `switchTo`: a selection requested while a previous one's dirty
 * guard is still saving must not land after the reader has already chosen something else.
 */
export type SelectionVersion = {
  begin: () => number
  isCurrent: (version: number) => boolean
}

export function selectionVersion(): SelectionVersion {
  let current = 0
  return {
    begin: () => ++current,
    isCurrent: (version) => version === current,
  }
}

/**
 * Opening a group or an instance drops the selected device: the row it named is no longer on the
 * screen. Selecting a device leaves the group and the instance alone, because those are what the
 * device list below it is showing.
 */
export function treeReducer(state: TreeState, action: TreeAction): TreeState {
  switch (action.type) {
    case 'selectGroup':
      return { group: action.group, instance: null, deviceId: null }
    case 'selectInstance':
      return { ...state, instance: action.instance, deviceId: null }
    case 'selectDevice':
      return { ...state, deviceId: action.deviceId }
  }
}

/**
 * The registry query for the open part of the tree. Nothing selected asks for nothing: the page
 * holds the query while it shows only the groups.
 */
export function treeQuery(
  state: Pick<TreeState, 'group' | 'instance'>,
  pageSize: number,
): DeviceListQuery {
  const base: DeviceListQuery = { pageSize }
  if (state.instance) return { ...base, instanceAppId: state.instance.appId }
  if (state.group.kind === 'integration') return { ...base, integration: state.group.integration }
  if (state.group.kind === 'unassigned') return { ...base, unassignedInstance: true }
  return base
}

export type InstanceStatus = 'online' | 'offline' | 'running' | 'pending' | 'stopped' | 'external'

/**
 * What the tree says about an instance. A builtin one is a projection of a deployment node, so it
 * is online or offline with the node. A definition is stopped when the administrator stopped it,
 * running when its heartbeat is fresh, and waiting for `apply` otherwise — the definition alone
 * starts nothing. A registered row is outside the definitions: it reports for itself.
 */
export function instanceStatus(instance: IntegrationInstanceDto): InstanceStatus {
  if (instance.managedBy === 'builtin') return instance.available ? 'online' : 'offline'
  if (instance.managedBy === 'registered') return 'external'
  if (instance.desiredState === 'stopped') return 'stopped'
  return instance.available ? 'running' : 'pending'
}

export function instanceName(instance: IntegrationInstanceDto): string {
  return instance.displayName || instance.appId
}

/**
 * Whether an integration's instances follow deployment nodes instead of being records an
 * administrator creates by hand.
 *
 * The `container === 'server'` check is a temporary heuristic for the current model, not a
 * universal meaning of `container`: a creation policy belongs on the model when another integration
 * needs one.
 */
export function instancesComeFromDeployment(integration: Pick<IntegrationDto, 'kinds'>): boolean {
  return integration.kinds.some((kind) => kind.container === 'server')
}

/** The tree's order: the administrator's label, with the app id as the tie-breaker. */
export function sortInstances(instances: readonly IntegrationInstanceDto[]): IntegrationInstanceDto[] {
  return [...instances].sort((a, b) =>
    instanceName(a).localeCompare(instanceName(b)) || a.appId.localeCompare(b.appId))
}

/** The video node whose VmsOnvif instance is this instance, when there is one. */
export function serverForInstance(
  servers: readonly MediaServerNodeDto[],
  appId: string,
): MediaServerNodeDto | null {
  return servers.find((server) => server.onvifId === appId) ?? null
}

/** `integration`, then `integration-2`, `integration-3`… while the app id is taken. */
export function suggestAppId(integration: string, taken: Iterable<string>): string {
  const used = new Set(taken)
  if (!used.has(integration)) return integration
  let suffix = 2
  while (used.has(`${integration}-${suffix}`)) suffix += 1
  return `${integration}-${suffix}`
}

/** The kinds one integration declares; a create menu must not offer another integration's kinds. */
export function kindsOf(integration: IntegrationDto | null): IntegrationDto['kinds'] {
  return integration?.kinds ?? []
}

/** The tree actions that open a device's group and instance and select its row. */
export function treeActionsForDevice(device: DeviceDto): TreeAction[] {
  return [
    { type: 'selectGroup', group: { kind: 'integration', integration: device.integration } },
    ...(device.instanceAppId
      ? [{
          type: 'selectInstance' as const,
          instance: { integration: device.integration, appId: device.instanceAppId },
        }]
      : []),
    { type: 'selectDevice', deviceId: device.id },
  ]
}

/** Integrations named by devices but absent from the registry: the tree groups them as unsupported. */
export function unknownIntegrations(
  known: readonly IntegrationDto[],
  devices: readonly DeviceDto[],
): string[] {
  const registered = new Set(known.map((integration) => integration.id))
  return [...new Set(devices.map((device) => device.integration))]
    .filter((integration) => integration && !registered.has(integration))
    .sort()
}
