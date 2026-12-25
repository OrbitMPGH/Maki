import { Group, SimpleGrid, Skeleton, Stack, Text } from '@mantine/core'
import { Trans, Plural, Select, useLingui } from '@lingui/react/macro'
import {
  IconBookmark,
  IconBooks,
  IconChartHistogram,
  IconHourglass,
  IconLightning,
  type Icon,
} from '../../../lib/icons'
import { useActivityStats, useLibraryComposition } from '../../../api/hooks'
import type { BehaviourSeries } from '../../../api/hooks'
import { useStatsStanding } from '../../../api/stats'
import { listState } from '../../../components/ui/ListState'
import { StatsFailed } from '../StatsFailed'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { formatNumber, formatPercent, formatReadingTime } from '../../../format'
import { BacklogBars } from '../charts/BacklogBars'
import { StandBar } from '../charts/StandBar'
import { StopHistogram } from '../charts/StopHistogram'
import { QuietSeries } from '../QuietSeries'
import { quietOrder, useDropQuietSeries } from '../useDropQuietSeries'
import { ReadTrackingEmpty } from '../ReadTrackingEmpty'
import { ChartSkeleton } from '../ChartSkeleton'
import { SeriesLink, SeriesThumb } from '../SeriesLink'
import { StatsInsight } from '../StatsSection'
import { MIN_SERIES_STARTED } from '../sampleSize'
import type { StatsSectionProps } from './types'

function HabitsSkeleton() {
  return (
    <Stack gap="lg" aria-hidden>
      <Panel p="md">
        <Skeleton h={18} w={200} mb="md" />
        <Skeleton h={44} radius="md" />
      </Panel>
      <SimpleGrid cols={{ base: 1, md: 3 }} spacing="lg">
        {[0, 1, 2].map((i) => (
          <Panel p="md" key={i}>
            <ChartSkeleton h={140} />
          </Panel>
        ))}
      </SimpleGrid>
    </Stack>
  )
}

/** The series read clearly slower, or clearly faster, than usual for their format. */
function PacePanel({ icon, title, items }: { icon: Icon; title: string; items: BehaviourSeries[] }) {
  const { t } = useLingui()
  return (
    <Panel p="md">
      <PanelTitle icon={icon}>{title}</PanelTitle>
      <ul className="stats-rows">
        {items.map((item) => (
          <li key={item.seriesId} className="stats-row">
            <SeriesThumb url={item.coverUrl} alt={item.title} seriesId={item.seriesId} />
            <div style={{ minWidth: 0 }}>
              <div className="stats-row-title">
                <SeriesLink id={item.seriesId} title={item.title} />
              </div>
            </div>
            <span className="stats-row-value">
              {formatReadingTime(item.measure)}
              <small>{t`per chapter`}</small>
            </span>
          </li>
        ))}
      </ul>
    </Panel>
  )
}

