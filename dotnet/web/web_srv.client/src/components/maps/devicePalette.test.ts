import { describe, expect, it } from 'vitest'
import type { DeviceDto, DevicePlacementDto, SpaceDto } from '../../dto/dtos'
import { paletteSections } from './devicePalette'

const SPACE = 'space-1'
const OTHER = 'space-2'
const SERVER_A = 'srv-a'
const SERVER_B = 'srv-b'

const device = (id: string, name: string, containerId: string): DeviceDto => ({
  id,
  kind: 'camera',
  integration: 'onvif',
  name,
  enabled: true,
  generation: 'g',
  configRevision: 1,
  containerId,
  instanceAppId: '',
})

const placement = (
  deviceId: string, spaceId: string, isReference: boolean,
): DevicePlacementDto => ({
  deviceId,
  kind: 'camera',
  nodeId: `node-${deviceId}-${spaceId}`,
  deviceNodeId: `canonical-${deviceId}`,
  spaceId,
  isReference,
  lat: 0,
  lon: 0,
})

const space = (id: string, name: string): SpaceDto => ({ id, name, kind: 'map' } as SpaceDto)

describe('paletteSections', () => {
  it('groups by server in the deployment order, devices without one last', () => {
    const sections = paletteSections(
      [device('a', 'alpha', SERVER_B), device('b', 'beta', SERVER_A), device('c', 'panel', '')],
      [], [], [SERVER_A, SERVER_B], SPACE)

    expect(sections.map((s) => s.title)).toEqual([SERVER_A, SERVER_B, ''])
    expect(sections[0].items.map((i) => i.device.id)).toEqual(['b'])
  })

  it('puts what is drawn here first and what stands elsewhere last', () => {
    const sections = paletteSections(
      [device('far', 'far', SERVER_A), device('here', 'here', SERVER_A), device('new', 'new', SERVER_A)],
      [placement('here', SPACE, true), placement('far', OTHER, true)],
      [space(SPACE, 'main'), space(OTHER, 'other floor')],
      [SERVER_A], SPACE)

    expect(sections[0].items.map((i) => i.device.id)).toEqual(['here', 'new', 'far'])
    expect(sections[0].items[2].elsewhere?.id).toBe(OTHER)
  })

  it('keeps a container the server list does not know, before the unassigned group', () => {
    const sections = paletteSections(
      [device('unknown', 'x', 'srv-gone'), device('none', 'y', '')],
      [], [], [SERVER_A], SPACE)

    expect(sections.map((s) => s.title)).toEqual(['srv-gone', ''])
  })
})
