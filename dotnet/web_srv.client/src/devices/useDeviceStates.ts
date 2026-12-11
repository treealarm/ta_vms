import { useEffect, useMemo, useRef, useState } from 'react'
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
 * compute its hashed node id, so the node ids come from the map: each page asks only for the
 * devices whose ids are not known yet, in batches of the server's limit. From then on the ordinary
 * states read and the watch stream keep the dots and chips current.
 */
export function useDeviceStates(devices: readonly DeviceDto[]) {
  const dispatch = useAppDispatch()
  const states = useAppSelector((state) => state.states.states)
  const alarms = useAppSelector((state) => state.states.alarms)
  const descriptions = useAppSelector((state) => state.states.descriptions)
  const [nodes, setNodes] = useState<Record<string, string>>({})
  const known = useRef<Record<string, string>>({})

  const entries = useMemo(
    () => devices.map((device) => ({
      kind: device.kind,
      deviceId: device.id,
      key: keyOf(device.kind, device.id),
    })),
    [devices],
  )

  useEffect(() => {
    const missing = entries.filter((entry) => !(entry.key in known.current))
    if (missing.length === 0) return

    let cancelled = false
    void (async () => {
      for (let start = 0; start < missing.length; start += MaxNodeKeys) {
        const chunk = missing.slice(start, start + MaxNodeKeys)
        try {
          const response = await mapApi.getDeviceNodes(
            chunk.map(({ kind, deviceId }) => ({ kind, deviceId })))
          for (const node of response.nodes ?? []) {
            if (node?.found && node.nodeId && node.kind && node.deviceId) {
              known.current[keyOf(node.kind, node.deviceId)] = node.nodeId
            }
          }
          setNodes({ ...known.current })
        } catch {
          // A map that is not answering leaves these devices "unknown"; the registry itself
          // stays usable, which is what the page is for.
        }
        if (cancelled) return
      }
    })()

    return () => { cancelled = true }
  }, [entries])

  // The states and the live scope follow the devices on screen, not every node ever resolved:
  // filtering the list must not keep the old devices in the subscription.
  const idsKey = useMemo(
    () => entries
      .map((entry) => nodes[entry.key])
      .filter((id): id is string => !!id)
      .join('|'),
    [entries, nodes],
  )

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
