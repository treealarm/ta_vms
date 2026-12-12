import { useState } from 'react'
import { Box, Button, IconButton, List, ListItemButton, ListItemText, TextField, Tooltip, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'

export type MapObjectItem = {
  key: string
  primary: string
  secondary?: React.ReactNode
  /** The kind's icon, drawn before the name; a dot alone says only how it is doing. */
  icon?: React.ReactNode
  /** Status colour, drawn as a dot before the name. */
  dot?: string
  selected?: boolean
  onClick: () => void
  /** Shown but not actionable: a part the reader can see and not place yet. */
  disabled?: boolean
  /** Indents the row under the device it belongs to. */
  indent?: boolean
  /** A second action at the end of the row -- accepting an alarm, say -- without selecting it.
   * With a label it is a named button; without one, an icon the tooltip explains. */
  action?: {
    title: string
    icon: React.ReactNode
    label?: string
    onClick: () => void
    disabled?: boolean
  }
}

export type MapObjectSection = {
  title: string
  /** What the section is for, under its title. */
  hint?: string
  /** Shown instead of the items when there are none at all (not when the filter hides them). */
  empty?: string
  /** One action for the whole section, in its header — "accept every alarm of this zone". */
  action?: { title: string; label: string; onClick: () => void; disabled?: boolean }
  items: MapObjectItem[]
}

/**
 * What is on a map, as a list beside it: finding a camera by name beats panning around for it.
 * One filter over every section, since the reader is looking for a name, not a kind.
 */
export default function MapObjectList({ sections, searchable = true }: {
  sections: MapObjectSection[]
  /** A list with its own server-side search (the placement palette) does not need a second one. */
  searchable?: boolean
}) {
  const { t } = useTranslation()
  const [filter, setFilter] = useState('')
  const needle = filter.trim().toLocaleLowerCase()
  const total = sections.reduce((n, s) => n + s.items.length, 0)

  return (
    <Box>
      {searchable && total > 5 && (
        <TextField
          size="small"
          fullWidth
          placeholder={t('maps.findOnMap')}
          value={filter}
          onChange={(e) => setFilter(e.target.value)}
          sx={{ px: 1.5, pt: 1.5 }}
        />
      )}
      {sections.map((section) => {
        const shown = needle ? section.items.filter((i) => i.primary.toLocaleLowerCase().includes(needle)) : section.items
        if (needle && shown.length === 0) return null
        return (
          <Box key={section.title}>
            <Box sx={{ display: 'flex', alignItems: 'center', px: 1.5, pt: 1.5, gap: 1 }}>
              <Typography variant="subtitle2" sx={{ flex: 1 }}>{section.title}</Typography>
              {section.action && (
                <Tooltip title={section.action.title}>
                  <Button size="small" disabled={section.action.disabled} onClick={section.action.onClick}>
                    {section.action.label}
                  </Button>
                </Tooltip>
              )}
            </Box>
            {section.hint && (
              <Typography variant="caption" color="text.secondary" sx={{ px: 1.5, display: 'block' }}>{section.hint}</Typography>
            )}
            {section.items.length === 0 && section.empty ? (
              <Typography variant="body2" color="text.disabled" sx={{ px: 1.5, py: 1 }}>{section.empty}</Typography>
            ) : (
              <List dense>
                {shown.map((item) => (
                  <ListItemButton
                    key={item.key}
                    selected={item.selected}
                    disabled={item.disabled}
                    onClick={item.onClick}
                    sx={item.indent ? { pl: 4 } : undefined}
                  >
                    {item.icon && <Box sx={{ mr: 1, display: 'flex', flexShrink: 0 }}>{item.icon}</Box>}
                    {item.dot && (
                      <Box sx={{ width: 10, height: 10, borderRadius: '50%', bgcolor: item.dot, mr: 1, flexShrink: 0 }} />
                    )}
                    <ListItemText
                      primary={item.primary}
                      primaryTypographyProps={{ noWrap: true }}
                      secondary={item.secondary}
                      secondaryTypographyProps={{ component: 'div' }}
                    />
                    {item.action && (
                      // A disabled button swallows pointer events, so the tooltip that explains
                      // the refusal hangs on the wrapper.
                      <Tooltip title={item.action.title}>
                        <span>
                          {item.action.label ? (
                            <Button
                              size="small"
                              startIcon={item.action.icon}
                              disabled={item.action.disabled}
                              sx={{ ml: 0.5, flexShrink: 0 }}
                              onClick={(event) => {
                                event.stopPropagation()
                                item.action?.onClick()
                              }}
                            >
                              {item.action.label}
                            </Button>
                          ) : (
                            <IconButton
                              size="small"
                              edge="end"
                              disabled={item.action.disabled}
                              sx={{ ml: 0.5 }}
                              onClick={(event) => {
                                event.stopPropagation()
                                item.action?.onClick()
                              }}
                            >
                              {item.action.icon}
                            </IconButton>
                          )}
                        </span>
                      </Tooltip>
                    )}
                  </ListItemButton>
                ))}
              </List>
            )}
          </Box>
        )
      })}
    </Box>
  )
}
