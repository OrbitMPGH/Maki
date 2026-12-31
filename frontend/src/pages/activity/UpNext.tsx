import { memo, useId, useMemo, useRef, useState } from 'react'
import { ActionIcon, Badge, Button, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { queueEtaText, queueInPlaceOfText, queueRunText, untilText } from '../../api/queue'
import { useAllQueueSeries, type QueueSeriesDto } from '../../api/queueSeries'
import type { QueuePauseDto } from '../../api/types'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, SkeletonRows } from '../../components/ui/ListState'
import { Menu } from '../../components/ui/Menu'
import { MetaList } from '../../components/ui/MetaList'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { Panel } from '../../components/ui/Panel'
import { Reflow } from '../../components/ui/Reflow'
import { SearchInput } from '../../components/ui/SearchInput'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { SeriesLine } from '../../components/ui/SeriesLine'
import {
  IconArrowBarToUp,
  IconArrowDown,
  IconArrowUp,
  IconBan,
  IconChevronDown,
  IconListCheck,
  IconPlayerPause,
  IconPlayerPlay,
  IconX,
} from '../../lib/icons'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useSourceLabel } from '../../sourceLabels'
import { QueueChips } from './QueueChips'
import { movesTo, queueSeriesKey } from './shared'
import type { QueueActionsOnRows } from './useQueueTab'

/** Fewer than this many series are found faster by looking. */
const FIND_FROM = 9
/** More rows than anyone reads before they search. */
const FIRST = 60

const fold = (text: string) => text.normalize('NFKD').replace(/\p{M}/gu, '').toLocaleLowerCase()

interface ListProps {
  rows: QueueSeriesDto[]
  queuePause: QueuePauseDto | undefined
  canManage: boolean
  /** The series whose Download next is on its way. */
  nextFor?: number | null
  actions: QueueActionsOnRows
}

/** What waits, one row per series, in the order it will download. */
export function UpNext({ waiting, unlisted, rows: listed, ...rest }: ListProps & { waiting: number; unlisted: number }) {
  const { t } = useLingui()
  const [search, setSearch] = useState('')
  const [all, setAll] = useState(false)
  const findable = listed.length >= FIND_FROM || search !== ''
  const wanted = fold(search.trim())
  // The list stops at its first 500 series, and what someone looks for may well be past them.
  const partial = unlisted > 0 && wanted !== ''
  const everything = useAllQueueSeries(partial)
  const allSeries = partial ? everything.data?.series : undefined
  const rows = useMemo(() => allSeries?.filter((row) => row.waiting > 0) ?? listed, [allSeries, listed])
  const looking = partial && !everything.data
  const found = useMemo(() => (wanted ? rows.filter((row) => fold(row.title).includes(wanted)) : rows), [rows, wanted])
  const shown = all ? found : found.slice(0, FIRST)
  const hidden = found.length - shown.length
  return (
    <section>
      <SectionHeader
        icon={IconListCheck}
        title={t`Up next`}
        count={waiting}
        action={
          findable && (
            <SearchInput
              className="queue-find"
              value={search}
              onChange={(e) => setSearch(e.currentTarget.value)}
              onClear={() => setSearch('')}
              placeholder={t`Find in the queue`}
              aria-label={t`Find in the queue`}
            />
          )
        }
      />
      {looking && everything.isError ? (
        <ListError
          title={t`Couldn't search the whole queue`}
          error={everything.error}
          onRetry={everything.refetch}
          retrying={everything.isFetching}
        />
      ) : looking ? (
        <SkeletonRows rows={3} height={65} />
      ) : found.length === 0 ? (
        <EmptyState
          compact
          framed
          title={t`No series in the queue matches`}
          actionLabel={t`Clear search`}
          onAction={() => setSearch('')}
        />
      ) : (
        <QueueSeriesRows rows={shown} order={rows} {...rest} />
      )}
      {hidden > 0 && !looking && (
        <Button variant="default" size="xs" mt="sm" onClick={() => setAll(true)}>
          {plural(hidden, { one: 'Show # more', other: 'Show # more' })}
        </Button>
      )}
      {unlisted > 0 && hidden === 0 && !wanted && (
        <Text size="xs" c="var(--ink-3)" mt="xs">
          {plural(unlisted, {
            one: '# more series waits after these.',
            other: '# more series wait after these.',
          })}
        </Text>
      )}
    </section>
  )
}

