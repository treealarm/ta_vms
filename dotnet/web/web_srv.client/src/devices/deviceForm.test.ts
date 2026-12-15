import { describe, expect, it } from 'vitest'
import type { IntegrationFieldDto } from '../dto/dtos'
import {
  fieldsToConfig,
  initialFieldValues,
  isReadOnlyField,
  isSupportedField,
  validateFields,
} from './deviceForm'

const field = (overrides: Partial<IntegrationFieldDto>): IntegrationFieldDto => ({
  name: '',
  type: 'string',
  required: false,
  defaultValue: '',
  enumValues: [],
  editableOnUpdate: true,
  pattern: '',
  min: '',
  max: '',
  ...overrides,
})

const hostField = field({ name: 'host', required: true })
const portField = field({ name: 'port', type: 'integer', required: true, min: '1', max: '65535' })
const commissionedField = field({ name: 'commissioned', type: 'boolean', defaultValue: 'true' })
const modeField = field({ name: 'mode', type: 'enum', enumValues: ['auto', 'manual'] })
const serialField = field({ name: 'serial', pattern: '\\d{4}' })
const durationField = field({ name: 'timeout', type: 'duration' })
const identityFieldName = 'network_key'

describe('initialFieldValues', () => {
  it('fills the stored configuration and the defaults', () => {
    const values = initialFieldValues(
      [hostField, portField, commissionedField, modeField],
      { host: '127.0.0.1', port: 47808, mode: 'manual' },
    )

    expect(values.host).toBe('127.0.0.1')
    expect(values.port).toBe('47808')
    expect(values.commissioned).toBe(true)
    expect(values.mode).toBe('manual')
  })
})

describe('validateFields', () => {
  it('requires the required fields', () => {
    expect(validateFields([hostField], { host: '' })).toEqual({ host: 'required' })
  })

  it('refuses a non-integer and respects the range', () => {
    expect(validateFields([portField], { port: 'abc' })).toEqual({ port: 'integer' })
    expect(validateFields([portField], { port: '0' })).toEqual({ port: 'range' })
    expect(validateFields([portField], { port: '47808' })).toEqual({})
  })

  it('accepts only a declared enum value', () => {
    expect(validateFields([modeField], { mode: 'other' })).toEqual({ mode: 'enum' })
    expect(validateFields([modeField], { mode: 'manual' })).toEqual({})
  })

  it('anchors the pattern like the server', () => {
    expect(validateFields([serialField], { serial: '12' })).toEqual({ serial: 'pattern' })
    expect(validateFields([serialField], { serial: '1234' })).toEqual({})
  })
})

describe('fieldsToConfig', () => {
  it('sends integers as numbers and booleans as booleans', () => {
    const config = fieldsToConfig(
      [portField, commissionedField],
      { port: '47808', commissioned: true },
    )

    expect(config).toEqual({ port: 47808, commissioned: true })
  })

  it('omits an empty optional field so the server default applies', () => {
    const config = fieldsToConfig([hostField, modeField], { host: '10.0.0.1', mode: '' })
    expect(config).toEqual({ host: '10.0.0.1' })
  })

  it('passes a value of an unsupported type through untouched', () => {
    const raw = { unit: 'seconds' }
    const config = fieldsToConfig([durationField], { timeout: raw })
    expect(config).toEqual({ timeout: raw })
  })
})

describe('field capabilities', () => {
  it('marks an unsupported type read-only and unsupported', () => {
    expect(isSupportedField(durationField)).toBe(false)
    expect(isReadOnlyField(durationField, [])).toBe(true)
  })

  it('marks an identity field read-only', () => {
    expect(isReadOnlyField(hostField, [identityFieldName])).toBe(false)
    const identity = { ...hostField, name: identityFieldName }
    expect(isReadOnlyField(identity, [identityFieldName])).toBe(true)
  })
})
