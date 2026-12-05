import { useEffect, useMemo, useState } from 'react'
import {
  Alert, Box, Button, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle,
  IconButton, Snackbar, Stack, TextField, Tooltip, Typography,
} from '@mui/material'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import ArrowUpwardIcon from '@mui/icons-material/ArrowUpward'
import PublicIcon from '@mui/icons-material/Public'
import TrackChangesIcon from '@mui/icons-material/TrackChanges'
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
import { nextAlarmObject } from '../alarmTargets'
import { useOperatorContext } from '../operatorState'

type ZoneDialogState = { zoneId: string; title: string; requiresComment: boolean }

/**
 * The Alarms tab: one queue, filtered by what the operator is working in — the selected object
 * and everything under it, or the whole visible system when nothing is selected. "The whole
 * system" is an override of that filter, not a second view: it can be dropped without clearing
 * the selection, and the selection's own steps — a level up, back — are here beside it.
 */
export default function AlarmsTab() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const {
    nodeId, marker, markers, scope, setScope, selectNode, selectPrevious, previousNodeId,
    selectAlarmNode,
  } = useOperatorContext()
  const spaces = useAppSelector((s) => s.spatial.spaces)
  const cameras = useAppSelector((s) => s.live.cameraStatesById)

  // Nothing selected is the whole system, not an empty queue: the tab is a view of an area, and
  // "no area" is the largest one.
  const mode = nodeId ? scope : 'all'
  const key = contextAlarmsKey(mode === 'all' ? null : nodeId, mode)
  const page = useAppSelector((s) => s.contextAlarms.pages[key])
  const revision = useAppSelector((s) => s.contextAlarms.revision)

  const [alarmDialog, setAlarmDialog] = useState<MapAlarm | null>(null)
  const [zoneDialog, setZoneDialog] = useState<ZoneDialogState | null>(null)
  const [zoneComment, setZoneComment] = useState('')
  const [zoneBusy, setZoneBusy] = useState(false)
  const [notice, setNotice] = useState<{ severity: 'success' | 'warning' | 'error'; text: string } | null>(null)

  const load = (more = false) => {
    void dispatch(loadContextAlarms({
      key,
      objectId: mode === 'all' ? undefined : (nodeId ?? undefined),
      includeDescendants: mode === 'context',
      includeDevices: mode === 'context',
      more,
      generation: nextContextAlarmsGeneration(key),
    }))
  }

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { load() }, [dispatch, key, nodeId, mode, revision])

  const rows = [...(page?.open ?? []), ...(page?.closed ?? [])]
  // Where "go to alarm" leads next: the first object of an active alarm in this area that is not
  // the one already being looked at.
  const nextObject = useMemo(
    () => nextAlarmObject(page?.open ?? [], nodeId),
    [page?.open, nodeId],
  )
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

  const scopeName = mode === 'all'
    ? t('operator.alarms.wholeSystem')
    : (marker?.name ?? nodeId ?? '')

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
      <Stack direction="row" spacing={0.5} alignItems="center" sx={{ mb: 1 }}>
        <Typography
          variant="subtitle2"
          fontWeight={600}
          noWrap
          sx={{ flex: 1, minWidth: 0 }}
          title={t('operator.alarms.scopeTitle', { scope: scopeName })}
        >
          {t('operator.alarms.scopeTitle', { scope: scopeName })}
        </Typography>
        <NavButton
          label={t('operator.alarms.up')}
          disabled={!nodeId || !marker?.parentId}
          onClick={() => selectNode(marker?.parentId ?? null)}
        >
          <ArrowUpwardIcon fontSize="small" />
        </NavButton>
        <NavButton
          label={t('operator.alarms.back')}
          disabled={!previousNodeId}
          onClick={selectPrevious}
        >
          <ArrowBackIcon fontSize="small" />
        </NavButton>
        <NavButton
          label={t('operator.alarms.wholeSystem')}
          disabled={mode === 'all'}
          onClick={() => setScope('all')}
        >
          <PublicIcon fontSize="small" />
        </NavButton>
        <NavButton
          label={t('operator.alarms.findAlarm')}
          disabled={!nextObject}
          onClick={() => { if (nextObject) selectAlarmNode(nextObject) }}
        >
          <TrackChangesIcon fontSize="small" />
        </NavButton>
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

      {mode === 'context' && !page?.loading && rows.length === 0 ? (
        <Typography variant="body2" color="text.secondary" sx={{ pt: 1 }}>
          {t('operator.alarms.contextEmptyHint')}
        </Typography>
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

/** One step of the selection's own navigation: an icon with a tooltip that also names it. */
function NavButton({
  label, disabled, onClick, children,
}: {
  label: string
  disabled?: boolean
  onClick: () => void
  children: React.ReactNode
}) {
  return (
    <Tooltip title={label}>
      {/* A disabled button fires no pointer events, so the tooltip needs a live wrapper. */}
      <span>
        <IconButton size="small" aria-label={label} disabled={disabled} onClick={onClick}>
          {children}
        </IconButton>
      </span>
    </Tooltip>
  )
}