/** Series with nothing left in the queue but failed downloads and releases to review. */
export function Stopped({ rows, ...rest }: ListProps) {
  const { t } = useLingui()
  return (
    <section>
      <SectionHeader icon={IconBan} title={t`Stopped`} count={rows.length} />
      <QueueSeriesRows rows={rows} order={rows} {...rest} />
    </section>
  )
}

/** `order` is the whole list, so rows slide when the queue changes and not while someone types. */
function QueueSeriesRows({ rows, order, queuePause, canManage, nextFor, actions }: ListProps & { order: QueueSeriesDto[] }) {
  const listRef = useRef<HTMLDivElement>(null)
  const phone = usePhoneWidth()
  const at = useMemo(() => new Map(order.map((row, i) => [row.seriesId, i])), [order])
  return (
    <Panel p={0} className="queue-list">
      <div ref={listRef} role="list">
        <Reflow within={listRef} kind="row" order={order.map((row) => row.seriesId).join(' ')}>
          {rows.map((row) => (
            <QueueSeriesRow
              key={row.seriesId}
              row={row}
              queuePause={queuePause}
              canManage={canManage}
              phone={phone}
              canUp={movesTo(order, at.get(row.seriesId)!, true) !== -1}
              canDown={movesTo(order, at.get(row.seriesId)!, false) !== -1}
              pending={nextFor === row.seriesId}
              actions={actions}
            />
          ))}
        </Reflow>
      </div>
    </Panel>
  )
}

const QueueSeriesRow = memo(function QueueSeriesRow({
  row,
  queuePause,
  canManage,
  phone,
  canUp,
  canDown,
  pending,
  actions,
}: {
  row: QueueSeriesDto
  queuePause: QueuePauseDto | undefined
  canManage: boolean
  phone: boolean
  canUp: boolean
  canDown: boolean
  pending: boolean
  actions: QueueActionsOnRows
}) {
  const { t } = useLingui()
  const [open, setOpen] = useState(false)
  const chipsId = useId()
  const { facts, reason } = useFacts(row)
  const { title: seriesTitle, seriesId, paused, removable: chapterCount, chapters } = row
  const time = row.seconds !== null && row.seconds > 0 && row.waiting > 0 ? queueEtaText(row.seconds) : null
  // A phone cuts the facts short, and what a series waits for has to stay readable.
  const kept = [time, reason].filter(Boolean)
  const canNext = canManage && row.movable && !row.next
  // A pause on everything or on a source is lifted from the banner; this one belongs to the series.
  const canPause = canManage && (paused || row.movable)

  const menu = canManage && (
    <Menu position="bottom-end" withinPortal sheetTitle={seriesTitle}>
      <Menu.Target>
        <OverflowButton size={phone ? 44 : 'md'} data-reflow-focus aria-label={t`More actions for ${seriesTitle}`} />
      </Menu.Target>
      <Menu.Dropdown>
        {canNext && (
          <Menu.Item leftSection={<IconArrowBarToUp size={16} />} disabled={pending} onClick={() => actions.downloadNext(row)}>
            {t`Download next`}
          </Menu.Item>
        )}
        {row.movable && (
          <>
            <Menu.Item leftSection={<IconArrowUp size={16} />} disabled={!canUp} onClick={() => actions.move(row, true)}>
              {t`Move up`}
            </Menu.Item>
            <Menu.Item leftSection={<IconArrowDown size={16} />} disabled={!canDown} onClick={() => actions.move(row, false)}>
              {t`Move down`}
            </Menu.Item>
          </>
        )}
        {canPause && (
          <Menu.Item
            leftSection={paused ? <IconPlayerPlay size={16} /> : <IconPlayerPause size={16} />}
            onClick={() => actions.togglePause(seriesId, paused)}
          >
            {paused ? t`Resume this series` : t`Pause this series`}
          </Menu.Item>
        )}
        <Menu.Item color="var(--danger)" leftSection={<IconX size={16} />} onClick={() => actions.removeSeries(row)}>
          {chapterCount > 1 ? plural(chapterCount, { one: 'Remove # chapter', other: 'Remove # chapters' }) : t`Remove`}
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )

  return (
    <div role="listitem" className="queue-row" data-reflow={queueSeriesKey(seriesId)} data-next={row.next || undefined}>
      <div className="queue-row-line">
        <SeriesLine
          seriesId={seriesId}
          title={seriesTitle}
          titleLines={1}
          coverUrl={row.coverUrl}
          meta={phone ? facts : [...facts, reason]}
          metaLines={phone ? 'all' : 1}
          keep={phone && kept.length > 0 && <MetaList inline items={kept} />}
          pills={pillsOf(row)}
        />
        <div className="queue-row-end">
          {!phone && (paused && canManage ? (
            <Button
              size="compact-sm"
              variant="light"
              leftSection={<IconPlayerPlay size={16} />}
              aria-label={t`Resume downloads for ${seriesTitle}`}
              onClick={() => actions.togglePause(seriesId, true)}
            >
              <Trans>Resume</Trans>
            </Button>
          ) : (
            <span className="queue-row-when" data-swaps={canNext || undefined}>
              <span className="queue-row-time tnum">{time}</span>
              {canNext && (
                <Button
                  className="queue-row-next"
                  size="compact-sm"
                  variant="default"
                  leftSection={<IconArrowBarToUp size={16} />}
                  loading={pending}
                  aria-label={t`Download ${seriesTitle} next`}
                  onClick={() => actions.downloadNext(row)}
                >
                  <Trans>Download next</Trans>
                </Button>
              )}
            </span>
          ))}
          {menu}
          <ActionIcon
            className="queue-row-chevron"
            size={phone ? 44 : 'md'}
            variant="subtle"
            color="var(--neutral)"
            aria-label={chapters > 0 ? t`Chapters of ${seriesTitle}` : t`Downloads of ${seriesTitle}`}
            aria-expanded={open}
            aria-controls={open ? chipsId : undefined}
            onClick={() => setOpen(!open)}
          >
            <IconChevronDown size={16} />
          </ActionIcon>
        </div>
      </div>
      {open && <QueueChips id={chipsId} series={row} queuePause={queuePause} canManage={canManage} actions={actions} />}
    </div>
  )
})

