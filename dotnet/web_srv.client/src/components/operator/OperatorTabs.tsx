import { Tab, Tabs } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useOperatorContext } from './operatorState'
import { tabsForNode } from './tabRegistry'

/**
 * The horizontal strip: one tab per way of working with the selected node, in the order the
 * registry gives. Switching a tab keeps the node, the tree and the map as they were.
 */
export default function OperatorTabs() {
  const { t } = useTranslation()
  const { marker, capabilities, tab, setTab } = useOperatorContext()
  const tabs = tabsForNode(marker?.nodeKind, capabilities)
  const index = Math.max(0, tabs.findIndex((candidate) => candidate.key === tab))

  return (
    <Tabs
      value={index}
      onChange={(_, value: number) => {
        const next = tabs[value]
        if (next) setTab(next.key)
      }}
      variant="scrollable"
      scrollButtons="auto"
      sx={{ minHeight: 40, borderBottom: 1, borderColor: 'divider', flexShrink: 0 }}
    >
      {tabs.map((candidate) => (
        <Tab key={candidate.key} label={t(candidate.labelKey)} sx={{ minHeight: 40, py: 0.5 }} />
      ))}
    </Tabs>
  )
}
