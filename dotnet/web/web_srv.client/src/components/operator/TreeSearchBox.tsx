import { useEffect, useState } from 'react'
import {
  Box, CircularProgress, InputAdornment, List, ListItemButton, ListItemText, TextField, Typography,
} from '@mui/material'
import SearchIcon from '@mui/icons-material/Search'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../../store'
import { revealNodePath } from '../../store/objectsSlice'
import { clearSearch, searchByName } from '../../store/searchSlice'
import KindIcon from '../../map/KindIcon'
import { useOperatorContext } from './operatorState'

const SEARCH_DEBOUNCE_MS = 300

/**
 * Search in the tree's own header: results are shown in the same column, and picking one unfolds
 * the path down to the node, selects it and leaves the map to show it. There is no Search tab —
 * the tree never leaves the screen while the operator looks for something.
 */
export default function TreeSearchBox() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const { selectNode, expanded, setExpanded } = useOperatorContext()
  const rows = useAppSelector((s) => s.search.rows)
  const loading = useAppSelector((s) => s.search.loading)
  const mode = useAppSelector((s) => s.search.mode)
  const [text, setText] = useState('')

  useEffect(() => {
    const needle = text.trim()
    if (needle === '') {
      dispatch(clearSearch())
      return
    }

    const timer = window.setTimeout(() => void dispatch(searchByName(needle)), SEARCH_DEBOUNCE_MS)
    return () => window.clearTimeout(timer)
  }, [text, dispatch])

  const pick = async (id: string) => {
    const { ancestors } = await dispatch(revealNodePath(id)).unwrap()
    const next = new Set(expanded)
    for (const ancestor of ancestors) next.add(ancestor.id)
    setExpanded(next)
    selectNode(id)
    setText('')
  }

  const searching = text.trim() !== '' && mode === 'name'

  return (
    <Box sx={{ flexShrink: 0, borderBottom: searching ? 1 : 0, borderColor: 'divider' }}>
      <TextField
        size="small"
        fullWidth
        value={text}
        placeholder={t('operator.tree.search')}
        onChange={(event) => setText(event.target.value)}
        slotProps={{
          input: {
            startAdornment: (
              <InputAdornment position="start"><SearchIcon fontSize="small" /></InputAdornment>
            ),
          },
        }}
        sx={{ px: 1, py: 1 }}
      />

      {searching ? (
        <Box sx={{ maxHeight: 260, overflowY: 'auto' }}>
          {loading && rows.length === 0 ? (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 1 }}><CircularProgress size={16} /></Box>
          ) : rows.length === 0 ? (
            <Typography variant="body2" color="text.secondary" sx={{ px: 1.5, py: 1 }}>
              {t('operator.tree.searchEmpty')}
            </Typography>
          ) : (
            <List dense disablePadding>
              {rows.map((marker) => (
                <ListItemButton key={marker.id} onClick={() => void pick(marker.id)}>
                  <KindIcon kind={marker.nodeKind} />
                  <ListItemText
                    primary={marker.name || marker.id}
                    secondary={t(`maps.node.kind.${marker.nodeKind ?? 'object'}`)}
                    primaryTypographyProps={{ noWrap: true }}
                    secondaryTypographyProps={{ noWrap: true }}
                  />
                </ListItemButton>
              ))}
            </List>
          )}
        </Box>
      ) : null}
    </Box>
  )
}
