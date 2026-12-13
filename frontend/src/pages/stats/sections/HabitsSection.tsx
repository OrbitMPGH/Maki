import type { ReactNode } from 'react'
import { RingProgress, SimpleGrid, Skeleton, Stack, Text } from '@mantine/core'
import { Trans, Plural, Select, useLingui } from '@lingui/react/macro'
import {
  IconArchive,
  IconBooks,
  IconChartHistogram,
  IconFlame,
  IconHourglass,
  IconLightning,
} from '../../../lib/icons'
import { useActivityStats, useLibraryComposition } from '../../../api/hooks'
import type { BehaviourSeries } from '../../../api/hooks'
import { useStatsStanding } from '../../../api/stats'
import { EmptyState } from '../../../components/ui/EmptyState'
import { listState } from '../../../components/ui/ListState'
import { StatsFailed } from '../StatsFailed'
import { FigureStrip } from '../../../components/ui/FigureStrip'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { formatNumber, formatPercent, formatReadingTime } from '../../../format'
import { BacklogBars } from '../charts/BacklogBars'
import { StopHistogram } from '../charts/StopHistogram'
import { ReadTrackingEmpty } from '../ReadTrackingEmpty'
import { ChartSkeleton } from '../ChartSkeleton'
import { SeriesLink, SeriesThumb } from '../SeriesLink'
import { StatsInsight } from '../StatsSection'
import { MIN_SERIES_STARTED } from '../sampleSize'
import type { StatsSectionProps } from './types'

function HabitsSkeleton() {
  return (
    <Stack gap="lg" aria-hidden>
      <div className="stats-grid-side">
        <Panel p="md">
          <Skeleton h={140} radius="md" />
        </Panel>
        <Panel p="md">
          <ChartSkeleton h={140} />
        </Panel>
      </div>
      <SimpleGrid cols={{ base: 1, md: 3 }} spacing="lg">
        {[0, 1, 2].map((i) => (
          <Panel p="md" key={i}>
            <Skeleton h={120} radius="md" />
          </Panel>
        ))}
      </SimpleGrid>
    </Stack>
  )
}

/** One row of a Savoured/Devoured/Abandoned panel. */
function BehaviourRow({
  item,
  format,
}: {
  item: BehaviourSeries
  format: (item: BehaviourSeries) => ReactNode
}) {
  return (
    <li className="stats-row">
      <SeriesThumb url={item.coverUrl} alt={item.title} seriesId={item.seriesId} />
      <div style={{ minWidth: 0 }}>
        <div className="stats-row-title">
          <SeriesLink id={item.seriesId} title={item.title} />
        </div>
      </div>
      {format(item)}
    </li>
  )
}

