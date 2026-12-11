import { useCallback, useEffect, useState } from 'react'
import {
  Accordion, AccordionDetails, AccordionSummary, Alert, Box, Chip, CircularProgress,
  IconButton, Stack, Tooltip, Typography,
} from '@mui/material'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import RefreshIcon from '@mui/icons-material/Refresh'
import { useTranslation } from 'react-i18next'
import { listIntegrations, probeIntegrationHealth } from '../api/integrationsApi'
import { errorText } from '../api/requestJson'
import type { IntegrationDto, IntegrationHealthDto, IntegrationKindDto } from '../dto/dtos'
import { translateKey } from '../i18n/translateKey'
import DetailToolbar from './settings/DetailToolbar'
import MasterDetailLayout from './settings/MasterDetailLayout'
import SettingsListItem from './settings/SettingsListItem'

// Read-only in D0: which integrations have registered, how fresh their instances are, and what
// each kind declares. app_id is a deployment fact and is never shown here.
export default function IntegrationsPanel() {
  const { t } = useTranslation()
  const [items, setItems] = useState<IntegrationDto[]>([])
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [health, setHealth] = useState<IntegrationHealthDto | null>(null)
  const [healthLoading, setHealthLoading] = useState(false)
  const [healthError, setHealthError] = useState<string | null>(null)
  const [healthReload, setHealthReload] = useState(0)

  const load = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const next = await listIntegrations()
      setItems(next)
      setSelectedId((previous) =>
        next.some((item) => item.id === previous) ? previous : next[0]?.id ?? null)
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    void load()
  }, [load])

  // The health aggregate is asked for the selected integration, on demand and on a manual
  // refresh: it reaches every live instance, and the page must not do that for every row.
  useEffect(() => {
    if (!selectedId) {
      setHealth(null)
      setHealthError(null)
      return
    }

    let cancelled = false
    setHealthLoading(true)
    setHealthError(null)
    void probeIntegrationHealth(selectedId)
      .then((next) => { if (!cancelled) setHealth(next) })
      .catch((e) => {
        if (cancelled) return
        setHealth(null)
        setHealthError(errorText(e))
      })
      .finally(() => { if (!cancelled) setHealthLoading(false) })

    return () => { cancelled = true }
  }, [selectedId, healthReload])

  const statusOf = (integration: IntegrationDto) => {
    if (integration.builtin) {
      return { label: t('integrations.builtin'), color: 'default' as const }
    }
    if (integration.available) {
      return { label: t('integrations.available'), color: 'success' as const }
    }
    return { label: t('integrations.noConnection'), color: 'warning' as const }
  }

  const selected = items.find((item) => item.id === selectedId) ?? null

  const list = items.map((integration) => {
    const status = statusOf(integration)
    return (
      <SettingsListItem
        key={integration.id}
        selected={integration.id === selectedId}
        onClick={() => setSelectedId(integration.id)}
        primary={integration.id}
        secondary={`${status.label} · ${integration.availableInstances}/${integration.instances}`}
      />
    )
  })

  return (
    <MasterDetailLayout
      listTitle={t('integrations.title')}
      listActions={(
        <Tooltip title={t('integrations.refresh')}>
          <span>
            <IconButton
              size="small"
              aria-label={t('integrations.refresh')}
              onClick={() => void load()}
              disabled={loading}
            >
              <RefreshIcon fontSize="small" />
            </IconButton>
          </span>
        </Tooltip>
      )}
      list={list}
    >
      {selected === null ? (
        <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
          <Stack spacing={1.5}>
            {loading && <CircularProgress size={24} />}
            {error && <Alert severity="error">{error}</Alert>}
            {!loading && !error && (
              <Typography variant="body2" color="text.secondary">{t('integrations.empty')}</Typography>
            )}
          </Stack>
        </Box>
      ) : (
        <>
          <DetailToolbar
            title={selected.id}
            subtitle={`${t('integrations.apiVersion')} ${selected.apiVersion}`}
            dirty={false}
            hideApply
            extra={<Chip size="small" color={statusOf(selected).color} label={statusOf(selected).label} />}
            error={error}
          />
          <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
            <Stack spacing={1.5} sx={{ maxWidth: 760 }}>
              <Row label={t('integrations.versions')} value={selected.versions.join(', ') || '—'} />
              <Row
                label={t('integrations.instances')}
                value={`${selected.availableInstances}/${selected.instances}`}
              />
              <Row
                label={t('integrations.lastSeen')}
                value={selected.lastSeenAt ? new Date(selected.lastSeenAt).toLocaleString() : '—'}
              />
              <Stack direction="row" spacing={1} alignItems="center" sx={{ pt: 1 }}>
                <Typography variant="subtitle2">{t('integrations.health.title')}</Typography>
                <Tooltip title={t('integrations.health.check')}>
                  <span>
                    <IconButton
                      size="small"
                      aria-label={t('integrations.health.check')}
                      onClick={() => setHealthReload((value) => value + 1)}
                      disabled={healthLoading}
                    >
                      <RefreshIcon fontSize="small" />
                    </IconButton>
                  </span>
                </Tooltip>
                {healthLoading && <CircularProgress size={16} />}
              </Stack>
              {healthError && (
                <Alert severity="error" onClose={() => setHealthError(null)}>
                  {healthError}
                </Alert>
              )}
              {health && <HealthDetail health={health} />}
              <Typography variant="subtitle2" sx={{ pt: 1 }}>{t('integrations.kinds')}</Typography>
              {selected.kinds.map((kind) => <KindDetail key={kind.kind} kind={kind} />)}
            </Stack>
          </Box>
        </>
      )}
    </MasterDetailLayout>
  )
}

