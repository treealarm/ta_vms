import { CircularProgress, IconButton, Stack, Tooltip, Typography } from '@mui/material'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import ArrowUpwardIcon from '@mui/icons-material/ArrowUpward'
import PublicIcon from '@mui/icons-material/Public'
import { useTranslation } from 'react-i18next'
import { useOperatorContext } from './operatorState'

/**
 * The header above a tab that works on an area — the selected object and everything under it, or
 * the whole visible system. The alarm queue and the control list both are such tabs, so their
 * areas are named and navigated the same way: a level up, back to the previous selection, and the
 * whole system. What only one tab has — "go to alarm" — is passed as a child.
 */
export default function OperatorAreaHeader({
  tab, wholeSystem, busy, children,
}: {
  /** The tab's own name, shown before the area: "Alarms · plan1". */
  tab: string
  wholeSystem: boolean
  busy?: boolean
  children?: React.ReactNode
}) {
  const { t } = useTranslation()
  const { nodeId, marker, previousNodeId, selectNode, selectPrevious, setScope } =
    useOperatorContext()
  const area = wholeSystem ? t('operator.area.wholeSystem') : (marker?.name ?? nodeId ?? '')
  const title = t('operator.area.scopeTitle', { tab, area })

  return (
    <Stack direction="row" spacing={0.5} alignItems="center" sx={{ mb: 1 }}>
      <Typography
        variant="subtitle2"
        fontWeight={600}
        noWrap
        sx={{ flex: 1, minWidth: 0 }}
        title={title}
      >
        {title}
      </Typography>
      <NavButton
        label={t('operator.area.up')}
        disabled={!nodeId || !marker?.parentId}
        onClick={() => selectNode(marker?.parentId ?? null)}
      >
        <ArrowUpwardIcon fontSize="small" />
      </NavButton>
      <NavButton
        label={t('operator.area.back')}
        disabled={!previousNodeId}
        onClick={selectPrevious}
      >
        <ArrowBackIcon fontSize="small" />
      </NavButton>
      <NavButton
        label={t('operator.area.wholeSystem')}
        disabled={wholeSystem}
        onClick={() => setScope('all')}
      >
        <PublicIcon fontSize="small" />
      </NavButton>
      {children}
      {busy ? <CircularProgress size={16} /> : null}
    </Stack>
  )
}

/** One step of the area's own navigation: an icon with a tooltip that also names it. */
export function NavButton({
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
