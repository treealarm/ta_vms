import type {
  DeviceCommandRequest,
  DeviceCommandResultDto,
  DeviceCreateRequest,
  DeviceDetailDto,
  DeviceListDto,
  DeviceUpdateRequest,
  IntegrationKindDto,
  TrashListDto,
} from '../dto/dtos'
import { enc, jsonRequest, requestJson } from './requestJson'

export type DeviceListQuery = {
  kind?: string
  /** Every device of one integration; the group level of the tree. */
  integration?: string
  /** Case-insensitive substring of the name; the palette's search. */
  name?: string
  /** Devices deployed on one server. */
  containerId?: string
  /** Devices with no container at all; mutually exclusive with `containerId`. */
  unassigned?: boolean
  /** Devices owned by one integration instance; the instance level of the tree. */
  instanceAppId?: string
  /** Devices with no instance at all: the tree's "Unassigned" root. */
  unassignedInstance?: boolean
  pageSize?: number
  pageToken?: string
}

/** One page of the registry, narrowed by the server; the token is the server's, echoed back. */
export async function listDevices(query: DeviceListQuery = {}): Promise<DeviceListDto> {
  const params = new URLSearchParams()
  if (query.kind) params.set('kind', query.kind)
  if (query.integration) params.set('integration', query.integration)
  if (query.name) params.set('name', query.name)
  if (query.containerId) params.set('containerId', query.containerId)
  if (query.unassigned) params.set('unassigned', 'true')
  if (query.instanceAppId) params.set('instanceAppId', query.instanceAppId)
  if (query.unassignedInstance) params.set('unassignedInstance', 'true')
  if (query.pageSize) params.set('pageSize', String(query.pageSize))
  if (query.pageToken) params.set('pageToken', query.pageToken)
  const suffix = params.toString()
  return requestJson<DeviceListDto>(`/api/devices${suffix ? `?${suffix}` : ''}`)
}

export async function getDevice(id: string): Promise<DeviceDetailDto> {
  return requestJson<DeviceDetailDto>(`/api/devices/${enc(id)}`)
}

/** The kinds a create menu offers: the same descriptors the Integrations tab shows. */
export async function listDeviceKinds(integration?: string): Promise<IntegrationKindDto[]> {
  const suffix = integration ? `?${new URLSearchParams({ integration }).toString()}` : ''
  return requestJson<IntegrationKindDto[]>(`/api/devices/kinds${suffix}`)
}

export async function createDevice(body: DeviceCreateRequest): Promise<DeviceDetailDto> {
  return requestJson<DeviceDetailDto>('/api/devices', jsonRequest('POST', body))
}

/** A partial update: the fields sent are merged; expectedRevision is what makes the merge safe. */
export async function updateDevice(
  id: string,
  body: DeviceUpdateRequest,
): Promise<DeviceDetailDto> {
  return requestJson<DeviceDetailDto>(`/api/devices/${enc(id)}`, jsonRequest('PUT', body))
}

export async function setDeviceEnabled(id: string, enabled: boolean): Promise<void> {
  await requestJson(`/api/devices/${enc(id)}/enabled`, jsonRequest('PUT', { enabled }))
}

/** Moves a device to the trash: out of every list and the map, configuration and history kept. */
export async function trashDevice(id: string): Promise<void> {
  await requestJson(`/api/devices/${enc(id)}`, { method: 'DELETE' })
}

export async function restoreDevice(id: string): Promise<void> {
  await requestJson(`/api/devices/${enc(id)}/restore`, { method: 'POST' })
}

/** Removes a trashed device for good; its history is purged in the background. */
export async function purgeDevice(id: string): Promise<void> {
  await requestJson(`/api/devices/${enc(id)}/purge`, { method: 'POST' })
}

/** Records what happened to the storage of a node that permanently left the deployment. */
export async function confirmDevicePurgeCarrier(
  id: string,
  serverId: string,
  disposition: string,
): Promise<void> {
  await requestJson(
    `/api/devices/${enc(id)}/purge-carrier`,
    jsonRequest('POST', { serverId, disposition }),
  )
}

/** One page of the trash, newest first. */
export async function listTrashedDevices(
  pageSize = 100,
  pageToken = '',
): Promise<TrashListDto> {
  const params = new URLSearchParams({ pageSize: String(pageSize) })
  if (pageToken) params.set('pageToken', pageToken)
  return requestJson<TrashListDto>(`/api/devices/trash?${params.toString()}`)
}

export type DeviceHistoryEvent = {
  timestamp?: string | null
  id?: string
  objectId?: string
  eventName?: string
  eventPriority?: number
  param0?: string
  param1?: string
  extraProps?: { propName?: string; strVal?: string; visualType?: string }[]
}

export type DeviceHistoryAlarm = {
  id?: string
  objectId?: string
  source?: string
  dedupKey?: string
  conditionActive?: boolean
  status?: string
  severity?: string
  raisedAt?: string | null
  clearedAt?: string | null
  acknowledgedAt?: string | null
  acknowledgedBy?: string
  closedAt?: string | null
  closeReason?: string
  closeComment?: string
  closedBy?: string
}

export type DeviceHistoryDto = {
  events?: DeviceHistoryEvent[]
  closedAlarms?: DeviceHistoryAlarm[]
  eventsHasMore?: boolean
  alarmsHasMore?: boolean
}

/** Journal and closed alarms of a trashed or deleting device, by the administrator's view. */
export async function getDeviceHistory(
  id: string,
  eventLimit = 200,
  alarmLimit = 200,
): Promise<DeviceHistoryDto> {
  const params = new URLSearchParams({
    eventLimit: String(eventLimit),
    alarmLimit: String(alarmLimit),
  })
  return requestJson<DeviceHistoryDto>(
    `/api/devices/${enc(id)}/history?${params.toString()}`,
  )
}

export async function executeDeviceCommand(
  id: string,
  commandId: string,
  body: DeviceCommandRequest,
): Promise<DeviceCommandResultDto> {
  return requestJson<DeviceCommandResultDto>(
    `/api/devices/${enc(id)}/commands/${enc(commandId)}`,
    jsonRequest('POST', body),
  )
}
