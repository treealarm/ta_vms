import { useCallback, useEffect, useImperativeHandle, useMemo, useState } from 'react'
import {
  Box, Button, Chip, CircularProgress, FormControlLabel, IconButton, InputAdornment, MenuItem,
  Stack, Switch, TextField, Tooltip, Typography,
} from '@mui/material'
import ContentCopyIcon from '@mui/icons-material/ContentCopy'
import FolderOpenIcon from '@mui/icons-material/FolderOpen'
import { useTranslation } from 'react-i18next'
import type { CameraSetupDto, CameraStreamDto, RecordingProfileDto } from '../../dto/dtos'
import { isRecordable } from '../../dto/dtos'
import CameraStream from '../CameraStream'
import StoragePathBrowserDialog from '../StoragePathBrowserDialog'
import { copyToClipboard } from '../../utils/copyToClipboard'
import { buildStreamDraft } from './streamDraft'

type ProfileInfo = { token: string; name: string; width: number; height: number; encoding: string }

export type StreamFormHandle = {
  /** The row this form would save, or null while a new stream still has no name. */
  getDraft: () => CameraStreamDto | null
  /** Something worth asking about before the dialog closes. */
  isDirty: () => boolean
}

type Props = {
  ref?: React.Ref<StreamFormHandle>
  camera: CameraSetupDto
  cameraId: string
  /** The stream being edited, or null for a new one. */
  initial: CameraStreamDto | null
  onDirtyChange: (dirty: boolean) => void
  disabled?: boolean
}

/** The directory part of a configured path, or undefined when there is nothing to go on. */
function folderOf(value: string): string | undefined {
  const trimmed = value.trim()
  if (!trimmed || trimmed.includes('://')) return undefined
  const cut = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'))
  if (cut <= 0) return undefined
  return trimmed.slice(0, cut)
}

/**
 * A stream's fields and lookups, with no dialog and no dirty guard of its own: the camera's
 * streams section owns both. It hands back the row it would save, so the section can put it into
 * the camera's streams with one write.
 */
