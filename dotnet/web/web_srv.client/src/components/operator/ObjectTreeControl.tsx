import { Box, IconButton, Tooltip, Typography } from '@mui/material'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { useTranslation } from 'react-i18next'
import ObjectTree from '../objects/ObjectTree'
import { useOperatorContext } from './operatorState'
import TreeSearchBox from './TreeSearchBox'

/**
 * The object tree, a control of the navigation panel rather than a column of the workplace: it
 * sits under the functional navigation, with its own title and search, and scrolls by itself.
 * Collapsing it leaves the navigation the whole panel; the selection and the open rows are kept,
 * so unfolding it again shows the same place.
 */
export default function ObjectTreeControl() {
  const { t } = useTranslation()
  const { nodeId, tab, selectMarker, selectNode, checkedIds, setChecked, expanded, setExpanded,
    reveal, treeCollapsed, setTreeCollapsed } = useOperatorContext()

  return (
    <Box
      sx={{
        flex: treeCollapsed ? '0 0 auto' : '1 1 auto',
        minHeight: 0,
        display: 'flex',
        flexDirection: 'column',
        borderTop: 1,
        borderColor: 'divider',
      }}
    >
      <Box
        sx={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          pl: 1.5,
          pr: 0.5,
          py: 0.25,
          flexShrink: 0,
        }}
      >
        <Typography
          variant="caption"
          noWrap
          sx={{
            fontWeight: 700,
            fontSize: '0.65rem',
            letterSpacing: 0.6,
            textTransform: 'uppercase',
            color: 'text.secondary',
          }}
        >
          {t('nav.objects')}
        </Typography>

        <Tooltip title={t(treeCollapsed ? 'operator.tree.expand' : 'operator.tree.collapse')}>
          <IconButton
            size="small"
            aria-label={t(treeCollapsed ? 'operator.tree.expand' : 'operator.tree.collapse')}
            onClick={() => setTreeCollapsed(!treeCollapsed)}
          >
            {treeCollapsed
              ? <ExpandMoreIcon sx={{ fontSize: 18 }} />
              : <ExpandLessIcon sx={{ fontSize: 18 }} />}
          </IconButton>
        </Tooltip>
      </Box>

      {/* Folded, the tree keeps its search text and scroll: the panel changes its height, not
          the operator's place in it. */}
      <Box
        sx={{
          display: treeCollapsed ? 'none' : 'flex',
          flexDirection: 'column',
          flex: 1,
          minHeight: 0,
        }}
      >
        <TreeSearchBox />
        <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
          <ObjectTree
            selectedId={nodeId}
            onSelect={(picked) => (picked ? selectMarker(picked) : selectNode(null))}
            checkedIds={checkedIds}
            onCheckedChange={setChecked}
            // Checking adds a row to the States table; the other tabs do not read the set.
            showCheckboxes={tab === 'states'}
            expanded={expanded}
            onExpandedChange={setExpanded}
            reveal={reveal}
          />
        </Box>
      </Box>
    </Box>
  )
}
