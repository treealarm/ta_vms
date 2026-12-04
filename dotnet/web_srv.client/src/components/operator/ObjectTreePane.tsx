import { Box, IconButton, Tooltip } from '@mui/material'
import ChevronLeftIcon from '@mui/icons-material/ChevronLeft'
import ChevronRightIcon from '@mui/icons-material/ChevronRight'
import { useTranslation } from 'react-i18next'
import ObjectTree from '../objects/ObjectTree'
import { useOperatorContext } from './operatorState'
import TreeSearchBox from './TreeSearchBox'

/**
 * The permanent object column of the Objects workplace: search, then the tree. Collapsing it
 * leaves the workplace wider; the selection and the open rows are kept, so unfolding it again
 * shows the same place.
 */
export default function ObjectTreePane() {
  const { t } = useTranslation()
  const { nodeId, selectMarker, checkedIds, setChecked, expanded, setExpanded, reveal,
    treeCollapsed, setTreeCollapsed } = useOperatorContext()

  return (
    <Box
      sx={{
        width: treeCollapsed ? 36 : 270,
        flexShrink: 0,
        borderRight: 1,
        borderColor: 'divider',
        display: 'flex',
        flexDirection: 'column',
        minHeight: 0,
        transition: 'width 120ms ease',
      }}
    >
      <Box sx={{ display: 'flex', justifyContent: treeCollapsed ? 'center' : 'flex-end', pt: 0.5, pr: 0.5 }}>
        <Tooltip title={t(treeCollapsed ? 'operator.tree.expand' : 'operator.tree.collapse')}>
          <IconButton
            size="small"
            aria-label={t(treeCollapsed ? 'operator.tree.expand' : 'operator.tree.collapse')}
            onClick={() => setTreeCollapsed(!treeCollapsed)}
          >
            {treeCollapsed ? <ChevronRightIcon fontSize="small" /> : <ChevronLeftIcon fontSize="small" />}
          </IconButton>
        </Tooltip>
      </Box>

      {!treeCollapsed ? (
        <>
          <TreeSearchBox />
          <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
            <ObjectTree
              selectedId={nodeId}
              onSelect={selectMarker}
              checkedIds={checkedIds}
              onCheckedChange={setChecked}
              expanded={expanded}
              onExpandedChange={setExpanded}
              reveal={reveal}
            />
          </Box>
        </>
      ) : null}
    </Box>
  )
}
