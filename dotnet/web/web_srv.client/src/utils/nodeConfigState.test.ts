import { describe, expect, it } from 'vitest'
import { nodeConfigExecutionErrors, nodeConfigLag } from './nodeConfigState'
import type { DeploymentNodeConsumerDto } from '../dto/dtos'

const CAMERA_ERROR = "camera 'camera-1' is unavailable"

const consumer = (
  consumerId: string,
  generation: number,
  error = '',
): DeploymentNodeConsumerDto => ({
  consumerId,
  generation,
  error,
  updatedAt: '2026-12-30T10:00:00Z',
})

const node = (
  applied: number,
  authority: number,
  consumers: DeploymentNodeConsumerDto[] = [],
  status = 'applied',
) => ({
  configStatus: status,
  configAuthorityGeneration: authority,
  configAppliedGeneration: applied,
  configConsumers: consumers,
})

describe('node configuration lag and execution errors', () => {
  it('reports no report yet as unknown', () => {
    expect(nodeConfigLag(node(0, 5, [], ''))).toEqual({ kind: 'unknown' })
  })

  it('reports the node behind the Site authority generation', () => {
    expect(nodeConfigLag(node(4, 7, [consumer('vms', 4)]))).toEqual({
      kind: 'behind',
      applied: 4,
      authority: 7,
    })
  })

  it('reports applied without consumer confirmations as unconfirmed', () => {
    expect(nodeConfigLag(node(7, 7))).toEqual({ kind: 'unconfirmed', applied: 7 })
  })

  it('reports a consumer behind the applied generation', () => {
    expect(nodeConfigLag(node(7, 7, [consumer('vms', 6), consumer('vmsfs', 7)]))).toEqual({
      kind: 'consumersBehind',
      confirmed: 6,
      applied: 7,
    })
  })

  it('reports in sync when every consumer confirmed the applied generation', () => {
    expect(nodeConfigLag(node(7, 7, [consumer('vms', 7), consumer('vmsfs', 7)]))).toEqual({
      kind: 'synced',
      generation: 7,
    })
  })

  it('keeps an execution error separate from a correct synced snapshot', () => {
    const current = node(7, 7, [consumer('vms', 7, CAMERA_ERROR), consumer('vmsfs', 7)])
    expect(nodeConfigLag(current)).toEqual({ kind: 'synced', generation: 7 })
    expect(nodeConfigExecutionErrors(current)).toEqual([
      { consumerId: 'vms', error: CAMERA_ERROR },
    ])
  })
})