function Row({ label, value }: { label: string; value: React.ReactNode }) {
  return (
    <Stack direction="row" spacing={2}>
      <Typography variant="body2" color="text.secondary" sx={{ width: 160, flexShrink: 0 }}>
        {label}
      </Typography>
      <Typography variant="body2" component="div">{value}</Typography>
    </Stack>
  )
}

function HealthDetail({ health }: { health: IntegrationHealthDto }) {
  const { t } = useTranslation()
  const color: 'default' | 'success' | 'warning' | 'error' =
    health.status === 'healthy'
      ? 'success'
      : health.status === 'degraded'
        ? 'warning'
        : health.status === 'builtin'
          ? 'default'
          : 'error'

  return (
    <Stack spacing={0.5}>
      <Box>
        <Chip
          size="small"
          color={color}
          label={t(`integrations.health.${health.status}`, { defaultValue: health.status })}
        />
      </Box>
      {health.status !== 'builtin' && (
        <>
          <Row label={t('integrations.health.probed')} value={String(health.probed)} />
          <Row label={t('integrations.health.failed')} value={String(health.failed)} />
          <Row label={t('integrations.health.activeDevices')} value={String(health.activeDevices)} />
          <Row
            label={t('integrations.health.checkedAt')}
            value={health.checkedAt ? new Date(health.checkedAt).toLocaleString() : '—'}
          />
          {health.lastError && (
            <Row label={t('integrations.health.lastError')} value={health.lastError} />
          )}
          {health.invalidConfigs.length > 0 && (
            <Stack spacing={0.5}>
              <Typography variant="body2" color="text.secondary">
                {t('integrations.health.invalidConfigs')}
              </Typography>
              {health.invalidConfigs.map((config) => (
                <Typography key={config.deviceId} variant="caption" component="div">
                  {config.deviceId}:{' '}
                  {config.errors.map((error) => `${error.field}: ${error.message}`).join('; ')}
                </Typography>
              ))}
            </Stack>
          )}
        </>
      )}
    </Stack>
  )
}

function KindDetail({ kind }: { kind: IntegrationKindDto }) {
  const { t } = useTranslation()

  return (
    <Accordion disableGutters>
      <AccordionSummary expandIcon={<ExpandMoreIcon />}>
        <Typography variant="body2" sx={{ fontWeight: 600, mr: 1 }}>
          {translateKey(t, kind.titleKey, kind.kind)}
        </Typography>
        <Typography variant="caption" color="text.secondary">{kind.kind}</Typography>
      </AccordionSummary>
      <AccordionDetails>
        <Stack spacing={1}>
          <Row label="container" value={kind.container} />
          <Row label="config_storage" value={kind.configStorage} />
          <Row label="connection_loss_state" value={kind.connectionLossState} />
          <Row
            label={t('integrations.placement')}
            value={`placeable: ${kind.placeable} · children: ${kind.childrenPlaceable}`}
          />
          <Section title={t('integrations.fields')} items={kind.fields.map((field) =>
            `${field.name}: ${field.type}${field.required ? ' *' : ''}`)} />
          <Section title={t('integrations.states')} items={kind.states.map((state) =>
            `${state.code} · ${state.class}`)} />
          <Section title={t('integrations.commands')} items={kind.commands.map((command) => {
            const title = translateKey(t, command.titleKey, command.id)
            return command.idempotent
              ? `${title} · ${t('integrations.idempotent')}`
              : title
          })} />
          <Section title={t('integrations.capabilities')} items={kind.capabilities.map((capability) =>
            `${capability.id} v${capability.version}`)} />
          <Section title={t('integrations.extensions')} items={kind.extensions.map((extension) =>
            `${extension.id} v${extension.version} · ${extension.schema}`)} />
          <Section title={t('integrations.objectTypes')} items={kind.objectTypes.map((objectType) =>
            objectType.parent ? `${objectType.kind} → ${objectType.parent}` : objectType.kind)} />
          <Section title="features" items={kind.features} />
        </Stack>
      </AccordionDetails>
    </Accordion>
  )
}

function Section({ title, items }: { title: string; items: string[] }) {
  if (items.length === 0) return null

  return (
    <Box>
      <Typography variant="caption" color="text.secondary">{title}</Typography>
      <Typography variant="body2" component="div">{items.join(', ')}</Typography>
    </Box>
  )
}
