import { describe, expect, it } from 'vitest'
import { detailKind } from './deviceRegistry'

const cameraKind = 'camera'
const panelKind = 'fire_panel'
const sensorKind = 'test_sensor'
const onvifIntegration = 'onvif'
const bacnetIntegration = 'bacnet'
const testIntegration = 'test'

describe('detailKind', () => {
  it('gives the camera its specialized panel', () => {
    expect(detailKind(cameraKind, onvifIntegration)).toBe('camera')
  })

  it('gives every other kind the universal form', () => {
    expect(detailKind(panelKind, bacnetIntegration)).toBe('generic')
    expect(detailKind(sensorKind, testIntegration)).toBe('generic')
  })
})
