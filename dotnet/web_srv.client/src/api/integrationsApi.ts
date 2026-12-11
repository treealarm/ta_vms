import type { IntegrationDto, IntegrationHealthDto, IntegrationInstanceDto } from '../dto/dtos'
import { enc, requestJson } from './requestJson'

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

/** The aggregate health: builtin, or the live instances' answers. */
export async function probeIntegrationHealth(id: string): Promise<IntegrationHealthDto> {
  return requestJson<IntegrationHealthDto>(`/api/integrations/${enc(id)}/health`)
}
