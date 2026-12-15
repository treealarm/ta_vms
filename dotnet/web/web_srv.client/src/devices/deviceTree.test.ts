import { describe, expect, it } from 'vitest'
import type {
  DeviceDto, IntegrationDto, IntegrationInstanceDto, IntegrationKindDto, MediaServerNodeDto,
} from '../dto/dtos'
import {
  initialTreeState, instanceName, instanceStatus, instancesComeFromDeployment,
  selectionVersion, serverForInstance, sortInstances, suggestAppId, treeActionsForDevice,
  treeQuery, treeReducer, unknownIntegrations,
} from './deviceTree'

const instance = (
  overrides: Partial<IntegrationInstanceDto> = {},
): IntegrationInstanceDto => ({
  appId: 'vms',
  displayName: 'vms',
  version: '1.0.0',
  lastSeenAt: null,
  available: true,
  placementNode: 'vms',
  desiredState: 'running',
  managedBy: 'defined',
  config: null,
  ...overrides,
})

const device = (overrides: Partial<DeviceDto> = {}): DeviceDto => ({
  id: 'camera-1',
  kind: 'camera',
  integration: 'onvif',
  name: 'camera 1',
  enabled: true,
  generation: 'g',
  configRevision: 1,
  containerId: 'vms',
  instanceAppId: 'vms',
  ...overrides,
})

const kind = (container: string): IntegrationKindDto => ({
  kind: 'camera',
  integration: 'onvif',
  titleKey: 'deviceKind.camera',
  icon: 'camera',
  container,
  connectionLossState: 'DISCONNECTED',
  fields: [],
  capabilities: [],
  states: [],
  commands: [],
  extensions: [],
  features: [],
  configStorage: 'typed',
  placeable: true,
  childrenPlaceable: false,
  identity: null,
  objectTypes: [],
  configSchemaVersion: 1,
})

const integration = (id: string): IntegrationDto => ({
  id,
  apiVersion: 1,
  lastSeenAt: null,
  available: true,
  builtin: false,
  instances: 0,
  availableInstances: 0,
  versions: [],
  kinds: [],
  titleKey: `integration.${id}`,
  instanceFields: [],
})

const server = (serverId: string, onvifId: string): MediaServerNodeDto => ({
  serverId,
  status: 'online',
  onvifId,
})

const pageSize = 25

describe('the tree query', () => {
  it('starts with nothing selected, so nothing is asked for', () => {
    expect(initialTreeState.group).toEqual({ kind: 'none' })
    expect(treeQuery(initialTreeState, pageSize)).toEqual({ pageSize })
  })

  it('filters a group by integration', () => {
    expect(treeQuery(
      { group: { kind: 'integration', integration: 'bacnet' }, instance: null },
      pageSize,
    )).toEqual({ pageSize, integration: 'bacnet' })
  })

  it('narrows an instance to its app id, not its group', () => {
    expect(treeQuery(
      {
        group: { kind: 'integration', integration: 'bacnet' },
        instance: { integration: 'bacnet', appId: 'bacnet1' },
      },
      pageSize,
    )).toEqual({ pageSize, instanceAppId: 'bacnet1' })
  })

  it('asks for unassigned devices without an integration filter', () => {
    expect(treeQuery({ group: { kind: 'unassigned' }, instance: null }, pageSize))
      .toEqual({ pageSize, unassignedInstance: true })
  })
})

