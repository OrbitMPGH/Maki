import type { ReactNode } from 'react'
import { Button, Skeleton } from '@mantine/core'
import { Plural, Trans } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { useActivityStats, type ActivityTotals } from '../../../api/hooks'
import { useContinueReading } from '../../../api/reader'
import type { SeriesLeftDto, StatsStandingDto } from '../../../api/stats'
import { Panel } from '../../../components/ui/Panel'
import { ProgressBar } from '../../../components/ui/ProgressBar'
import { formatNumber, formatReadingTime, formatTimeSpent, serverChapterLabel } from '../../../format'
import { coverSrcSet } from '../../../lib/coverSrcSet'
import { IconBook } from '../../../lib/icons'
import { coverWaitStyle } from '../../../lib/thumbhash'
import { fadeInImage } from '../../../lib/useImageReveal'
import type { DateRange, RangePreset } from '../StatsRange'
import { StatsInsight } from '../StatsSection'
import { isQuiet, quietKind, widerRanges, type QuietKind, type WiderRange } from './quietWindow'

const HEADS: Record<QuietKind, ReactNode> = {
  begun: <Trans>Only just begun.</Trans>,
  month: <Trans>A quiet month.</Trans>,
  stretch: <Trans>A quiet stretch.</Trans>,
  year: <Trans>A quiet year.</Trans>,
  all: <Trans>Just getting started.</Trans>,
}

/** The opening sentence of a window with hardly a reading day in it: "A quiet month. 18 pages, one day." */
export function QuietInsight({
  totals,
  preset,
  range,
}: {
  totals: ActivityTotals
  preset: RangePreset
  range: DateRange
}) {
  const { chaptersRead, pagesRead, readingSeconds, daysActive } = totals
  const amount =
    chaptersRead > 0 ? (
      <Plural value={chaptersRead} one="# chapter" other="# chapters" />
    ) : pagesRead > 0 ? (
      <Plural value={pagesRead} one="# page" other="# pages" />
    ) : readingSeconds > 0 ? (
      formatTimeSpent(readingSeconds)
    ) : null
  return (
    <StatsInsight>
      <em>{HEADS[quietKind(preset, range)]}</em>{' '}
      {amount === null ? (
        <span className="stats-insight-dim">
          <Trans>Nothing read.</Trans>
        </span>
      ) : daysActive === 0 ? (
        <Trans comment="How much was read, such as '18 pages'">{amount}.</Trans>
      ) : (
        <Trans comment="How much was read, such as '18 pages', and on how many days">
          {amount},{' '}
          <span className="stats-insight-dim">
            <Plural value={daysActive} _1="one day" _2="two days" one="# day" other="# days" />.
          </span>
        </Trans>
      )}
    </StatsInsight>
  )
}

function LastRead({ item, own }: { item: SeriesLeftDto; own: boolean }) {
  const { seriesId, title, coverUrl, left, etaSeconds } = item
  const read = formatNumber(item.read)
  const total = formatNumber(item.read + left)
  const chaptersLeft = formatNumber(left)
  const time = etaSeconds !== null ? formatReadingTime(etaSeconds) : ''
  const { data: next } = useContinueReading(seriesId, own && left > 0)
  const chapter = next ? serverChapterLabel(next.label ?? '') : ''
  return (
    <Panel className="quiet-last">
      <div className="quiet-last-cover">
        <Link to={`/series/${seriesId}`} className="cover-card" aria-label={title}>
          <div className="cover-poster" data-series-cover={seriesId} style={coverWaitStyle(coverUrl)}>
            {coverUrl ? (
              <img {...fadeInImage} src={coverUrl} srcSet={coverSrcSet(coverUrl)} sizes="200px" alt="" decoding="async" />
            ) : (
              <div className="cover-placeholder" aria-hidden>
                {title}
              </div>
            )}
          </div>
        </Link>
      </div>
      <div className="quiet-last-text">
        <h3 className="quiet-last-title">{title}</h3>
        <p className="quiet-last-progress">
          {left === 0 ? (
            <Plural value={item.read} one="# chapter read. You are caught up." other="# chapters read. You are caught up." />
          ) : time ? (
            <Trans>
              {read} of {total} read. {chaptersLeft} left, about {time}.
            </Trans>
          ) : (
            <Trans>
              {read} of {total} read. {chaptersLeft} left.
            </Trans>
          )}
        </p>
        {left > 0 && <ProgressBar kind="read" value={item.read} max={item.read + left} />}
        {own && left > 0 && (
          <Button
            component={Link}
            to={next ? `/read/${next.chapterId}` : `/series/${seriesId}`}
            size="md"
            mt="md"
            leftSection={<IconBook size={18} />}
          >
            {chapter ? (
              <Trans comment="Button that opens the reader: 'Continue Ch. 39'">Continue {chapter}</Trans>
            ) : (
              <Trans>Continue</Trans>
            )}
          </Button>
        )}
      </div>
    </Panel>
  )
}

