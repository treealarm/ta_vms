import { useCallback, useRef, useState } from 'react'
import {
  Alert, Box, Button, Dialog, DialogActions, DialogContent, DialogTitle, IconButton, List,
  ListItem, ListItemText, Stack, Tooltip, Typography,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import { useTranslation } from 'react-i18next'
import { useAppDispatch } from '../../store'
import { addCamera, fetchCameraState } from '../../store/liveSlice'
import type { CameraSetupDto } from '../../dto/dtos'
import { useConfirm } from '../settings/confirmContext'
import { usePanelAction } from '../settings/usePanelAction'
import StreamForm, { type StreamFormHandle } from './StreamForm'

type Props = {
  cameraId: string
  camera: CameraSetupDto
  /** Called after a successful write, so the camera's registry row can follow. */
  onSaved: () => Promise<void>
}

/**
 * The camera's streams, edited in place under their own tab. The camera card holds the list and
 * the dialog: a stream is saved into the same camera write as the card's other fields, and a
 * dialog with unsaved edits asks before it closes — the card's own dirty guard is not involved.
 */
export default function CameraStreamsSection({ cameraId, camera, onSaved }: Props) {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const confirm = useConfirm()
  const { busy, error, clearError, run } = usePanelAction()

  const [editor, setEditor] = useState<{ streamName: string | null } | null>(null)
  const [dialogDirty, setDialogDirty] = useState(false)
  const [saveError, setSaveError] = useState<string | null>(null)
  const formRef = useRef<StreamFormHandle>(null)

  const streams = camera.streams ?? []
  const editing = editor?.streamName
    ? streams.find((stream) => stream.streamName === editor.streamName) ?? null
    : null

  const closeEditor = useCallback(async () => {
    if (busy) return
    if (dialogDirty) {
      const confirmed = await confirm({
        title: t('stream.discardTitle'),
        message: t('stream.discardBody'),
        danger: true,
      })
      if (!confirmed) return
    }
    setEditor(null)
    setDialogDirty(false)
    setSaveError(null)
    clearError()
  }, [busy, dialogDirty, confirm, t, clearError])

  const save = async () => {
    const draft = formRef.current?.getDraft()
    if (!draft) return
    setSaveError(null)
    if (editor?.streamName === null
        && streams.some((stream) => stream.streamName === draft.streamName)) {
      setSaveError(t('stream.duplicateName'))
      return
    }
    const others = streams.filter((stream) => stream.streamName !== draft.streamName)
    await run(async () => {
      const result = await dispatch(addCamera({ ...camera, streams: [...others, draft] }))
      if (addCamera.rejected.match(result))
        throw new Error(result.error.message ?? t('stream.saveFailed'))
      await dispatch(fetchCameraState(cameraId))
      setEditor(null)
      setDialogDirty(false)
      await onSaved()
    })
  }

  const remove = async (streamName: string) => {
    const confirmed = await confirm({
      title: t('stream.deleteConfirmTitle', { name: streamName }),
      message: t('stream.deleteConfirmBody'),
      danger: true,
    })
    if (!confirmed) return
    const filtered = streams.filter((stream) => stream.streamName !== streamName)
    await run(async () => {
      // Clearing the legacy path together with the last stream keeps ToSetupProto from
      // recreating a synthetic "main" stream from the camera's top-level path.
      const payload = filtered.length === 0
        ? { ...camera, streams: filtered, path: '' }
        : { ...camera, streams: filtered }
      const result = await dispatch(addCamera(payload))
      if (addCamera.rejected.match(result))
        throw new Error(result.error.message ?? t('stream.saveFailed'))
      await dispatch(fetchCameraState(cameraId))
      await onSaved()
    })
  }

  return (
    <Box>
      <Stack direction="row" alignItems="center" spacing={1} sx={{ mb: 1.5 }}>
        <Button
          size="small"
          variant="outlined"
          startIcon={<AddIcon />}
          onClick={() => { setSaveError(null); setDialogDirty(false); setEditor({ streamName: null }) }}
          disabled={busy}
        >
          {t('stream.addStream')}
        </Button>
      </Stack>

      {error && <Alert severity="error" onClose={clearError} sx={{ mb: 1 }}>{error}</Alert>}

      {streams.length === 0 ? (
        <Typography variant="body2" color="text.secondary">{t('stream.none')}</Typography>
      ) : (
        <List dense disablePadding>
          {streams.map((stream) => (
            <ListItem
              key={stream.streamName}
              divider
              secondaryAction={(
                <Stack direction="row" spacing={0.5}>
                  <Tooltip title={t('common.edit')}>
                    <span>
                      <IconButton
                        size="small"
                        aria-label={t('common.edit')}
                        onClick={() => { setSaveError(null); setDialogDirty(false); setEditor({ streamName: stream.streamName }) }}
                        disabled={busy}
                      >
                        <EditIcon fontSize="small" />
                      </IconButton>
                    </span>
                  </Tooltip>
                  <Tooltip title={t('stream.deleteStream')}>
                    <span>
                      <IconButton
                        size="small"
                        color="error"
                        aria-label={t('stream.deleteStream')}
                        onClick={() => void remove(stream.streamName)}
                        disabled={busy}
                      >
                        <DeleteIcon fontSize="small" />
                      </IconButton>
                    </span>
                  </Tooltip>
                </Stack>
              )}
            >
              <ListItemText
                primary={stream.streamName}
                secondary={stream.path || stream.profileToken || undefined}
                slotProps={{ primary: { noWrap: true }, secondary: { noWrap: true } }}
              />
            </ListItem>
          ))}
        </List>
      )}

      {editor && (
        <Dialog open onClose={() => void closeEditor()} maxWidth="md" fullWidth>
          <DialogTitle>
            {editor.streamName
              ? editor.streamName
              : t('stream.newStream', { camera: camera.name || cameraId })}
          </DialogTitle>
          <DialogContent>
            <Box sx={{ pt: 1 }}>
              {saveError && (
                <Alert severity="error" sx={{ mb: 1 }} onClose={() => setSaveError(null)}>
                  {saveError}
                </Alert>
              )}
              <StreamForm
                key={editor.streamName ?? 'new'}
                ref={formRef}
                camera={camera}
                cameraId={cameraId}
                initial={editing}
                onDirtyChange={setDialogDirty}
                disabled={busy}
              />
            </Box>
          </DialogContent>
          <DialogActions>
            <Button onClick={() => void closeEditor()} disabled={busy}>{t('common.cancel')}</Button>
            <Button
              variant="contained"
              onClick={() => void save()}
              disabled={busy || (editor.streamName === null && !dialogDirty)}
            >
              {editor.streamName ? t('common.apply') : t('stream.addStream')}
            </Button>
          </DialogActions>
        </Dialog>
      )}
    </Box>
  )
}
