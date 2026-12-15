import type {
  IntegrationDto,
  IntegrationHealthDto,
  IntegrationInstanceCreateRequest,
  IntegrationInstanceDto,
  IntegrationInstanceUpdateRequest,
} from '../dto/dtos'
import { enc, jsonRequest, requestJson } from './requestJson'

/** The registered integrations and their kinds; read-only in D0. */
export async function listIntegrations(): Promise<IntegrationDto[]> {
  return requestJson<IntegrationDto[]>('/api/integrations')
}

/**
 * The registered instances of one integration, stale ones included. The only endpoint that
 * carries app_id: the create form needs it to choose an assignment when there is more than one.
 */
export async function listIntegrationInstances(id: string): Promise<IntegrationInstanceDto[]> {
  return requestJson<IntegrationInstanceDto[]>(`/api/integrations/${enc(id)}/instances`)
}

/** Defines an instance; VmsCfg validates the app id, placement, configuration and the rule. */
export async function createIntegrationInstance(
  integrationId: string,
  body: IntegrationInstanceCreateRequest,
): Promise<IntegrationInstanceDto> {
  return requestJson<IntegrationInstanceDto>(
    `/api/integrations/${enc(integrationId)}/instances`,
    jsonRequest('POST', body),
  )
}

export async function updateIntegrationInstance(
  integrationId: string,
  appId: string,
  body: IntegrationInstanceUpdateRequest,
): Promise<IntegrationInstanceDto> {
  return requestJson<IntegrationInstanceDto>(
    `/api/integrations/${enc(integrationId)}/instances/${enc(appId)}`,
    jsonRequest('PUT', body),
  )
}

export async function setIntegrationInstanceDesiredState(
  integrationId: string,
  appId: string,
  desiredState: 'running' | 'stopped',
): Promise<IntegrationInstanceDto> {
  return requestJson<IntegrationInstanceDto>(
    `/api/integrations/${enc(integrationId)}/instances/${enc(appId)}/desired-state`,
    jsonRequest('PUT', { desiredState }),
  )
}

export async function deleteIntegrationInstance(
  integrationId: string,
  appId: string,
): Promise<void> {
  await requestJson(
    `/api/integrations/${enc(integrationId)}/instances/${enc(appId)}`,
    { method: 'DELETE' },
  )
}

/** The aggregate health: builtin, or the live instances' answers. */
export async function probeIntegrationHealth(id: string): Promise<IntegrationHealthDto> {
  return requestJson<IntegrationHealthDto>(`/api/integrations/${enc(id)}/health`)
}
