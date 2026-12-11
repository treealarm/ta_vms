import type { IntegrationFieldDto } from '../dto/dtos'

/** A form value: text for string/integer/enum, a boolean for boolean, the raw value when unknown. */
export type DeviceFieldValue = string | boolean | number | null | undefined | unknown

export type DeviceFormValues = Record<string, DeviceFieldValue>
export type DeviceFieldErrors = Record<string, string>

const KNOWN_TYPES = new Set(['string', 'integer', 'boolean', 'enum'])

/** A type this build has no control for. The value is kept and saved, but never interpreted. */
export function isSupportedField(field: IntegrationFieldDto): boolean {
  return KNOWN_TYPES.has(field.type)
}

/** An identity field cannot change on update; an unsupported type has no editor at all. */
export function isReadOnlyField(
  field: IntegrationFieldDto,
  identityFields: readonly string[],
): boolean {
  return identityFields.includes(field.name) || !isSupportedField(field)
}

/** The field values for the form: the stored configuration, with descriptor defaults filled in. */
export function initialFieldValues(
  fields: readonly IntegrationFieldDto[],
  config?: Record<string, unknown> | null,
): DeviceFormValues {
  const values: DeviceFormValues = {}
  for (const field of fields) {
    const stored = config?.[field.name]
    if (stored !== undefined) {
      values[field.name] = toFormValue(field, stored)
    } else if (field.type === 'boolean') {
      values[field.name] = field.defaultValue === 'true'
    } else {
      values[field.name] = field.defaultValue ?? ''
    }
  }
  return values
}

/**
 * The configuration to save. Integers go as numbers and booleans as booleans; an empty optional
 * string is omitted so the server's default applies, and a value of an unsupported type is passed
 * through untouched.
 */
export function fieldsToConfig(
  fields: readonly IntegrationFieldDto[],
  values: DeviceFormValues,
): Record<string, unknown> {
  const config: Record<string, unknown> = {}
  for (const field of fields) {
    const value = values[field.name]
    if (!isSupportedField(field)) {
      if (value !== undefined) config[field.name] = value
      continue
    }
    if (field.type === 'boolean') {
      config[field.name] = value === true
      continue
    }

    const text = toText(value)
    if (!field.required && text.trim() === '') continue
    if (field.type === 'integer' && text.trim() !== '') {
      config[field.name] = Number(text)
      continue
    }
    config[field.name] = text
  }
  return config
}

/**
 * Field errors as codes, not sentences: the form translates them. `required` is the only one an
 * empty value can have; the rest are checked for what was typed. A pattern is anchored like the
 * server anchors it, so the browser refuses the same strings.
 */
export function validateFields(
  fields: readonly IntegrationFieldDto[],
  values: DeviceFormValues,
): DeviceFieldErrors {
  const errors: DeviceFieldErrors = {}

  for (const field of fields) {
    if (!isSupportedField(field) || field.type === 'boolean') continue

    const text = toText(values[field.name])
    if (field.required && text.trim() === '') {
      errors[field.name] = 'required'
      continue
    }
    if (text === '') continue

    if (field.type === 'integer') {
      if (!/^-?\d+$/.test(text)) {
        errors[field.name] = 'integer'
        continue
      }
      const number = Number(text)
      const min = field.min === '' ? null : Number(field.min)
      const max = field.max === '' ? null : Number(field.max)
      if ((min !== null && number < min) || (max !== null && number > max)) {
        errors[field.name] = 'range'
      }
      continue
    }

    if (field.type === 'enum'
        && field.enumValues.length > 0
        && !field.enumValues.includes(text)) {
      errors[field.name] = 'enum'
      continue
    }

    if (field.pattern) {
      try {
        const expression = new RegExp(`^(?:${field.pattern})$`)
        if (!expression.test(text)) errors[field.name] = 'pattern'
      } catch {
        // A pattern this engine cannot compile is the server's to judge; refusing every value
        // here would make a field nobody can fill.
      }
    }
  }

  return errors
}

function toFormValue(field: IntegrationFieldDto, stored: unknown): DeviceFieldValue {
  if (field.type === 'boolean') return stored === true || stored === 'true'
  if (stored === null || stored === undefined) return ''
  if (typeof stored === 'object') return stored
  return String(stored)
}

function toText(value: DeviceFieldValue): string {
  if (typeof value === 'string') return value
  if (typeof value === 'number' || typeof value === 'boolean') return String(value)
  if (value === null || value === undefined) return ''
  return JSON.stringify(value)
}