export default function StreamForm({
  ref, camera, cameraId, initial, onDirtyChange, disabled,
}: Props) {
  const { t } = useTranslation()
  const isNew = initial === null

  const [name, setName] = useState(initial?.streamName ?? '')
  const [path, setPath] = useState(initial?.path ?? '')
  const [profileToken, setProfileToken] = useState(initial?.profileToken ?? '')
  const [webRtc, setWebRtc] = useState(initial?.webRtc ?? isNew)
  const [streamDisabled, setStreamDisabled] = useState(initial?.disabled === true)
  const [recordable, setRecordable] = useState(initial ? isRecordable(initial) : true)
  const [selectedProfileId, setSelectedProfileId] = useState<string>(
    initial?.recordingProfile?.id ?? '')
  const [browsing, setBrowsing] = useState(false)

  const [recordingProfiles, setRecordingProfiles] = useState<RecordingProfileDto[]>([])
  const [profilesLoading, setProfilesLoading] = useState(false)

  const [availableOnvifProfiles, setAvailableOnvifProfiles] = useState<ProfileInfo[]>([])
  const [onvifLoading, setOnvifLoading] = useState(false)
  const [onvifError, setOnvifError] = useState<string | null>(null)

  const [resolvedRtspUrl, setResolvedRtspUrl] = useState<string | null>(null)
  const [rtspUrlLoading, setRtspUrlLoading] = useState(false)
  const [rtspUrlError, setRtspUrlError] = useState<string | null>(null)
  const [rtspUrlCopied, setRtspUrlCopied] = useState(false)

  const snap = useMemo(() => ({
    path: initial?.path ?? '',
    profileToken: initial?.profileToken ?? '',
    webRtc: initial?.webRtc ?? false,
    disabled: initial?.disabled === true,
    recordable: initial ? isRecordable(initial) : true,
    selectedProfileId: initial?.recordingProfile?.id ?? '',
  }), [initial])

  const declared = availableOnvifProfiles.find((profile) => profile.token === profileToken)
  const declaredWidth = declared?.width ?? initial?.declaredWidth ?? 0
  const declaredHeight = declared?.height ?? initial?.declaredHeight ?? 0

  const dirty = !isNew && (
    path !== snap.path
    || profileToken !== snap.profileToken
    || webRtc !== snap.webRtc
    || streamDisabled !== snap.disabled
    || recordable !== snap.recordable
    || selectedProfileId !== snap.selectedProfileId
  )
  const ready = isNew && Boolean(name.trim())

  useEffect(() => {
    onDirtyChange(ready || dirty)
  }, [ready, dirty, onDirtyChange])

  const fetchOnvifProfiles = useCallback(async () => {
    setOnvifLoading(true)
    setOnvifError(null)
    setAvailableOnvifProfiles([])
    try {
      const response = await fetch(`/api/onvif/cameras/${encodeURIComponent(cameraId)}/profiles`)
      if (!response.ok) {
        setOnvifError((await response.text()) || `Error ${response.status}`)
        return
      }
      const profiles = await response.json() as ProfileInfo[]
      setAvailableOnvifProfiles(profiles)
      if (profiles.length === 0) setOnvifError('No profiles found on this camera')
    } catch {
      setOnvifError('Failed to reach the camera')
    } finally {
      setOnvifLoading(false)
    }
  }, [cameraId])

  const fetchResolvedRtspUrl = useCallback(async () => {
    setRtspUrlLoading(true)
    setRtspUrlError(null)
    setResolvedRtspUrl(null)
    try {
      const qs = profileToken ? `?profileToken=${encodeURIComponent(profileToken)}` : ''
      const response = await fetch(`/api/onvif/cameras/${encodeURIComponent(cameraId)}/stream-uri${qs}`)
      if (!response.ok) {
        setRtspUrlError((await response.text()) || `Error ${response.status}`)
        return
      }
      const data = await response.json() as { rtspUrl: string }
      if (data.rtspUrl) setResolvedRtspUrl(data.rtspUrl)
      else setRtspUrlError('Camera did not return a stream URL')
    } catch {
      setRtspUrlError('Failed to reach the camera')
    } finally {
      setRtspUrlLoading(false)
    }
  }, [cameraId, profileToken])

  // The resolved URL is only valid for the profile it was fetched for.
  useEffect(() => {
    setResolvedRtspUrl(null)
    setRtspUrlError(null)
  }, [profileToken])

  useEffect(() => {
    setProfilesLoading(true)
    fetch('/api/recording-profiles')
      .then((response) => response.json() as Promise<RecordingProfileDto[]>)
      .then(setRecordingProfiles)
      .catch(() => {})
      .finally(() => setProfilesLoading(false))
  }, [])

  useEffect(() => {
    void fetchOnvifProfiles()
  }, [fetchOnvifProfiles])

  // The recording profile object for the current selection. Falls back to the stream's already
  // assigned profile while the /api/recording-profiles fetch is still in flight — otherwise a
  // quick save would silently wipe it.
  const recordingProfile = useMemo(() =>
    recordingProfiles.find((profile) => profile.id === selectedProfileId)
      ?? (selectedProfileId && selectedProfileId === initial?.recordingProfile?.id
        ? initial?.recordingProfile
        : undefined),
  [recordingProfiles, selectedProfileId, initial])

  const getDraft = useCallback((): CameraStreamDto | null => buildStreamDraft({
    initial,
    name,
    path,
    profileToken,
    webRtc,
    disabled: streamDisabled,
    recordable,
    declaredWidth,
    declaredHeight,
    recordingProfile,
  }), [
    initial, name, path, profileToken, webRtc, streamDisabled, recordable, declaredWidth,
    declaredHeight, recordingProfile,
  ])

  useImperativeHandle(ref, () => ({
    getDraft,
    isDirty: () => ready || dirty,
  }), [getDraft, ready, dirty])

  const showPreview = !isNew && webRtc

  return (
    <Stack direction="row" spacing={3} alignItems="flex-start">
      <Stack spacing={2} sx={{ flex: 1, minWidth: 0, maxWidth: 480 }}>
        <TextField
          label={t('stream.streamName')}
          value={name}
          onChange={(event) => setName(event.target.value)}
          disabled={!isNew || disabled}
          required
          size="small"
          helperText={t('stream.streamNameHelper')}
        />

        <Stack direction="row" spacing={1} alignItems="flex-start">
          <TextField
            label={t('stream.path')}
            value={path}
            onChange={(event) => setPath(event.target.value)}
            size="small"
            fullWidth
            disabled={Boolean(profileToken) || disabled}
            helperText={profileToken ? t('stream.pathHelperTokenSet') : t('stream.pathHelper')}
          />
          {/* Only for a camera with no device behind it: with an IP the path is an RTSP tail,
              and browsing a disk for one would offer a path that becomes nonsense when the
              camera's IP is prepended to it. */}
          {!profileToken && !camera.onvifConn?.ip && (
            <Tooltip title={t('stream.browsePath')}>
              <span>
                <IconButton
                  size="small"
                  sx={{ mt: 0.5 }}
                  disabled={!camera.serverId || disabled}
                  onClick={() => setBrowsing(true)}
                >
                  <FolderOpenIcon fontSize="small" />
                </IconButton>
              </span>
            </Tooltip>
          )}
        </Stack>

        {/* The camera's own node, not a choice: the file has to be one video_srv can open,
            and it runs where the camera is pinned. Writability is not required either -- this
            folder is only ever read from. */}
        <StoragePathBrowserDialog
          open={browsing}
          onClose={() => setBrowsing(false)}
          onPick={setPath}
          serverId={camera.serverId ?? undefined}
          requireWritable={false}
          includeFiles
          initialPath={folderOf(path)}
          titleKey="stream.browseTitle"
        />

        <Stack spacing={1}>
          <Stack direction="row" spacing={1} alignItems="flex-start">
            <TextField
              label={t('stream.onvifToken')}
              value={profileToken}
              onChange={(event) => setProfileToken(event.target.value)}
              size="small"
              fullWidth
              disabled={disabled}
              helperText={t('stream.onvifTokenHelper')}
            />
            <Button
              size="small"
              variant="outlined"
              onClick={() => void fetchOnvifProfiles()}
              disabled={onvifLoading || disabled}
              sx={{ minWidth: 88, flexShrink: 0, mt: '4px', height: 32 }}
            >
              {onvifLoading ? <CircularProgress size={16} /> : t('common.refresh')}
            </Button>
          </Stack>

          {onvifError && (
            <Typography variant="caption" color="error">{onvifError}</Typography>
          )}

          {availableOnvifProfiles.length > 0 && (
            <Stack direction="row" spacing={0.5} flexWrap="wrap">
              {availableOnvifProfiles.map((profile) => {
                const resolution = profile.width && profile.height
                  ? ` ${profile.width}×${profile.height}`
                  : ''
                const encoding = profile.encoding ? ` ${profile.encoding}` : ''
                const label = profile.name !== profile.token
                  ? `${profile.name}${resolution}${encoding}`
                  : `${profile.token}${resolution}${encoding}`
                return (
                  <Chip
                    key={profile.token}
                    label={label}
                    size="small"
                    variant={profileToken === profile.token ? 'filled' : 'outlined'}
                    color={profileToken === profile.token ? 'primary' : 'default'}
                    onClick={() => {
                      setProfileToken(profile.token)
                      if (isNew && !name) setName(profile.token.toLowerCase())
                    }}
                  />
                )
              })}
            </Stack>
          )}

          <Stack direction="row" spacing={1} alignItems="flex-start">
            <Button
              size="small"
              variant="text"
              onClick={() => void fetchResolvedRtspUrl()}
              disabled={rtspUrlLoading || disabled}
            >
              {rtspUrlLoading ? <CircularProgress size={16} /> : t('stream.showRtspUrl')}
            </Button>
          </Stack>

          {rtspUrlError && (
            <Typography variant="caption" color="error">{rtspUrlError}</Typography>
          )}

          {resolvedRtspUrl && (
            <TextField
              value={resolvedRtspUrl}
              size="small"
              fullWidth
              InputProps={{
                readOnly: true,
                endAdornment: (
                  <InputAdornment position="end">
                    <Tooltip title={rtspUrlCopied ? t('stream.rtspUrlCopied') : t('stream.copyRtspUrl')}>
                      <IconButton
                        size="small"
                        onClick={() => {
                          void copyToClipboard(resolvedRtspUrl).then((ok) => {
                            if (!ok) return
                            setRtspUrlCopied(true)
                            setTimeout(() => setRtspUrlCopied(false), 1500)
                          })
                        }}
                      >
                        <ContentCopyIcon fontSize="small" color={rtspUrlCopied ? 'success' : 'inherit'} />
                      </IconButton>
                    </Tooltip>
                  </InputAdornment>
                ),
              }}
            />
          )}
        </Stack>

        {/* Inert while the stream is not available for recording, but the chosen profile is
            deliberately left as it is: ticking the flag back on resumes recording with what was
            already configured, which is the whole reason the flag gates the effective mode
            instead of clearing the profile. */}
        <TextField
          select
          label={t('stream.recordingProfile')}
          value={selectedProfileId}
          onChange={(event) => setSelectedProfileId(event.target.value)}
          size="small"
          sx={{ maxWidth: 240 }}
          disabled={profilesLoading || !recordable || disabled}
          helperText={recordable ? undefined : t('stream.notRecordableHint')}
        >
          <MenuItem value="">{t('stream.noRecording')}</MenuItem>
          {recordingProfiles.map((profile) => (
            <MenuItem key={profile.id} value={profile.id}>{profile.name}</MenuItem>
          ))}
        </TextField>

        <FormControlLabel
          control={(
            <Switch
              checked={webRtc}
              onChange={(event) => setWebRtc(event.target.checked)}
              disabled={disabled}
            />
          )}
          label={t('stream.webrtcLive')}
        />

        {/* Beside "Live video" on purpose: watching a stream and archiving it are independent
            choices, and putting the two switches together is what says so. */}
        <FormControlLabel
          control={(
            <Switch
              checked={recordable}
              onChange={(event) => setRecordable(event.target.checked)}
              disabled={disabled}
            />
          )}
          label={t('stream.recordable')}
        />

        <FormControlLabel
          control={(
            <Switch
              checked={streamDisabled}
              onChange={(event) => setStreamDisabled(event.target.checked)}
              color="warning"
              disabled={disabled}
            />
          )}
          label={t('stream.disabled')}
        />
      </Stack>

      {/* Right: live preview */}
      {showPreview && initial?.whepUrl && (
        <Box sx={{ width: 280, flexShrink: 0 }}>
          <Typography variant="caption" color="text.secondary" display="block" gutterBottom>
            {t('stream.livePreview')}
          </Typography>
          <CameraStream whepUrl={initial.whepUrl} stunUrl={camera.effectiveWebrtcStunUrl} />
        </Box>
      )}
    </Stack>
  )
}