export default function HabitsSection({ userId, range }: StatsSectionProps) {
  const { t } = useLingui()
  const activityQuery = useActivityStats(range.from, range.to, userId)
  const { data: activity } = activityQuery
  const standingQuery = useStatsStanding(userId, !!activity?.readTrackingAvailable)
  const { data: standing } = standingQuery
  const { data: library } = useLibraryComposition(!!activity?.readTrackingAvailable)
  const { dropped, drop } = useDropQuietSeries()

  const activityPhase = listState(activityQuery)
  if (activityPhase === 'error' || activityPhase === 'offline') {
    return <StatsFailed title={t`Couldn't load your habits`} query={activityQuery} />
  }

  if (!activity) {
    return <HabitsSkeleton />
  }

  if (!activity.readTrackingAvailable) {
    return (
      <ReadTrackingEmpty />
    )
  }

  const standingPhase = listState(standingQuery)
  if (standingPhase === 'error' || standingPhase === 'offline') {
    return <StatsFailed title={t`Couldn't load your habits`} query={standingQuery} />
  }

  if (!standing) {
    return <HabitsSkeleton />
  }

  const { behaviour, backlog, seriesFullyRead } = standing
  const { seriesStarted, seriesFinished, seriesReading, finishRate, medianStopPoint, stopPointHistogram } = behaviour

  const quietSeries = quietOrder(behaviour.abandoned, dropped)
  const quiet = behaviour.seriesQuiet - (behaviour.abandoned.length - quietSeries.length)
  // A few chapters tried long ago leave a series in none of the three groups.
  const total = seriesFinished + seriesReading + quiet
  const hasStops = stopPointHistogram.some((n) => n > 0)

  let stopKind: 'early' | 'midway' | 'late' | 'none' = 'none'
  if (medianStopPoint !== null) {
    stopKind = medianStopPoint < 0.33 ? 'early' : medianStopPoint < 0.66 ? 'midway' : 'late'
  }
  const finishRatePct = finishRate !== null ? formatPercent(finishRate) : null
  const stopPointPct = medianStopPoint !== null ? formatPercent(medianStopPoint) : null
  const backlogDuration =
    backlog.hoursAtPace !== null ? formatReadingTime(backlog.hoursAtPace * 3600) : null
  const unread = backlog.unreadChapters

  const { savoured, devoured } = behaviour
  const panels = [hasStops, savoured.length > 0, devoured.length > 0].filter(Boolean).length
  const fullyRead = library
    ? `${formatNumber(seriesFullyRead)}/${formatNumber(library.totals.seriesCount)}`
    : formatNumber(seriesFullyRead)

  if (total === 0 && panels === 0 && unread === 0) return <ReadTrackingEmpty />

  return (
    <>
      {finishRatePct ? (
        <StatsInsight>
          <Trans>
            You finish <em>{finishRatePct}</em> of the series you start.
          </Trans>{' '}
          {stopPointPct && (
            <span className="stats-insight-dim">
              <Select
                value={stopKind}
                _early={`When you stop, it is usually early in, around ${stopPointPct} of the way through.`}
                _midway={`When you stop, it is usually midway in, around ${stopPointPct} of the way through.`}
                _late={`When you stop, it is usually late in, around ${stopPointPct} of the way through.`}
                other=""
              />
            </span>
          )}
        </StatsInsight>
      ) : (
        seriesStarted >= MIN_SERIES_STARTED &&
        seriesReading > 0 && (
          <StatsInsight>
            <Trans>
              You are reading{' '}
              <em>
                <Plural value={seriesReading} one="# series" other="# series" />
              </em>
              .
            </Trans>{' '}
            {quiet > 0 && (
              <span className="stats-insight-dim">
                <Plural value={quiet} one="# has gone quiet." other="# have gone quiet." />
              </span>
            )}
          </StatsInsight>
        )
      )}

      <Stack gap="lg">
        {total > 0 && (
          <Panel p="md">
            <Group justify="space-between" align="baseline" gap="xs" className="panel-title-row">
              <PanelTitle icon={IconBookmark}>
                <Plural value={total} one="Where your # series stands" other="Where your # series stand" />
              </PanelTitle>
              <Text size="sm" c="var(--ink-3)">
                {t`Fully read owned`} <b>{fullyRead}</b>
              </Text>
            </Group>
            <StandBar
              groups={[
                { key: 'finished', label: t`Finished`, value: seriesFinished },
                { key: 'reading', label: t`Reading, opened in the last 30 days`, value: seriesReading },
                { key: 'quiet', label: t`Gone quiet`, value: quiet },
              ]}
            />
            <QuietSeries items={quietSeries} onDrop={userId ? undefined : (item) => void drop(item)} />
          </Panel>
        )}

        {panels > 0 && (
          <SimpleGrid cols={{ base: 1, md: panels }} spacing="lg" className="stats-grid-start">
            {hasStops && (
              <Panel p="md">
                <PanelTitle icon={IconChartHistogram}>{t`Where you stop`}</PanelTitle>
                <StopHistogram buckets={stopPointHistogram} medianFraction={medianStopPoint} />
              </Panel>
            )}
            {savoured.length > 0 && <PacePanel icon={IconHourglass} title={t`Slowest pace`} items={savoured} />}
            {devoured.length > 0 && <PacePanel icon={IconLightning} title={t`Fastest pace`} items={devoured} />}
          </SimpleGrid>
        )}

        {backlog.unreadChapters > 0 && (
          <Panel p="md">
            <PanelTitle icon={IconBooks}>{t`Backlog`}</PanelTitle>
            <p className="panel-title-note stats-panel-sub">
              {backlogDuration ? (
                <Trans>
                  <Plural value={unread} one="# chapter" other="# chapters" /> you own but
                  have not read. At your pace that is about {backlogDuration}.
                </Trans>
              ) : (
                <Trans>
                  <Plural value={unread} one="# chapter" other="# chapters" /> you own but
                  have not read.
                </Trans>
              )}
            </p>
            {backlog.top.length > 0 && (
              <>
                <BacklogBars items={backlog.top} />
                <ul className="stats-legend">
                  <li>
                    <span className="stats-legend-swatch" style={{ background: 'var(--brand)' }} aria-hidden />
                    {t`Read`}
                  </li>
                  <li>
                    <span className="stats-legend-swatch" style={{ background: 'var(--neutral)' }} aria-hidden />
                    {t`Unread`}
                  </li>
                </ul>
              </>
            )}
          </Panel>
        )}
      </Stack>
    </>
  )
}
