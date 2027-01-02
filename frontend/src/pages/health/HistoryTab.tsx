import { Stack, Text } from '@mantine/core'
import { useMemo } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import {
  IconAlertOctagon,
  IconAlertTriangle,
  IconCircleCheck,
  IconClockPlay,
  IconEye,
  IconFileImport,
  IconLink,
  IconRefresh,
  IconScan,
  IconStethoscope,
  IconTrash,
  type Icon,
} from '../../lib/icons'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListState, type ListQuery } from '../../components/ui/ListState'
import { Panel } from '../../components/ui/Panel'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { formatDateTime, formatTime, formatWeekdayDate } from '../../format'
import { useLabel } from '../../i18n-context'
import { STATUS_LABEL, tone } from './shared'
import { ListPager } from './parts'

/** What changed, newest first. */
export function HistoryTab({ history, page, setPage }: {
  history: ListQuery & { data: { items: HistoryEntry[]; total: number } | undefined; isPlaceholderData: boolean }
  page: number
  setPage: (page: number) => void
}) {
  const { t } = useLingui()
  return (
    <Stack>
      <ListState
        query={history}
        count={history.data?.items.length}
        skeleton={<TableSkeleton columns={2} />}
        errorTitle={t`Couldn't load the history`}
        empty={<EmptyState compact framed mood="asleep" title={t`Nothing in the history yet`} />}
      >
        {history.data && (
          <div
            className="filter-results"
            data-stale={history.isPlaceholderData || undefined}
            aria-busy={history.isPlaceholderData || undefined}
          >
            <HistoryTimeline entries={history.data.items} />
          </div>
        )}
      </ListState>
      <ListPager page={page} onChange={setPage} total={history.data?.total} />
    </Stack>
  )
}

/** What a history entry records, as HealthScanService/HealthOperationService/HealthMonitor tag it. */
const HISTORY_KIND_LABEL: Record<string, MessageDescriptor> = {
  scan: msg`Scan`,
  repair: msg`Repair`,
  delete: msg`Delete`,
  job: msg`Job`,
  transition: msg`Status change`,
  review: msg`Review`,
  import: msg`Import`,
  relink: msg`Relink`,
  record: msg`Record`,
}

const HISTORY_KIND_ICON: Record<string, Icon> = {
  scan: IconScan,
  repair: IconRefresh,
  delete: IconTrash,
  job: IconClockPlay,
  transition: IconStethoscope,
  review: IconEye,
  import: IconFileImport,
  relink: IconLink,
  record: IconRefresh,
}

/** Keyed by tone, so every status that reads as fixed, a warning or broken shares a shape. */
const TRANSITION_ICON: Record<string, Icon> = {
  ok: IconCircleCheck,
  warn: IconAlertTriangle,
  danger: IconAlertOctagon,
}

const TODAY = msg`Today`

const YESTERDAY = msg`Yesterday`

export interface HistoryEntry {
  id: number
  createdAt: string
  kind: string
  message: string
  status?: string | null
  /** The status a status change left. Unknown for a check's first change. */
  from?: string | null
}

/** The audit trail as a timeline, one block per day, newest first as the server pages it. */
function HistoryTimeline({ entries }: { entries: HistoryEntry[] }) {
  const { i18n } = useLingui()
  const renderLabel = useLabel()
  const days = useMemo(() => {
    const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
    const today = startOfDay(new Date())
    const groups: { key: number; label: string; entries: HistoryEntry[] }[] = []
    for (const entry of entries) {
      const key = startOfDay(new Date(entry.createdAt))
      let group = groups.at(-1)
      if (group?.key !== key) {
        const ago = Math.round((today - key) / 86_400_000)
        const label = ago === 0 ? i18n._(TODAY) : ago === 1 ? i18n._(YESTERDAY) : formatWeekdayDate(entry.createdAt)
        group = { key, label, entries: [] }
        groups.push(group)
      }
      group.entries.push(entry)
    }
    return groups
  }, [entries, i18n])

  return (
    <Panel p={0} className="health-history">
      {days.map((day) => (
        <section key={day.key} className="health-history-day">
          <h3 className="health-history-date">{day.label}</h3>
          <ol className="health-history-rows">
            {day.entries.map((entry) => {
              const change = entry.kind === 'transition' && entry.status ? entry.status : null
              // A status change shows where it ended by shape as well as colour, so a fix and a
              // breakage never differ by hue alone.
              const KindIcon = change
                ? (TRANSITION_ICON[tone(change)] ?? IconStethoscope)
                : (HISTORY_KIND_ICON[entry.kind] ?? IconStethoscope)
              // A clean scan is routine; colour only what changed state or came back partial.
              const routine = !entry.status || (entry.kind === 'scan' && entry.status === 'completed')
              const entryTone = routine ? 'neutral' : tone(entry.status!)
              const previous = entry.from ? renderLabel(STATUS_LABEL[entry.from] ?? entry.from) : null
              return (
                <li key={entry.id} className="health-history-row" data-tone={entryTone}>
                  <span className="health-history-icon" aria-hidden>
                    <KindIcon size={16} />
                  </span>
                  <div className="health-history-body">
                    <Text size="sm" className="health-history-message">
                      {entry.message}
                    </Text>
                    <Text size="xs" c="var(--ink-3)" className="health-history-meta">
                      <span>{renderLabel(HISTORY_KIND_LABEL[entry.kind] ?? entry.kind)}</span>
                      {change && (
                        <>
                          <span className="health-history-status">{renderLabel(STATUS_LABEL[change] ?? change)}</span>
                          {previous && (
                            <span>
                              <Trans>from {previous}</Trans>
                            </span>
                          )}
                        </>
                      )}
                    </Text>
                  </div>
                  <time dateTime={entry.createdAt} title={formatDateTime(entry.createdAt)} className="health-history-time">
                    {formatTime(entry.createdAt)}
                  </time>
                </li>
              )
            })}
          </ol>
        </section>
      ))}
    </Panel>
  )
}