export default function HabitsSection({ userId, range }: StatsSectionProps) {
  const { t } = useLingui()
  const activityQuery = useActivityStats(range.from, range.to, userId)
  const { data: activity } = activityQuery
  const standingQuery = useStatsStanding(userId, !!activity?.readTrackingAvailable)
  const { data: standing } = standingQuery
  const { data: library } = useLibraryComposition(!!activity?.readTrackingAvailable)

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
  const { seriesStarted, seriesFinished, finishRate, medianStopPoint, stopPointHistogram } = behaviour

  // The histogram covers every unfinished series, so buckets 1..9 (10%+ in) sum to the same count
  // as "abandoned" elsewhere: unfinished but past the sampling threshold. Bucket 0 is still going.
  const abandonedCount = stopPointHistogram.slice(1).reduce((sum, n) => sum + n, 0)
  const hasStops = stopPointHistogram.some((n) => n > 0)
  const stillGoing = Math.max(0, seriesStarted - seriesFinished - abandonedCount)

  let stopKind: 'early' | 'midway' | 'late' | 'none' = 'none'
  if (medianStopPoint !== null) {
    stopKind = medianStopPoint < 0.33 ? 'early' : medianStopPoint < 0.66 ? 'midway' : 'late'
  }
  const finishRatePct = finishRate !== null ? formatPercent(finishRate) : null
  const stopPointPct = medianStopPoint !== null ? formatPercent(medianStopPoint) : null
  const backlogDuration =
    backlog.hoursAtPace !== null ? formatReadingTime(backlog.hoursAtPace * 3600) : null
  const unread = backlog.unreadChapters

  const emptyLists =
    behaviour.savoured.length === 0 && behaviour.devoured.length === 0 && behaviour.abandoned.length === 0

  return (
    <>
      {seriesStarted >= MIN_SERIES_STARTED && finishRatePct && (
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
      )}

      <Stack gap="lg">
        <div className="stats-grid-side">
          <Panel p="md">
            <PanelTitle icon={IconFlame}>{t`Finish rate`}</PanelTitle>
            <div style={{ display: 'flex', alignItems: 'center', gap: 16, marginBottom: 12 }}>
              <RingProgress
                size={92}
                thickness={9}
                roundCaps
                sections={[{ value: (finishRate ?? 0) * 100, color: 'var(--brand)' }]}
                label={
                  <Text ta="center" fw={700} className="figure">
                    {finishRate !== null ? formatPercent(finishRate, 0) : '-'}
                  </Text>
                }
              />
            </div>
            <FigureStrip
              flush
              figures={[
                { label: t`Finished`, value: seriesFinished },
                { label: t`Still going`, value: stillGoing },
                { label: t`Abandoned`, value: abandonedCount },
                {
                  label: t`Fully read owned`,
                  value: library
                    ? `${formatNumber(seriesFullyRead)}/${formatNumber(library.totals.seriesCount)}`
                    : seriesFullyRead,
                  zero: seriesFullyRead === 0,
                },
              ]}
            />
          </Panel>

          <Panel p="md" className={hasStops ? 'stats-panel-fill' : 'stats-panel-start'}>
            <PanelTitle icon={IconChartHistogram}>{t`Where you stop`}</PanelTitle>
            {hasStops ? (
              <StopHistogram buckets={stopPointHistogram} medianFraction={medianStopPoint} />
            ) : (
              <EmptyState compact mood="pleased" title={t`Nothing unfinished to chart.`} />
            )}
          </Panel>
        </div>

        {!emptyLists && (
          <SimpleGrid cols={{ base: 1, md: 3 }} spacing="lg" className="stats-grid-start">
            <Panel p="md">
              <PanelTitle icon={IconHourglass}>{t`Slowest pace`}</PanelTitle>
              {behaviour.savoured.length === 0 ? (
                <EmptyState compact mood="asleep" title={t`Not enough timed reading yet.`} />
              ) : (
                <ul className="stats-rows">
                  {behaviour.savoured.map((item) => (
                    <BehaviourRow
                      key={item.seriesId}
                      item={item}
                      format={(i) => (
                        <span className="stats-row-value">
                          {formatReadingTime(i.measure)}
                          <small>{t`per chapter`}</small>
                        </span>
                      )}
                    />
                  ))}
                </ul>
              )}
            </Panel>

            <Panel p="md">
              <PanelTitle icon={IconLightning}>{t`Fastest pace`}</PanelTitle>
              {behaviour.devoured.length === 0 ? (
                <EmptyState
                  compact
                  mood="asleep"
                  title={behaviour.savoured.length > 0 ? t`Needs a second timed series.` : t`Not enough timed reading yet.`}
                />
              ) : (
                <ul className="stats-rows">
                  {behaviour.devoured.map((item) => (
                    <BehaviourRow
                      key={item.seriesId}
                      item={item}
                      format={(i) => (
                        <span className="stats-row-value">
                          {formatReadingTime(i.measure)}
                          <small>{t`per chapter`}</small>
                        </span>
                      )}
                    />
                  ))}
                </ul>
              )}
            </Panel>

            <Panel p="md">
              <PanelTitle icon={IconArchive}>{t`Abandoned`}</PanelTitle>
              {behaviour.abandoned.length === 0 ? (
                <EmptyState compact mood="pleased" title={t`You haven't dropped any series`} />
              ) : (
                <ul className="stats-rows">
                  {behaviour.abandoned.map((item) => (
                    <BehaviourRow
                      key={item.seriesId}
                      item={item}
                      format={(i) => (
                        <span
                          className="stats-row-value"
                          style={{ color: 'var(--brand-fg)', cursor: 'pointer' }}
                        >
                          <SeriesLink id={i.seriesId} title={t`Resume`} />
                        </span>
                      )}
                    />
                  ))}
                </ul>
              )}
            </Panel>
          </SimpleGrid>
        )}

        {backlog.unreadChapters > 0 && (
          <Panel p="md">
            <PanelTitle icon={IconBooks}>{t`Backlog`}</PanelTitle>
            <p className="stats-panel-sub">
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