/** What waits, how much of it, from where, and what it waits for. */
function useFacts(row: QueueSeriesDto): { facts: (string | null)[]; reason: string | null } {
  const { t } = useLingui()
  const sourceLabel = useSourceLabel()
  const { chapters, wait, hold } = row
  // A chapter whose source is still being looked for has none to name.
  const sources = row.sources.filter((source) => source.name !== '?')
  const main = sources.length > 0 ? sourceLabel(sources[0].name) : null
  const others = sources.length - 1

  const waitText = () => {
    if (hold === 'disk') return t`Waiting for disk space`
    if (hold !== null || wait === null) return null
    const source = sourceLabel(wait.source)
    const time = wait.until ? untilText(wait.until) : null
    if (wait.kind === 'resolving') return t`Finding source`
    if (wait.kind === 'client') return t`Waiting in the download client`
    if (wait.kind === 'rateLimited') return time ? t`Rate limited on ${source}, next try at ${time}` : t`Rate limited on ${source}`
    return time ? t`Still early access on ${source}, next check at ${time}` : t`Still early access on ${source}`
  }

  return {
    facts: [
      queueRunText(row),
      row.volumes.length > 0
        ? queueInPlaceOfText(row.inPlaceOf)
        : chapters > 1
          ? plural(chapters, { one: '# chapter', other: '# chapters' })
          : null,
      chapters > 0 && row.releases > 0 ? plural(row.releases, { one: '# release', other: '# releases' }) : null,
      main !== null && others > 0 ? t`${main} and ${others} more` : main,
    ],
    reason: waitText(),
  }
}

function pillsOf(row: QueueSeriesDto) {
  const { next, hold, failed, review } = row
  const held = hold === 'all' || hold === 'series' || hold === 'source'
  if (!next && !held && failed + review === 0) return null
  return (
    <>
      {next && (
        <Badge size="sm" variant="light">
          <Trans context="in the queue">Next</Trans>
        </Badge>
      )}
      {held && (
        <Badge size="sm" variant="light" color="var(--neutral)">
          <Trans>Paused</Trans>
        </Badge>
      )}
      {failed > 0 && (
        <Badge size="sm" variant="light" color="var(--danger)">
          {plural(row.failed, { one: '# failed', other: '# failed' })}
        </Badge>
      )}
      {review > 0 && (
        <Badge size="sm" variant="light" color="var(--warn)">
          <Trans>Needs review</Trans>
        </Badge>
      )}
    </>
  )
}
