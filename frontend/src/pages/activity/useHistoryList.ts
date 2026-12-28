import { useEffect, useMemo, useState } from 'react'
import { useDebouncedValue } from '@mantine/hooks'
import { useGroupedQueueHistory, useQueueHistory } from '../../api/hooks'
import type { QueueHistoryStatusFilter } from '../../api/types'
import { readStored, writeStored } from '../../components/ui/viewPrefs'
import type { ActivityTab } from './shared'

export const HISTORY_PAGE_SIZE = 25

const HISTORY_GROUP_KEY = 'maki.activity.historyGrouped'

const HISTORY_GROUP_VALUES = ['on', 'off'] as const

/** The history's filters and page. The page calls it, so all of it stays while another tab is open. */
export function useHistoryList(tab: ActivityTab) {
  const [historyPage, setHistoryPage] = useState(1)
  const [historyStatus, setHistoryStatus] = useState<QueueHistoryStatusFilter>('all')
  const [historySearch, setHistorySearch] = useState('')
  const [debouncedHistorySearch] = useDebouncedValue(historySearch, 300)
  const [groupHistory, setGroupHistory] = useState(
    () => readStored(HISTORY_GROUP_KEY, HISTORY_GROUP_VALUES, 'on') === 'on',
  )
  const changeGroupHistory = (on: boolean) => {
    setGroupHistory(on)
    setHistoryPage(1)
    writeStored(HISTORY_GROUP_KEY, on ? 'on' : 'off')
  }
  // The other tabs neither fetch nor poll it.
  const active = tab === 'history'
  const groupedHistoryQuery = useGroupedQueueHistory(
    historyPage,
    HISTORY_PAGE_SIZE,
    historyStatus,
    debouncedHistorySearch,
    groupHistory && active,
  )
  const flatHistoryQuery = useQueueHistory(
    historyPage,
    HISTORY_PAGE_SIZE,
    historyStatus,
    debouncedHistorySearch,
    !groupHistory && active,
  )
  const historyQuery = groupHistory ? groupedHistoryQuery : flatHistoryQuery
  const history = useMemo(() => {
    if (groupHistory) {
      const data = groupedHistoryQuery.data
      return data && { entries: data.entries, total: data.total, itemTotal: data.itemTotal }
    }
    const data = flatHistoryQuery.data
    return data && { entries: data.items.map((item) => ({ items: [item] })), total: data.total, itemTotal: data.total }
  }, [groupHistory, groupedHistoryQuery.data, flatHistoryQuery.data])
  const historyPageCount = history ? Math.ceil(history.total / HISTORY_PAGE_SIZE) : 0
  const historyFiltered = historyStatus !== 'all' || debouncedHistorySearch.trim() !== ''
  const [expandedRuns, setExpandedRuns] = useState<Set<number>>(new Set())
  const toggleRun = (key: number) =>
    setExpandedRuns((prev) => {
      const next = new Set(prev)
      if (!next.delete(key)) next.add(key)
      return next
    })

  useEffect(() => {
    if (historyPageCount > 0 && historyPage > historyPageCount) setHistoryPage(historyPageCount)
  }, [historyPageCount, historyPage])

  return {
    historyPage,
    setHistoryPage,
    historyStatus,
    setHistoryStatus,
    historySearch,
    setHistorySearch,
    debouncedHistorySearch,
    groupHistory,
    changeGroupHistory,
    historyQuery,
    history,
    historyPageCount,
    historyFiltered,
    expandedRuns,
    toggleRun,
  }
}

export type HistoryListState = ReturnType<typeof useHistoryList>
