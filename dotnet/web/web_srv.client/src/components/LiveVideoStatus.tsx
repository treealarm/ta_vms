import { alpha, Box, CircularProgress, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import BlockOutlinedIcon from '@mui/icons-material/BlockOutlined'
import CloudOffOutlinedIcon from '@mui/icons-material/CloudOffOutlined'
import ErrorOutlineIcon from '@mui/icons-material/ErrorOutline'
import VideocamOffOutlinedIcon from '@mui/icons-material/VideocamOffOutlined'

/** What the live video area is doing when there is no picture to show yet. */
export type LiveVideoStatus =
  | 'cameraDisabled'
  | 'streamDisabled'
  | 'noStream'
  | 'connecting'
  | 'streamStarting'
  | 'noSignal'
  | 'connectionError'
  | 'serverUnavailable'
  | 'noServer'
  | 'forbidden'
  | 'streaming'

type Props = {
  status: Exclude<LiveVideoStatus, 'streaming'>
}

const W = '#fff'

function statusIcon(status: Props['status']) {
  switch (status) {
    case 'cameraDisabled':
    case 'streamDisabled':
    case 'noStream':
    case 'noSignal':
      return <VideocamOffOutlinedIcon sx={{ fontSize: '1.15rem', color: alpha(W, 0.7) }} />
    case 'serverUnavailable':
    case 'noServer':
      return <CloudOffOutlinedIcon sx={{ fontSize: '1.15rem', color: alpha(W, 0.7) }} />
    case 'forbidden':
      return <BlockOutlinedIcon sx={{ fontSize: '1.15rem', color: alpha(W, 0.7) }} />
    case 'connectionError':
      return <ErrorOutlineIcon sx={{ fontSize: '1.15rem', color: alpha(W, 0.8) }} />
    default:
      return null
  }
}

/** Centered status card for a live tile that has no picture — why there is none, and what happens next. */
export default function LiveVideoStatusOverlay({ status }: Props) {
  const { t } = useTranslation()
  const busy = status === 'connecting' || status === 'streamStarting'
  const hint = t(`cameraCard.liveStatus.${status}Hint`, { defaultValue: '' })

  return (
    <Box
      role="status"
      sx={{
        position: 'absolute',
        inset: 0,
        zIndex: 1,
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'rgba(0,0,0,0.68)',
        px: 1.5,
        textAlign: 'center',
        pointerEvents: 'none',
      }}
    >
      <Stack alignItems="center" spacing={0.6} sx={{ maxWidth: 320 }}>
        {busy ? (
          <CircularProgress size={20} sx={{ color: alpha(W, 0.7) }} />
        ) : (
          statusIcon(status)
        )}
        <Typography
          sx={{
            fontSize: '0.78rem',
            fontWeight: 600,
            lineHeight: 1.25,
            color: alpha(W, 0.92),
          }}
        >
          {t(`cameraCard.liveStatus.${status}`)}
        </Typography>
        {hint && (
          <Typography sx={{ fontSize: '0.65rem', lineHeight: 1.35, color: alpha(W, 0.65) }}>
            {hint}
          </Typography>
        )}
      </Stack>
    </Box>
  )
}
