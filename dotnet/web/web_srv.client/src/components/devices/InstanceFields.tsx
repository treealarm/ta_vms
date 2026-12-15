import { Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import type { IntegrationFieldDto } from '../../dto/dtos'
import DeviceFieldRow from '../../devices/DeviceFieldRow'
import type { DeviceFieldErrors, DeviceFormValues } from '../../devices/deviceForm'

type Props = {
  fields: readonly IntegrationFieldDto[]
  values: DeviceFormValues
  errors: DeviceFieldErrors
  onChange: (name: string, value: string | boolean) => void
  readOnly?: boolean
  disabled?: boolean
}

/**
 * An instance's own configuration, rendered from the manifest's `instance.config`. The fields are
 * the same descriptors a device uses, so types, defaults and validation behave identically; only
 * the storage differs (the definition row, not a device).
 */
export default function InstanceFields({
  fields, values, errors, onChange, readOnly, disabled,
}: Props) {
  const { t } = useTranslation()

  if (fields.length === 0) {
    return (
      <Typography variant="body2" color="text.secondary">
        {t('devices.instance.noFields')}
      </Typography>
    )
  }

  return (
    <Stack spacing={1.5}>
      {fields.map((field) => (
        <DeviceFieldRow
          key={field.name}
          field={field}
          value={values[field.name]}
          onChange={(value) => onChange(field.name, value)}
          readOnly={readOnly}
          error={errors[field.name]}
          disabled={disabled}
        />
      ))}
    </Stack>
  )
}
