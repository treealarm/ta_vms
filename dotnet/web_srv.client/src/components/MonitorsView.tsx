import { useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import {
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  IconButton,
  Menu,
  MenuItem,
  Snackbar,
  Stack,
  ToggleButton,
  ToggleButtonGroup,
  Tooltip,
  Typography,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import EditIcon from '@mui/icons-material/Edit'
import DeleteIcon from '@mui/icons-material/Delete'
import ShareIcon from '@mui/icons-material/Share'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../store'
import {
  copyMonitorTo,
  loadMonitors,
  removeMonitor,
  restoreMonitor,
  setMonitorCameras,
  setMonitorSlot,
  upsertMonitor,
} from '../store/monitorsSlice'
import type { RestoreMonitorResult } from '../store/monitorsSlice'
import type { MonitorDto, MonitorKind, MonitorLayout } from '../dto/dtos'
import { MONITOR_LAYOUTS } from '../dto/dtos'
import { useConfirm } from './settings/confirmContext'
import { resolveMonitorId } from './navGroups'
import { errorText } from '../api/requestJson'
import MonitorGrid from './MonitorGrid'
import MonitorEditDialog from './MonitorEditDialog'
import WallPlaybackPanel from './wall/WallPlaybackPanel'

/** The sentence naming the step an Undo failed at, in the operator's language. */
const RESTORE_STEP_LABELS: Record<NonNullable<RestoreMonitorResult['failedStep']>, string> = {
  monitor: 'monitors.restoreStepMonitor',
  cameras: 'monitors.restoreStepCameras',
  slots: 'monitors.restoreStepSlots',
  streams: 'monitors.restoreStepStreams',
}

type Props = {
  readOnly?: boolean
  /**
   * 'wall' is the shared, admin-defined video wall. 'investigation' is the operator's own
   * workspace: boards are created and thrown away by the operator, always sit in playback, and
   * take cameras from the whole system rather than from a pre-assigned pool.
   */
  kind?: MonitorKind
}

export default function MonitorsView({ readOnly = false, kind = 'wall' }: Props) {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const confirm = useConfirm()
  const allMonitors = useAppSelector((state) => state.monitors.monitors)
  const status = useAppSelector((state) => state.monitors.status)
  // Selected as the stored map and turned into a list here, not inside the selector: Object.values
  // builds a new array on every call, so react-redux sees a changed result on every store update
  // and re-renders this view for changes that have nothing to do with it.
  const camerasById = useAppSelector((state) => state.live.cameraStatesById)
  const allCameras = useMemo(() => Object.values(camerasById), [camerasById])
  const [searchParams, setSearchParams] = useSearchParams()

  const investigation = kind === 'investigation'
  const monitors = useMemo(() => allMonitors.filter((m) => m.kind === kind), [allMonitors, kind])

  // The selection lives in ?monitorId=, so the navigation tree and this page cannot disagree: a
  // tree click changes the query only, and this view follows. An absent or unknown id falls back
  // to the first monitor, which is also what the tree highlights.
  const requestedMonitorId = searchParams.get('monitorId')
  const selectedMonitorId = resolveMonitorId(monitors, requestedMonitorId)
  const selectedMonitor = selectedMonitorId
    ? monitors.find((m) => m.monitorId === selectedMonitorId) ?? null
    : null

  // Replaces the monitor in the URL without dropping the parameters of another route, and drops
  // the event-arrival parameters: they belong to the monitor that was opened from the event.
  const writeMonitorParam = (monitorId: string | null) => {
    setSearchParams((previous) => {
      const next = new URLSearchParams(previous)
      if (monitorId) next.set('monitorId', monitorId)
      else next.delete('monitorId')
      next.delete('cameraId')
      next.delete('seekMs')
      return next
    }, { replace: true })
  }

  const [dialogOpen, setDialogOpen] = useState(false)
  const [editingMonitorId, setEditingMonitorId] = useState<string | null>(null)
  const [addAnchor, setAddAnchor] = useState<HTMLElement | null>(null)
  const [shareAnchor, setShareAnchor] = useState<HTMLElement | null>(null)
  const [users, setUsers] = useState<string[]>([])
  // The board just deleted, held so Undo can put its contents back; it is a snapshot, because the
  // store row is gone by the time the snackbar appears.
  const [undo, setUndo] = useState<MonitorDto | null>(null)
  const [restoring, setRestoring] = useState(false)
  // State alone is a render late: a double click on Undo before it re-renders would start two
  // rebuilds and create two boards.
  const restoringRef = useRef(false)
  // What an Undo could not bring back, with the step it stopped at.
  const [restoreNotice, setRestoreNotice] = useState<string | null>(null)

  useEffect(() => {
    void dispatch(loadMonitors())
  }, [dispatch])

  // Recipients for "send a copy". Empty without Keycloak — there is nobody to name, and the share
  // control stays hidden.
  useEffect(() => {
    if (!investigation) return
    fetch('/api/auth/users')
      .then((r) => (r.ok ? (r.json() as Promise<{ username: string }[]>) : []))
      .then((list) => setUsers(list.map((u) => u.username)))
      .catch(() => setUsers([]))
  }, [investigation])

  const editingMonitor = editingMonitorId ? (monitors.find((m) => m.monitorId === editingMonitorId) ?? null) : null

  const handleOpenCreate = () => {
    setEditingMonitorId(null)
    setDialogOpen(true)
  }

  const handleOpenEdit = (monitorId: string) => {
    setEditingMonitorId(monitorId)
    setDialogOpen(true)
  }

  const handleDialogSave = async (name: string, layout: MonitorLayout, cameraIds: string[]) => {
    setDialogOpen(false)
    const existing = editingMonitorId ? monitors.find((m) => m.monitorId === editingMonitorId) : null
    const result = await dispatch(
      upsertMonitor({
        monitorId: existing?.monitorId ?? '',
        name,
        layout,
        cameraIds: existing?.cameraIds ?? [],
        slots: existing?.slots ?? [],
        kind,
        owner: '',
      })
    )

    if (upsertMonitor.fulfilled.match(result)) {
      const savedId = result.payload.monitorId
      writeMonitorParam(savedId)
      if (cameraIds.join(',') !== (existing?.cameraIds ?? []).join(',')) {
        await dispatch(setMonitorCameras({ monitorId: savedId, cameraIds }))
      }
    }
  }

  const handleDelete = async (monitorId: string) => {
    const board = monitors.find((m) => m.monitorId === monitorId)
    if (!board) return
    // A board is the operator's own workspace, so it is thrown away with an Undo rather than a
    // question; a wall is shared configuration and keeps the ordinary confirmation.
    if (!investigation) {
      const confirmed = await confirm({
        title: t('monitors.deleteConfirmTitle', { name: board.name }),
        message: t('monitors.deleteConfirmBody'),
      })
      if (!confirmed) return
    }
    const result = await dispatch(removeMonitor(monitorId))
    // A refusal stays on the existing status Alert: the row is still there, and an Undo for a
    // deletion that did not happen would only confuse.
    if (!removeMonitor.fulfilled.match(result)) return
    // The URL named the board that is gone; dropping the id lets the view fall to the next one,
    // or to the empty state, and the tree highlights whatever is now shown.
    if (requestedMonitorId === monitorId) writeMonitorParam(null)
    setRestoreNotice(null)
    if (investigation) setUndo(board)
  }

  const handleUndo = async () => {
    if (!undo || restoringRef.current) return
    const board = undo
    restoringRef.current = true
    setRestoring(true)
    try {
      const result = await dispatch(restoreMonitor(board)).unwrap()
      if (!result.failedStep && result.monitorId) {
        setUndo(null)
        writeMonitorParam(result.monitorId)
        return
      }
      // The board exists in part. Take it out again, so the list does not keep a shell the
      // operator never asked to keep; if even that fails, it stays and the message says so.
      const cleaned = result.monitorId
        ? removeMonitor.fulfilled.match(await dispatch(removeMonitor(result.monitorId)))
        : true
      if (!cleaned && result.monitorId) writeMonitorParam(result.monitorId)
      const step = result.failedStep ? t(RESTORE_STEP_LABELS[result.failedStep]) : ''
      setRestoreNotice(
        t(cleaned ? 'monitors.restoreFailed' : 'monitors.restorePartial', {
          step,
          error: result.error ?? '',
        }),
      )
      setUndo(null)
    } catch (e) {
      setRestoreNotice(errorText(e))
      setUndo(null)
    } finally {
      restoringRef.current = false
      setRestoring(false)
    }
  }

  // Investigation boards are never configured up front: the board is created by the act of putting
  // the first camera on it, so there is no empty-board state to explain or clean up.
  const handleCreateBoard = async (cameraId: string) => {
    setAddAnchor(null)
    const used = new Set(monitors.map((m) => m.name))
    let index = 1
    while (used.has(t('monitors.boardName', { index }))) index += 1
    const name = t('monitors.boardName', { index })

    const result = await dispatch(
      upsertMonitor({ monitorId: '', name, layout: '1x1', cameraIds: [], slots: [], kind, owner: '' })
    )
    if (!upsertMonitor.fulfilled.match(result)) return

    const boardId = result.payload.monitorId
    writeMonitorParam(boardId)
    await dispatch(setMonitorCameras({ monitorId: boardId, cameraIds: [cameraId] }))
    await dispatch(setMonitorSlot({ monitorId: boardId, slotIndex: 0, cameraId }))
  }

  const handleLayoutChange = async (layout: MonitorLayout) => {
    if (!selectedMonitor) return
    await dispatch(upsertMonitor({ ...selectedMonitor, layout }))
  }

  const handleShare = async (username: string) => {
    setShareAnchor(null)
    if (!selectedMonitor) return
    await dispatch(copyMonitorTo({ monitorId: selectedMonitor.monitorId, username }))
  }

  return (
    <Stack spacing={2} sx={{ flex: 1, minHeight: 0 }}>
      <Card sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', overflow: 'hidden' }}>
        <CardContent
          sx={{
            flex: 1,
            minHeight: 0,
            display: 'flex',
            flexDirection: 'column',
            overflow: 'hidden',
            pt: 1,
            '&:last-child': { pb: 2 },
          }}
        >
          {/* The monitor is chosen in the navigation tree; the header only names what is open. */}
          <Box sx={{ display: 'flex', alignItems: 'center', borderBottom: 1, borderColor: 'divider', mb: 2, flexShrink: 0, minHeight: 40 }}>
            <Typography variant="subtitle1" noWrap sx={{ flex: 1, minWidth: 0, fontWeight: 600 }}>
              {selectedMonitor?.name ?? (investigation ? t('monitors.noBoards') : t('monitors.noMonitors'))}
            </Typography>

            {/* Boards belong to the operator, so creating and deleting them is never read-only. */}
            {(!readOnly || investigation) && (
              <Tooltip title={investigation ? t('monitors.newBoard') : t('monitors.newMonitor')}>
                <IconButton
                  size="small"
                  onClick={(e) => (investigation ? setAddAnchor(e.currentTarget) : handleOpenCreate())}
                  sx={{ mx: 1 }}
                >
                  <AddIcon />
                </IconButton>
              </Tooltip>
            )}

            {investigation && selectedMonitor && (
              <>
                <ToggleButtonGroup
                  size="small"
                  exclusive
                  value={selectedMonitor.layout}
                  onChange={(_, v: MonitorLayout | null) => v && void handleLayoutChange(v)}
                  sx={{ mr: 1, '& .MuiToggleButton-root': { px: 0.75, py: 0.25, fontSize: '0.7rem' } }}
                >
                  {MONITOR_LAYOUTS.map((l) => (
                    <ToggleButton key={l} value={l}>{l}</ToggleButton>
                  ))}
                </ToggleButtonGroup>

                {users.length > 0 && (
                  <Tooltip title={t('monitors.shareBoard')}>
                    <IconButton size="small" onClick={(e) => setShareAnchor(e.currentTarget)}>
                      <ShareIcon fontSize="small" />
                    </IconButton>
                  </Tooltip>
                )}
              </>
            )}

            {!readOnly && !investigation && selectedMonitor && (
              <Tooltip title={t('monitors.editMonitor')}>
                <IconButton size="small" onClick={() => handleOpenEdit(selectedMonitor.monitorId)}>
                  <EditIcon fontSize="small" />
                </IconButton>
              </Tooltip>
            )}

            {(!readOnly || investigation) && selectedMonitor && (
              <Tooltip title={investigation ? t('monitors.deleteBoard') : t('monitors.deleteMonitor')}>
                <IconButton size="small" onClick={() => void handleDelete(selectedMonitor.monitorId)} color="error">
                  <DeleteIcon fontSize="small" />
                </IconButton>
              </Tooltip>
            )}
          </Box>

          {/* Monitor grid */}
          {selectedMonitor ? (
            <>
              <MonitorGrid monitor={selectedMonitor} openCameraPool={investigation} />
              <WallPlaybackPanel monitor={selectedMonitor} fixedPlayback={investigation} />
            </>
          ) : (
            <Box sx={{ flex: 1, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
              <Stack alignItems="center" spacing={1}>
                <Typography color="text.secondary">
                  {investigation ? t('monitors.noBoards') : t('monitors.noMonitors')}
                </Typography>
                {investigation ? (
                  <Typography variant="body2" color="text.disabled">{t('monitors.boardHint')}</Typography>
                ) : (
                  !readOnly && (
                    <Typography variant="body2" color="text.disabled">{t('monitors.createHint')}</Typography>
                  )
                )}
              </Stack>
            </Box>
          )}
        </CardContent>
      </Card>

      {status !== 'Ready' && (
        <Alert severity={status.startsWith('Error') ? 'error' : 'info'} sx={{ flexShrink: 0 }}>
          {status}
        </Alert>
      )}

      {restoreNotice && (
        <Alert severity="error" onClose={() => setRestoreNotice(null)} sx={{ flexShrink: 0 }}>
          {restoreNotice}
        </Alert>
      )}

      {/* The deletion already happened on the server; Undo rebuilds the board's contents under a
          new id. The button is disabled while the rebuild is in flight — a second Undo would make
          a second board. */}
      <Snackbar
        open={undo !== null}
        autoHideDuration={restoring ? null : 6000}
        onClose={(_e, reason) => { if (reason !== 'clickaway') setUndo(null) }}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity="success"
          variant="filled"
          onClose={() => setUndo(null)}
          action={
            <Button color="inherit" size="small" disabled={restoring} onClick={() => void handleUndo()}>
              {t('common.undo')}
            </Button>
          }
        >
          {t('common.deleted')}{undo ? ` “${undo.name}”` : ''}
        </Alert>
      </Snackbar>

      {/* Picking a camera here is what creates the board */}
      <Menu anchorEl={addAnchor} open={Boolean(addAnchor)} onClose={() => setAddAnchor(null)}>
        {allCameras.map((c) => (
          <MenuItem key={c.cameraId} onClick={() => void handleCreateBoard(c.cameraId)}>
            {c.name || c.cameraId}
          </MenuItem>
        ))}
      </Menu>

      <Menu anchorEl={shareAnchor} open={Boolean(shareAnchor)} onClose={() => setShareAnchor(null)}>
        {users.map((u) => (
          <MenuItem key={u} onClick={() => void handleShare(u)}>{u}</MenuItem>
        ))}
      </Menu>

      {!readOnly && !investigation && (
        <MonitorEditDialog
          open={dialogOpen}
          monitor={editingMonitor}
          allCameras={allCameras}
          onSave={(name, layout, cameraIds) => void handleDialogSave(name, layout, cameraIds)}
          onClose={() => setDialogOpen(false)}
        />
      )}
    </Stack>
  )
}
