import { FormControlLabel, MenuItem, Switch, TextField } from '@mui/material'
import { useTranslation } from 'react-i18next'
import type { IntegrationFieldDto } from '../dto/dtos'
import { translateKey } from '../i18n/translateKey'
import { isSupportedField, type DeviceFieldValue } from './deviceForm'

type Props = {
  field: IntegrationFieldDto
  value: DeviceFieldValue
  onChange: (value: string | boolean) => void
  readOnly?: boolean
  error?: string
  disabled?: boolean
}

/** The human spelling of an undeclared field name: "network_key" reads as "network key". */
const humanizeFieldName = (name: string): string => name.replace(/_/g, ' ')

/**
 * One configuration field, rendered by its declared type. The same row serves the device form and
 * the command parameters, so a field looks and validates the same in both.
 */
export default function DeviceFieldRow({
  field, value, onChange, readOnly, error, disabled,
}: Props) {
  const { t } = useTranslation()
  const label = translateKey(t, `devices.field.${field.name}`, humanizeFieldName(field.name))
  const hint = !isSupportedField(field)
    ? t('devices.field.unsupported')
    : readOnly
      ? t('devices.field.readOnly')
      : undefined
  const helper = error ? t(`devices.field.${error}`) : hint
  const blocked = disabled || readOnly

  if (!isSupportedField(field)) {
    return (
      <TextField
        size="small"
        label={label}
        value={display(value)}
        disabled
        fullWidth
        helperText={helper}
        error={!!error}
      />
    )
  }

  if (field.type === 'boolean') {
    return (
      <FormControlLabel
        control={(
          <Switch
            checked={value === true}
            onChange={(event) => onChange(event.target.checked)}
            disabled={blocked}
          />
        )}
        label={label}
      />
    )
  }

  if (field.type === 'enum') {
    return (
      <TextField
        select
        size="small"
        label={label}
        value={typeof value === 'string' ? value : ''}
        onChange={(event) => onChange(event.target.value)}
        disabled={blocked}
        fullWidth
        helperText={helper}
        error={!!error}
      >
        {field.enumValues.map((option) => (
          <MenuItem key={option} value={option}>{option}</MenuItem>
        ))}
      </TextField>
    )
  }

  return (
    <TextField
      size="small"
      label={label}
      value={typeof value === 'string' ? value : value == null ? '' : String(value)}
      onChange={(event) => onChange(event.target.value)}
      disabled={blocked}
      fullWidth
      required={field.required}
      error={!!error}
      helperText={helper}
      slotProps={{
        htmlInput: { inputMode: field.type === 'integer' ? 'numeric' : undefined },
      }}
    />
  )
}

function display(value: DeviceFieldValue): string {
  if (value === null || value === undefined) return ''
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value)
}
