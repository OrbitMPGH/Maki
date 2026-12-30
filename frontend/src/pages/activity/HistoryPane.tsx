import type { RefObject } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { t as now, plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { queueErrorMessage, queueItemLabel } from '../../api/queue'
import type { QueueHistoryEntryDto, QueueItemDto } from '../../api/types'
import { DetailPane, type PaneAction, type PaneFact } from '../../components/ui/DetailPane'
import { formatDateTime, formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { IconArrowBackUp, IconBook } from '../../lib/icons'
import type { ListPane } from '../../lib/useListKeys'
import { useSourceLabel } from '../../sourceLabels'
import { byChapter, historyRunRange, historyRunStatus, revertOf, sourceCounts } from './historyRuns'
import { snapshotLabel, upgradeRejectionText, upgradeTransitionLabel } from './shared'
import type { RevertUpgrades } from './useRevertUpgrades'

/** What happened, in one sentence. Rows in a run share a status. */
function whatHappened(items: QueueItemDto[], renderLabel: ReturnType<typeof useLabel>): string {
  const [item] = items
  if (items.length > 1) {
    const { text } = historyRunStatus(items)
    return now`${text}.`
  }
  if (item.status === 'Cancelled') return now`Cancelled, so nothing was added.`
  const rejected = upgradeRejectionText(renderLabel, item.upgrade)
  if (rejected) return now`${rejected}. The old file stayed.`
  if (item.status !== 'Completed') return queueErrorMessage(item, renderLabel) ?? now`It did not finish.`
  if (item.upgrade?.reverted) return now`This replaced the old file, and was put back since.`
  if (item.upgrade?.outcome === 'applied') return now`This replaced the old file.`
  return now`Downloaded and added to your library.`
}

/** A finished download, or a run of them, beside the history. */
export function HistoryPane({
  ref,
  entry,
  opened,
  itemKey,
  onClose,
  returnFocus,
  revert,
  foot,
}: {
  ref: RefObject<ListPane | null>
  entry: QueueHistoryEntryDto | null
  opened: boolean
  itemKey: number | null
  onClose: () => void
  returnFocus: () => void
  revert: RevertUpgrades
  foot: { at?: number; total: number; onStep: (by: 1 | -1) => void }
}) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()

  const parts = () => {
    if (!entry) return {}
    const items = byChapter(entry.items)
    const [item] = items
    const run = items.length > 1
    const count = items.length
    const readable = items.find((q) => q.status === 'Completed' && q.chapterId)
    const read: PaneAction | undefined = readable && {
      label: t({ context: 'open to read', message: 'Read' }),
      icon: IconBook,
      onRun: () => void navigate(`/read/${readable.chapterId}`),
      chapterId: readable.chapterId ?? undefined,
    }
    const target = run ? null : revertOf(item)
    const undo: PaneAction | undefined =
      target?.state === 'open'
        ? {
            label: t`Revert this upgrade`,
            icon: IconArrowBackUp,
            careful: true,
            loading: target.group ? revert.revertingGroup === target.group : revert.revertingRow === target.row,
            reason: revert.revertBusy ? t`Another upgrade is being put back` : undefined,
            onRun: () => (target.group ? revert.revertGroupRow(target.group) : revert.revertUpgradeRow(target.row!)),
          }
        : undefined

    const { upgrade } = item
    const after = upgrade?.after ?? upgrade?.predicted
    const facts: PaneFact[] = [
      {
        label: t`Source`,
        value: sourceCounts(items)
          .map(([source, n]) => {
            const name = sourceLabel(source)
            return run ? plural(n, { one: `${name}, # chapter`, other: `${name}, # chapters` }) : name
          })
          .map((line) => <div key={line}>{line}</div>),
      },
    ]
    // A release counts in percent, so it has no pages to name.
    const pages = items.reduce((sum, q) => sum + (q.releaseTitle === null ? q.pagesTotal : 0), 0)
    if (pages > 0) facts.push({ label: t`Pages`, value: formatNumber(pages) })
    if (!run && upgrade?.before) facts.push({ label: t`Before`, value: snapshotLabel(renderLabel, sourceLabel, upgrade.before) })
    if (!run && after) facts.push({ label: t`After`, value: snapshotLabel(renderLabel, sourceLabel, after) })
    if (target?.state === 'gone') facts.push({ label: t`Undo`, value: t`Old copy gone` })
    facts.push({ label: t`Queued`, value: formatDateTime(items.map((q) => q.queuedAt).sort()[0]) })
    const finished = entry.items[0].completedAt
    if (finished) facts.push({ label: t`Finished`, value: formatDateTime(finished) })

    return {
      head: {
        cover: item.seriesCoverUrl,
        title: item.seriesTitle,
        line: run ? now`${historyRunRange(items)}, ${plural(count, { one: '# chapter', other: '# chapters' })}` : queueItemLabel(item),
        to: `/series/${item.seriesId}`,
      },
      lead: { title: whatHappened(items, renderLabel), action: read ?? undo, second: read ? undo : undefined },
      facts,
      children: run ? <RunChapters items={items} /> : undefined,
    }
  }

  return (
    <DetailPane
      ref={ref}
      opened={opened && entry !== null}
      itemKey={itemKey}
      label={t`Download details`}
      onClose={onClose}
      returnFocus={returnFocus}
      foot={{ ...foot, previous: t`Previous download`, next: t`Next download` }}
      {...parts()}
    />
  )
}

/** The chapters of a run, each with the source it came from. */
function RunChapters({ items }: { items: QueueItemDto[] }) {
  const sourceLabel = useSourceLabel()
  const renderLabel = useLabel()
  return (
    <>
      <h3 className="history-pane-title">
        <Trans>Chapters</Trans>
      </h3>
      <ul className="history-pane-chapters" role="list">
        {items.map((q) => {
          const label = queueItemLabel(q)
          const change = q.upgrade
            ? (upgradeRejectionText(renderLabel, q.upgrade) ?? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade))
            : null
          return (
            <li key={q.id}>
              {q.status === 'Completed' && q.chapterId ? <Link to={`/read/${q.chapterId}`}>{label}</Link> : <span>{label}</span>}
              <span className="history-pane-source">{change ?? sourceLabel(q.sourceName)}</span>
            </li>
          )
        })}
      </ul>
    </>
  )
}