/**
 * The nearest wider window with enough reading days, looked for one step at a time: most of the time the
 * first answer is the last.
 */
function useBusierRange(wider: WiderRange[], fallback: DateRange, userId: number | undefined) {
  const ask = (i: number) => wider[i]?.range ?? fallback
  const first = useActivityStats(ask(0).from, ask(0).to, userId, wider.length > 0)
  const settled = (q: typeof first) => q.data !== undefined && !q.isPlaceholderData
  const quiet = (q: typeof first) => settled(q) && isQuiet(q.data!.totals)
  const second = useActivityStats(ask(1).from, ask(1).to, userId, wider.length > 1 && quiet(first))
  const third = useActivityStats(ask(2).from, ask(2).to, userId, wider.length > 2 && quiet(first) && quiet(second))
  const answers = [first, second, third]
  for (let i = 0; i < Math.min(wider.length, answers.length); i++) {
    if (!settled(answers[i])) return null
    if (!isQuiet(answers[i].data!.totals)) return { ...wider[i], days: answers[i].data!.totals.daysActive }
  }
  return null
}

function BusierRange({
  wider,
  range,
  userId,
  onRange,
}: {
  wider: WiderRange[]
  range: DateRange
  userId?: number
  onRange: (preset: RangePreset, year?: number) => void
}) {
  const busier = useBusierRange(wider, range, userId)
  if (!busier) return null
  const { preset, days, year } = busier
  return (
    <div className="quiet-wider">
      <span>
        {preset === '90d' ? (
          <Plural value={days} one="Your last 90 days hold # reading day." other="Your last 90 days hold # reading days." />
        ) : preset === '12m' ? (
          <Plural value={days} one="Your last 12 months hold # reading day." other="Your last 12 months hold # reading days." />
        ) : preset === 'year' ? (
          <Plural value={days} one={`${year} holds # reading day.`} other={`${year} holds # reading days.`} />
        ) : (
          <Plural value={days} one="All time holds # reading day." other="All time holds # reading days." />
        )}
      </span>
      <Button variant="default" size="compact-md" onClick={() => onRange(preset, preset === 'year' ? year : undefined)}>
        {preset === '90d' ? (
          <Trans>Show 90 days</Trans>
        ) : preset === '12m' ? (
          <Trans>Show 12 months</Trans>
        ) : preset === 'year' ? (
          <Trans>Show {year}</Trans>
        ) : (
          <Trans>Show all time</Trans>
        )}
      </Button>
    </div>
  )
}

/** What Reading shows under its figures in a quiet window: the series read last, and a window with more in it. */
export function QuietMonth({
  standing,
  failed,
  own,
  preset,
  range,
  earliestYear,
  userId,
  onRange,
}: {
  /** Undefined while it loads. */
  standing: StatsStandingDto | undefined
  failed?: ReactNode
  /** The signed-in reader's own page. Somebody else's has no Continue. */
  own: boolean
  preset: RangePreset
  range: DateRange
  earliestYear: number
  userId?: number
  onRange?: (preset: RangePreset, year?: number) => void
}) {
  return (
    <>
      {failed ??
        (standing === undefined ? (
          <Panel className="quiet-last" aria-hidden>
            <Skeleton className="quiet-last-cover quiet-last-wait" />
            <div className="quiet-last-text">
              <Skeleton h={28} w="60%" />
              <Skeleton h={14} w="40%" mt="md" />
            </div>
          </Panel>
        ) : (
          standing.lastRead && <LastRead key={standing.lastRead.seriesId} item={standing.lastRead} own={own} />
        ))}
      {onRange && (
        <BusierRange wider={widerRanges(preset, range, earliestYear)} range={range} userId={userId} onRange={onRange} />
      )}
    </>
  )
}
