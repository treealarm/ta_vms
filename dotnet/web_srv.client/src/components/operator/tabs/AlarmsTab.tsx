import { useEffect, useState } from 'react'
import {
  Alert, Box, Button, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle,
  Snackbar, Stack, TextField, ToggleButton, ToggleButtonGroup, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { acknowledgeZoneAlarms } from '../../../api/controlApi'
import { errorText } from '../../../api/requestJson'
import type { MapAlarm } from '../../../dto/mapDtos'
import { useAppDispatch, useAppSelector } from '../../../store'
import {
  contextAlarmsInvalidated, contextAlarmsKey, loadContextAlarms, nextContextAlarmsGeneration,
} from '../../../store/contextAlarmsSlice'
import { loadAlarms } from '../../../store/alarmsSlice'
import { alarmSections } from '../../alarms/alarmSections'
import { AlarmHandleDialog } from '../../alarms/AlarmAction'
import MapObjectList from '../../maps/MapObjectList'
import { useOperatorContext } from '../operatorState'

type ZoneDialogState = { zoneId: string; title: string; requiresComment: boolean }

/**
 * The Alarms tab: the queue of one object's area, or the whole visible queue, from the same
 * loader with different arguments. The two modes keep their own pages, so switching one way and
 * back does not lose the other; a row handled here is replaced in every mounted queue at once.
 */
export default function AlarmsTab() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const { nodeId, scope, setScope, markers, selectAlarmNode } = useOperatorContext()
  const spaces = useAppSelector((s) => s.spatial.spaces)
  const cameras = useAppSelector((s) => s.live.cameraStatesById)

  const key = contextAlarmsKey(scope === 'all' ? null : nodeId, scope)
  const page = useAppSelector((s) => s.contextAlarms.pages[key])
  const revision = useAppSelector((s) => s.contextAlarms.revision)

  const [alarmDialog, setAlarmDialog] = useState<MapAlarm | null>(null)
  const [zoneDialog, setZoneDialog] = useState<ZoneDialogState | null>(null)
  const [zoneComment, setZoneComment] = useState('')
  const [zoneBusy, setZoneBusy] = useState(false)
  const [notice, setNotice] = useState<{ severity: 'success' | 'warning' | 'error'; text: string } | null>(null)

  const load = (more = false) => {
    if (scope === 'context' && !nodeId) return
    void dispatch(loadContextAlarms({
      key,
      objectId: scope === 'all' ? undefined : (nodeId ?? undefined),
      includeDescendants: scope === 'context',
      includeDevices: scope === 'context',
      more,
      generation: nextContextAlarmsGeneration(key),
    }))
  }

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { load() }, [dispatch, key, nodeId, scope, revision])

  const rows = [...(page?.open ?? []), ...(page?.closed ?? [])]
  const sections = alarmSections(rows, {
    t,
    markers,
    cameraName: (cameraId) => cameras[cameraId]?.name,
    spaceName: (id) => spaces.find((space) => space.id === id)?.name,
    selectedId: nodeId,
    onSelect: (alarm) => { if (alarm.objectId) selectAlarmNode(alarm.objectId) },
    onHandle: (alarm) => setAlarmDialog(alarm),
    onAcknowledgeZone: (zoneId, title, alarms) => {
      setZoneDialog({
        zoneId,
        title,
        requiresComment: alarms.some(
          (alarm) => alarm.status !== 'closed' && !!alarm.ackRequiresComment),
      })
      setZoneComment('')
    },
  })

  if (sections.length === 0) {
    sections.push({
      title: t('maps.alarms'),
      empty: t('operator.alarms.empty'),
      items: [],
    })
  }

  if (page?.openHasMore || page?.closedHasMore) {
    sections[sections.length - 1].items.push({
      key: 'context-alarms:more',
      primary: t('maps.tree.more'),
      onClick: () => load(true),
    })
  }

  const submitZone = async () => {
    if (!zoneDialog) return

    setZoneBusy(true)
    try {
      const result = await acknowledgeZoneAlarms(zoneDialog.zoneId, zoneComment)
      const accepted = t('control.acknowledgeAccepted', { count: result.acknowledged })
      const left = t('control.acknowledgeRejected', { count: result.rejected.length })
      setNotice({
        severity: result.rejected.length === 0 ? 'success' : 'warning',
        text: result.rejected.length === 0 ? accepted : `${accepted} · ${left}`,
      })
      setZoneDialog(null)
      void dispatch(loadAlarms({}))
      // The acknowledgement names no rows, only counts: every queue reloads its area, not just
      // the page this dialog was opened from.
      dispatch(contextAlarmsInvalidated())
    } catch (e) {
      setNotice({ severity: 'error', text: errorText(e) })
    } finally {
      setZoneBusy(false)
    }
  }

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', p: 1.5 }}>
      <Stack direction="row" spacing={1.5} alignItems="center" sx={{ mb: 1 }}>
        <ToggleButtonGroup
          size="small"
          exclusive
          value={scope}
          onChange={(_, value: 'context' | 'all' | null) => { if (value) setScope(value) }}
        >
          <ToggleButton value="context" disabled={!nodeId}>{t('operator.alarms.context')}</ToggleButton>
          <ToggleButton value="all">{t('operator.alarms.all')}</ToggleButton>
        </ToggleButtonGroup>
        {page?.loading && rows.length > 0 ? <CircularProgress size={16} /> : null}
      </Stack>

      {page?.error ? <Alert severity="error" sx={{ mb: 1 }}>{page.error}</Alert> : null}

      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
        {!page?.loaded && page?.loading ? (
          <Stack alignItems="center" py={3}><CircularProgress size={22} /></Stack>
        ) : (
          <MapObjectList sections={sections} />
        )}
      </Box>

      {scope === 'context' && !page?.loading && rows.length === 0 ? (
        <Stack alignItems="flex-start" sx={{ pt: 1 }}>
          <Typography variant="body2" color="text.secondary" sx={{ mb: 0.5 }}>
            {t('operator.alarms.contextEmptyHint')}
          </Typography>
          <Button size="small" onClick={() => setScope('all')}>{t('operator.alarms.all')}</Button>
        </Stack>
      ) : null}

      {alarmDialog ? (
        <AlarmHandleDialog
          alarm={alarmDialog}
          onClose={() => setAlarmDialog(null)}
          onDone={load}
        />
      ) : null}

      {zoneDialog ? (
        <Dialog open onClose={() => setZoneDialog(null)} maxWidth="xs" fullWidth>
          <DialogTitle>{t('control.acknowledgeAll')}</DialogTitle>
          <DialogContent>
            <Typography variant="body2" sx={{ mb: 2 }}>{zoneDialog.title}</Typography>
            <TextField
              multiline
              minRows={2}
              fullWidth
              required={zoneDialog.requiresComment}
              label={zoneDialog.requiresComment ? t('alarms.commentRequired') : t('alarms.comment')}
              value={zoneComment}
              onChange={(event) => setZoneComment(event.target.value)}
            />
          </DialogContent>
          <DialogActions>
            <Button onClick={() => setZoneDialog(null)}>{t('common.cancel')}</Button>
            <Button
              variant="contained"
              disabled={zoneBusy || (zoneDialog.requiresComment && zoneComment.trim() === '')}
              onClick={() => void submitZone()}
            >
              {t('control.acknowledgeAll')}
            </Button>
          </DialogActions>
        </Dialog>
      ) : null}

      <Snackbar
        open={notice !== null}
        autoHideDuration={6000}
        onClose={() => setNotice(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        {notice ? (
          <Alert severity={notice.severity} onClose={() => setNotice(null)} sx={{ fontSize: '0.85rem' }}>
            {notice.text}
          </Alert>
        ) : undefined}
      </Snackbar>
    </Box>
  )
}
