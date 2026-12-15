import { describe, expect, it } from 'vitest'
import { deviceStatus, type DeviceStatusInput } from './deviceStatus'

const lossState = 'OFFLINE'

const live: DeviceStatusInput = {
  enabled: true,
  nodeFound: true,
  alarm: false,
  connectionLossState: lossState,
  states: [],
  hasStateRow: true,
}

describe('deviceStatus', () => {
  it('puts disabled above everything, even an alarm', () => {
    expect(deviceStatus({ ...live, enabled: false, alarm: true })).toBe('disabled')
  })

  it('puts an alarm above a missing node', () => {
    expect(deviceStatus({ ...live, nodeFound: false, alarm: true })).toBe('alarm')
  })

  it('reports a device without a node as offline', () => {
    expect(deviceStatus({ ...live, nodeFound: false })).toBe('offline')
  })

  it('reports the kind connection-loss state as offline', () => {
    expect(deviceStatus({ ...live, states: [lossState] })).toBe('offline')
  })

  it('reports a live state row as ok', () => {
    expect(deviceStatus(live)).toBe('ok')
  })

  it('reports a node without a state row as unknown, not ok', () => {
    expect(deviceStatus({ ...live, hasStateRow: false })).toBe('unknown')
  })
})
