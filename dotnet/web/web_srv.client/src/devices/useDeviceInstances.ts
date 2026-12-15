import { useCallback, useEffect, useState } from 'react'
import { listIntegrations, listIntegrationInstances } from '../api/integrationsApi'
import { errorText } from '../api/requestJson'
import type { IntegrationDto, IntegrationInstanceDto } from '../dto/dtos'

export type DeviceInstancesState = {
  integrations: IntegrationDto[]
  /** Instances per integration id; an integration with none maps to an empty list. */
  instancesByIntegration: Record<string, IntegrationInstanceDto[]>
  loading: boolean
  error: string | null
  /** Re-reads the manifests and every integration's instances. */
  reload: () => Promise<void>
  /** Puts one created or edited row in place, so the tree updates without a round trip. */
  putInstance: (integration: string, instance: IntegrationInstanceDto) => void
  /** Drops a deleted row. */
  dropInstance: (integration: string, appId: string) => void
}

/**
 * The device tree's data: every registered integration and its instances. Instances are asked for
 * one integration at a time because that is the API's shape; there are few of them, and the device
 * rows themselves are paged separately, only for the open instance.
 */
export function useDeviceInstances(): DeviceInstancesState {
  const [integrations, setIntegrations] = useState<IntegrationDto[]>([])
  const [instancesByIntegration, setInstancesByIntegration] =
    useState<Record<string, IntegrationInstanceDto[]>>({})
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)

  const load = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const next = await listIntegrations()
      const answers = await Promise.allSettled(
        next.map((integration) => listIntegrationInstances(integration.id)))
      const instances: Record<string, IntegrationInstanceDto[]> = {}
      next.forEach((integration, index) => {
        const answer = answers[index]
        instances[integration.id] = answer.status === 'fulfilled' ? answer.value : []
      })
      setIntegrations(next)
      setInstancesByIntegration(instances)
      const failed = answers.find((answer) => answer.status === 'rejected')
      if (failed?.status === 'rejected') setError(errorText(failed.reason))
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    void load()
  }, [load])

  const putInstance = useCallback((integration: string, instance: IntegrationInstanceDto) => {
    setInstancesByIntegration((previous) => {
      const rows = previous[integration] ?? []
      const index = rows.findIndex((row) => row.appId === instance.appId)
      const next = [...rows]
      if (index < 0) next.push(instance)
      else next[index] = instance
      return { ...previous, [integration]: next }
    })
  }, [])

  const dropInstance = useCallback((integration: string, appId: string) => {
    setInstancesByIntegration((previous) => {
      const rows = previous[integration] ?? []
      return { ...previous, [integration]: rows.filter((row) => row.appId !== appId) }
    })
  }, [])

  return {
    integrations, instancesByIntegration, loading, error, reload: load, putInstance, dropInstance,
  }
}
