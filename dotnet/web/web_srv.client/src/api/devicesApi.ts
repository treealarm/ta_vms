import type {
  DeviceCommandRequest,
  DeviceCommandResultDto,
  DeviceCreateRequest,
  DeviceDetailDto,
  DeviceListDto,
  DeviceUpdateRequest,
  IntegrationKindDto,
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

/** Local deletion: the registry row, live state and map bindings; the physical device stays. */
export async function deleteDevice(id: string): Promise<void> {
  await requestJson(`/api/devices/${enc(id)}`, { method: 'DELETE' })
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
