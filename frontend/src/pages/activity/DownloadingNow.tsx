import { useMemo, useRef } from 'react'
import { Badge } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { queueCoversText, queueEtaSpan, queueItemLabel, queueOriginOrUnknown, queueProgressText, queueRunText } from '../../api/queue'
import type { QueueSeriesDto } from '../../api/queueSeries'
import type { QueueItemDto } from '../../api/types'
import { Menu } from '../../components/ui/Menu'
import { MetaList } from '../../components/ui/MetaList'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { Panel } from '../../components/ui/Panel'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { Reflow } from '../../components/ui/Reflow'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { StatusDot } from '../../components/ui/StatusDot'
import { isQueueActive, queueStatusVisual, statusToken } from '../../components/ui/status'
import { Thumb } from '../../components/ui/Thumb'
import { useLabel } from '../../i18n-context'
import { IconDownload, IconX } from '../../lib/icons'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useSourceLabel } from '../../sourceLabels'
import { upgradeTransitionLabel } from './shared'
import type { QueueActionsOnRows } from './useQueueTab'

/** A card for each download that runs. One series' next chapter takes the card of the one before it. */
export function DownloadingNow({
  items,
  count,
  series,
  canManage,
  actions,
}: {
  items: QueueItemDto[]
  count: number
  series: QueueSeriesDto[]
  canManage: boolean
  actions: QueueActionsOnRows
}) {
  const { t } = useLingui()
  const gridRef = useRef<HTMLDivElement>(null)
  const cards = useMemo(() => {
    const seen = new Map<number, number>()
    const waiting = new Map(series.filter((s) => s.running && s.waiting > 0).map((s) => [s.seriesId, s]))
    const last = new Map(items.map((item) => [item.seriesId, item.id]))
    return items.map((item) => {
      const nth = seen.get(item.seriesId) ?? 0
      seen.set(item.seriesId, nth + 1)
      return {
        item,
        key: `queue-now:${item.seriesId}-${nth}`,
        // Two chapters of one series say once what comes after them.
        then: last.get(item.seriesId) === item.id ? waiting.get(item.seriesId) : undefined,
      }
    })
  }, [items, series])
  return (
    <section>
      <SectionHeader icon={IconDownload} title={t`Downloading now`} count={count} />
      <div ref={gridRef} className="queue-cards" role="list">
        <Reflow within={gridRef} kind="card" order={cards.map((card) => card.key).join(' ')}>
          {cards.map(({ item, key, then }) => (
            <DownloadCard key={key} reflow={key} item={item} then={then} canManage={canManage} actions={actions} />
          ))}
        </Reflow>
      </div>
    </section>
  )
}

function DownloadCard({
  item: q,
  reflow,
  then,
  canManage,
  actions,
}: {
  item: QueueItemDto
  reflow: string
  /** What the series still has waiting. */
  then: QueueSeriesDto | undefined
  canManage: boolean
  actions: QueueActionsOnRows
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const phone = usePhoneWidth()
  const visual = queueStatusVisual(q.status)
  const label = queueItemLabel(q)
  const itemName = `${q.seriesTitle} ${label}`
  const upgrades = q.upgrade !== null && queueOriginOrUnknown(q.origin) === 'upgrade'
  const change = q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null
  const { pagesDone } = q
  // A release counts in percent, because its size is not in pages.
  const progress =
    q.pagesTotal > 0
      ? q.releaseTitle === null
        ? plural(q.pagesTotal, { one: `${pagesDone} of # page`, other: `${pagesDone} of # pages` })
        : queueProgressText(q)
      : null
  const thenText = (rest: QueueSeriesDto) => {
    // Many gaps would take the card's width, and the row under Up next names them.
    const what =
      rest.volumes.length === 0 && rest.ranges.length + rest.moreRanges > 2
        ? plural(rest.chapters, { one: '# chapter', other: '# chapters' })
        : queueRunText(rest)
    if (!rest.seconds) return t`Then ${what}`
    const span = queueEtaSpan(rest.seconds)
    return t`Then ${what}, done in about ${span}`
  }
  return (
    <Panel p="md" role="listitem" className="queue-card" data-reflow={reflow}>
      <Thumb src={q.seriesCoverUrl} width={76} aria-hidden data-series-cover={q.seriesId} />
      <div className="queue-card-text">
        <div className="queue-card-head">
          <Link to={`/series/${q.seriesId}`} className="series-title queue-card-title">
            {q.seriesTitle}
          </Link>
          {canManage && (
            <Menu position="bottom-end" withinPortal sheetTitle={itemName}>
              <Menu.Target>
                <OverflowButton size={phone ? 44 : 'md'} data-reflow-focus aria-label={t`More actions for ${itemName}`} />
              </Menu.Target>
              <Menu.Dropdown>
                <Menu.Item color="var(--danger)" leftSection={<IconX size={16} />} onClick={() => actions.remove(q)}>
                  {t`Remove`}
                </Menu.Item>
              </Menu.Dropdown>
            </Menu>
          )}
        </div>
        <div className="queue-card-facts">
          <MetaList inline items={[label, sourceLabel(q.sourceName), queueCoversText(q)]} />
          {(upgrades || q.upgrade?.force) && (
            <Badge size="sm" variant="light" color="var(--info)" data-tip={change ?? undefined}>
              {upgrades ? <Trans>Upgrade</Trans> : <Trans>Replace</Trans>}
            </Badge>
          )}
        </div>
        <div className="queue-card-bar">
          <ProgressBar
            kind="working"
            value={progress === null ? null : q.pagesDone}
            max={q.pagesTotal}
            moving={q.status === 'Downloading'}
            size={8}
          />
          {progress && <span className="queue-card-pages tnum">{progress}</span>}
        </div>
        <div className="queue-card-then">
          {q.status !== 'Downloading' && (
            <StatusDot tone={statusToken(visual.color)} live={isQueueActive(q.status)}>
              {renderLabel(visual.label)}
            </StatusDot>
          )}
          {then && <span>{thenText(then)}</span>}
        </div>
      </div>
    </Panel>
  )
}
