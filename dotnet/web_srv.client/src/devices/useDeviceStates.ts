import { useEffect, useMemo, useState } from 'react'
import { mapApi, mapLiveUrl } from '../api/mapApi'
import type { DeviceDto } from '../dto/dtos'
import type { MapAlarmState, MapObjectState, MapStateDescription } from '../dto/mapDtos'
import { useMapLive } from '../hooks/useMapLive'
import { useAppDispatch, useAppSelector } from '../store'
import { loadVisualStates } from '../store/statesSlice'

// The server caps one GetDeviceNodes call; the page's own size keeps us far below it.
const MaxNodeKeys = 500

const keyOf = (kind: string, deviceId: string): string => `${kind}:${deviceId}`

/**
 * The map's live view of the loaded devices. The browser knows a device by kind and id and cannot
 * compute its hashed node id, so the node ids come from the map once per page; from then on the
 * ordinary states read and the watch stream keep the dots and chips current.
 */
export function useDeviceStates(devices: readonly DeviceDto[]) {
  const dispatch = useAppDispatch()
  const states = useAppSelector((state) => state.states.states)
  const alarms = useAppSelector((state) => state.states.alarms)
  const descriptions = useAppSelector((state) => state.states.descriptions)
  const [nodes, setNodes] = useState<Record<string, string>>({})

  const signature = useMemo(
    () => devices.map((device) => keyOf(device.kind, device.id)).join('|'),
    [devices],
  )

  useEffect(() => {
    if (!signature) return

    const keys = signature.split('|')
      .slice(0, MaxNodeKeys)
      .map((key) => {
        const separator = key.indexOf(':')
        return { kind: key.slice(0, separator), deviceId: key.slice(separator + 1) }
      })

    let cancelled = false
    void mapApi.getDeviceNodes(keys)
      .then((response) => {
        if (cancelled) return
        const next: Record<string, string> = {}
        for (const node of response.nodes ?? []) {
          if (node?.found && node.nodeId && node.kind && node.deviceId) {
            next[keyOf(node.kind, node.deviceId)] = node.nodeId
          }
        }
        setNodes(next)
      })
      .catch(() => {
        // A map that is not answering leaves the status dots "unknown"; the registry itself
        // stays usable, which is what the page is for.
        if (!cancelled) setNodes({})
      })

    return () => { cancelled = true }
  }, [signature])

  const idsKey = useMemo(() => Object.values(nodes).join('|'), [nodes])

  useEffect(() => {
    if (!idsKey) return
    void dispatch(loadVisualStates(idsKey.split('|')))
  }, [idsKey, dispatch])

  const liveUrl = useMemo(
    () => (idsKey ? mapLiveUrl({ ids: idsKey.split('|') }) : null),
    [idsKey],
  )

  useMapLive(liveUrl, (message) => {
    if (message.action !== 'set_visual_states' && message.action !== 'set_ids2update') return
    const changed = (message.items ?? [])
      .map((item) => item.objectId)
      .filter((id): id is string => !!id)
    if (changed.length > 0) void dispatch(loadVisualStates(changed))
  })

  return {
    states,
    alarms,
    descriptions,
    nodeIdOf: (kind: string, deviceId: string) => nodes[keyOf(kind, deviceId)],
  } satisfies {
    states: Record<string, MapObjectState>
    alarms: Record<string, MapAlarmState>
    descriptions: Record<string, MapStateDescription>
    nodeIdOf: (kind: string, deviceId: string) => string | undefined
  }
}
