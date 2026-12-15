import { useEffect, useState } from 'react'
import { mapApi } from '../api/mapApi'
import type { MapNodeCapabilities } from '../dto/mapDtos'

/**
 * What the caller may do with one node. `undefined` while the answer for the node on screen is in
 * flight, `null` when the read failed — the two are kept apart so a structural tab waits for a
 * deep link to prove itself but fails closed once the server has refused or errored. An answer
 * that arrives for a node already left is dropped rather than applied to the new one.
 */
export function useNodeCapabilities(
  nodeId: string | null,
): MapNodeCapabilities | null | undefined {
  const [answer, setAnswer] = useState<
    { nodeId: string; value: MapNodeCapabilities | null } | null
  >(null)

  useEffect(() => {
    if (!nodeId) return

    let cancelled = false
    mapApi.getCapabilities(nodeId)
      .then((value) => { if (!cancelled) setAnswer({ nodeId, value }) })
      .catch(() => { if (!cancelled) setAnswer({ nodeId, value: null }) })
    return () => { cancelled = true }
  }, [nodeId])

  return answer?.nodeId === nodeId ? answer.value : undefined
}
