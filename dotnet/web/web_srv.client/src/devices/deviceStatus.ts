import { ALARM_COLOR } from '../map/nodeStyle'

/** What the device's row and card say about it, in priority order. */
export type DeviceStatus = 'disabled' | 'alarm' | 'offline' | 'ok' | 'unknown'

export type DeviceStatusInput = {
  enabled: boolean
  /** The registry knows the device, the map may not have its node yet. */
  nodeFound: boolean
  alarm: boolean
  /** The kind's connection-loss state, e.g. OFFLINE for a sensor or DISCONNECTED for a camera. */
  connectionLossState: string
  /** The states the map currently reports for the node; their absence is not a state. */
  states: readonly string[]
  /** Whether the map has a live state row at all, even with an empty state list. */
  hasStateRow: boolean
}

/**
 * Disabled wins over everything: a device nobody polls must not look merely offline. An alarm is
 * current whether or not the device still answers. A missing node and the kind's own loss state
 * are offline; a live row is ok; no row at all is unknown — "we have not heard yet" is not "fine".
 */
export function deviceStatus(input: DeviceStatusInput): DeviceStatus {
  if (!input.enabled) return 'disabled'
  if (input.alarm) return 'alarm'
  if (!input.nodeFound) return 'offline'
  if (input.connectionLossState && input.states.includes(input.connectionLossState)) return 'offline'
  if (input.hasStateRow) return 'ok'
  return 'unknown'
}

export const DEVICE_STATUS_COLOR: Record<DeviceStatus, string> = {
  disabled: '#9e9e9e',
  alarm: ALARM_COLOR,
  offline: '#455a64',
  ok: '#2e7d32',
  unknown: '#b0bec5',
}
