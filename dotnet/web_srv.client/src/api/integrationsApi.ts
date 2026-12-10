import type { IntegrationDto } from '../dto/dtos'
import { requestJson } from './requestJson'

/** The registered integrations and their kinds; read-only in D0. */
export async function listIntegrations(): Promise<IntegrationDto[]> {
  return requestJson<IntegrationDto[]>('/api/integrations')
}