describe('tree selection', () => {
  it('drops the device when a group is opened, and the instance accepts its own selection', () => {
    const withDevice = treeReducer(initialTreeState, { type: 'selectDevice', deviceId: 'camera-1' })
    const regrouped = treeReducer(withDevice, {
      type: 'selectGroup', group: { kind: 'integration', integration: 'onvif' },
    })
    expect(regrouped).toEqual({
      group: { kind: 'integration', integration: 'onvif' },
      instance: null,
      deviceId: null,
    })

    const onInstance = treeReducer(regrouped, {
      type: 'selectInstance', instance: { integration: 'onvif', appId: 'vms' },
    })
    expect(onInstance.instance).toEqual({ integration: 'onvif', appId: 'vms' })
    expect(onInstance.group).toEqual({ kind: 'integration', integration: 'onvif' })
  })

  it('keeps the open instance when a device under it is selected', () => {
    const onInstance = treeReducer(initialTreeState, {
      type: 'selectInstance', instance: { integration: 'onvif', appId: 'vms' },
    })
    const onDevice = treeReducer(onInstance, { type: 'selectDevice', deviceId: 'camera-1' })
    expect(onDevice.instance).toEqual({ integration: 'onvif', appId: 'vms' })
    expect(onDevice.deviceId).toBe('camera-1')
  })

  it('applies a requested selection only while it is still the latest', () => {
    const versions = selectionVersion()
    const first = versions.begin()
    expect(versions.isCurrent(first)).toBe(true)
    const second = versions.begin()
    expect(versions.isCurrent(first)).toBe(false)
    expect(versions.isCurrent(second)).toBe(true)
  })

  it('opens a device with its group and instance, and an unassigned one without an instance', () => {
    expect(treeActionsForDevice(device())).toEqual([
      { type: 'selectGroup', group: { kind: 'integration', integration: 'onvif' } },
      { type: 'selectInstance', instance: { integration: 'onvif', appId: 'vms' } },
      { type: 'selectDevice', deviceId: 'camera-1' },
    ])
    expect(treeActionsForDevice(device({ instanceAppId: '' }))).toEqual([
      { type: 'selectGroup', group: { kind: 'integration', integration: 'onvif' } },
      { type: 'selectDevice', deviceId: 'camera-1' },
    ])
  })
})

describe('instance presentation', () => {
  it('reads a builtin instance from its node, and a registered one as external', () => {
    expect(instanceStatus(instance({ managedBy: 'builtin', available: true }))).toBe('online')
    expect(instanceStatus(instance({ managedBy: 'builtin', available: false }))).toBe('offline')
    expect(instanceStatus(instance({ managedBy: 'registered' }))).toBe('external')
  })

  it('separates a stopped definition from one waiting for apply and one that runs', () => {
    expect(instanceStatus(instance({ desiredState: 'stopped' }))).toBe('stopped')
    expect(instanceStatus(instance({ desiredState: 'running', available: false }))).toBe('pending')
    expect(instanceStatus(instance({ desiredState: 'running', available: true }))).toBe('running')
  })

  it('sorts by the label and falls back to the app id', () => {
    expect(instanceName(instance({ displayName: '' }))).toBe('vms')
    expect(sortInstances([
      instance({ appId: 'vms-2', displayName: 'zulu' }),
      instance({ appId: 'vms', displayName: 'alpha' }),
    ]).map((row) => row.appId)).toEqual(['vms', 'vms-2'])
  })
})

describe('instance helpers', () => {
  it('suggests the integration id, then numbered suffixes', () => {
    expect(suggestAppId('bacnet', [])).toBe('bacnet')
    expect(suggestAppId('bacnet', ['bacnet'])).toBe('bacnet-2')
    expect(suggestAppId('bacnet', ['bacnet', 'bacnet-2'])).toBe('bacnet-3')
  })

  it('finds the video node that carries an instance', () => {
    const servers = [server('vms', 'vmsonvif'), server('vms-2', 'vmsonvif-2')]
    expect(serverForInstance(servers, 'vmsonvif-2')?.serverId).toBe('vms-2')
    expect(serverForInstance(servers, 'missing')).toBeNull()
  })

  it('names the integrations that devices use but the registry does not know', () => {
    expect(unknownIntegrations(
      [integration('onvif')],
      [device(), device({ integration: 'legacy' }), device({ integration: 'legacy' })],
    )).toEqual(['legacy'])
  })

  it('treats server-container kinds as deployment-backed instances', () => {
    expect(instancesComeFromDeployment({
      ...integration('onvif'),
      kinds: [kind('server')],
    })).toBe(true)
    expect(instancesComeFromDeployment({
      ...integration('bacnet'),
      kinds: [kind('root')],
    })).toBe(false)
    expect(instancesComeFromDeployment(integration('onvif'))).toBe(false)
  })
})
