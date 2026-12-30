import { useMemo, useState } from 'react'
import { Group, SegmentedControl, SimpleGrid, Skeleton, Stack, Text } from '@mantine/core'
import { AreaChart, BarChart } from '@mantine/charts'
import '@mantine/charts/styles.css'
import { statsChartProps, statsGridProps, statsSeriesColor, statsXAxisProps } from '../chartTheme'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useLibraryComposition, useLibraryGrowth } from '../../../api/hooks'
import type { LibraryCompositionTotals } from '../../../api/hooks'
import { listState } from '../../../components/ui/ListState'
import { StatsFailed } from '../StatsFailed'
import { FigureStrip } from '../../../components/ui/FigureStrip'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { TagChip, TagChips } from '../../../components/ui/TagChip'
import { formatBytes, formatNumber, formatPercent, formatStatsBucket } from '../../../format'
import { ChartSkeleton } from '../ChartSkeleton'
import { seriesStatusVisual, statusColor } from '../../../components/ui/status'
import { SplitBar } from '../charts/SplitBar'
import type { SplitBarItem } from '../charts/SplitBar'
import {
  IconChartPie,
  IconCloudDownload,
  IconDatabase,
  IconTags,
  IconTrendingUp,
} from '../../../lib/icons'
import { CONTENT_RATING_LABELS, PROTOCOL_LABELS, STATUS_LABELS, TYPE_LABELS, useNameLabel } from '../labels'
import { SeriesLine } from '../../../components/ui/SeriesLine'
import { SourceReliability } from '../SourceReliability'
import { StatsInsight } from '../StatsSection'
import type { StatsSectionProps } from './types'
import { ProgressBar } from '../../../components/ui/ProgressBar'

const CONTENT_RATING_COLOR: Record<string, string> = {
  safe: 'var(--cr-safe)',
  suggestive: 'var(--cr-suggestive)',
  erotica: 'var(--cr-erotica)',
  pornographic: 'var(--cr-explicit)',
}

function fileCount(n: number): string {
  return plural(n, { one: '# file', other: '# files' })
}

function TotalsTiles({ totals }: { totals?: LibraryCompositionTotals }) {
  const { t } = useLingui()
  const bytes = totals?.totalBytes ?? 0
  const series = totals?.seriesCount ?? 0
  const chapters = totals?.chapterCount ?? 0
  const downloaded = totals?.downloadedChapterCount ?? 0
  const monitored = totals?.monitoredCount ?? 0
  const completed = totals?.completedCount ?? 0
  return (
    <FigureStrip
      loading={!totals}
      className="stats-figures"
      figures={[
        // The filter that hides nothing: a bare /library keeps the ones it last had.
        { label: t`Series`, value: series, to: '/library?monitored=all', action: t`Open library` },
        { label: t`Chapters`, value: chapters },
        { label: t`Downloaded`, value: downloaded, share: { value: downloaded, total: chapters } },
        { label: t`Disk used`, value: formatBytes(bytes), zero: bytes === 0 },
        {
          label: t`Monitored`,
          value: monitored,
          to: '/library?monitored=monitored',
          action: t`Show series`,
          share: { value: monitored, total: series },
        },
        {
          label: t`Completed`,
          value: completed,
          to: '/library?status=Completed',
          action: t`Show series`,
          share: { value: completed, total: series },
        },
      ]}
    />
  )
}

/**
 * What the collection is made of, as opposed to what anyone read. Not per-user, so this section
 * ignores the reader picker, since root-folder visibility is applied server-side. Only Growth follows
 * the window; the rest describes the library as it is now.
 */
export default function LibrarySection({ range }: StatsSectionProps) {
  const { t, i18n } = useLingui()
  const nameLabel = useNameLabel()
  const statsQuery = useLibraryComposition()
  const { data: stats } = statsQuery
  const growthQuery = useLibraryGrowth(range.from, range.to)
  const { data: growth, isPlaceholderData: growthStale } = growthQuery
  const [growthMetric, setGrowthMetric] = useState<'series' | 'size'>('series')

  const growthData = useMemo(
    () =>
      (growth ?? []).map((g) => ({
        bucket: formatStatsBucket(g.bucket),
        Added: growthMetric === 'size' ? g.bytesAdded : g.seriesAdded,
        Total: growthMetric === 'size' ? g.cumulativeBytes : g.cumulative,
      })),
    // The bucket labels are locale-bound: without i18n.locale here, a language switch would leave
    // the previous language's month names cached until the data changed too.
    [growth, growthMetric, i18n.locale],
  )
  // Both charts on one band axis with the same ticks, so a step in Total sits over the bar that
  // made it and the gridlines line up. syncWithTicks drops the extra lines at the plot edges.
  const growthXAxis = statsXAxisProps(growthData.length)
  // A series count has no fractions, so the axis must not tick at 0.5.
  const growthYAxis =
    growthMetric === 'series' ? { ...statsChartProps.yAxisProps, allowDecimals: false } : statsChartProps.yAxisProps

  const topSource = useMemo(() => {
    if (!stats?.sourceReliability.length) return null
    return stats.sourceReliability.reduce((best, s) =>
      s.completed + s.failed > best.completed + best.failed ? s : best,
    )
  }, [stats])

  const seriesCount = stats?.totals.seriesCount ?? 0
  const diskSize = formatBytes(stats?.totals.totalBytes ?? 0)
  const topSourceName = topSource ? nameLabel(PROTOCOL_LABELS, topSource.name) : ''
  const topSourceAttempts = topSource ? topSource.completed + topSource.failed : 0
  const topSourceRate = topSource && topSourceAttempts > 0 ? formatPercent(topSource.completed / topSourceAttempts) : ''

  const biggestBytes = stats?.largest[0]?.bytes ?? 0
  const requestsLabel = stats?.requests.allUsers ? t`All requests` : t`Your requests`
  const requestsOpen = stats?.requests.open ?? 0
  const requestsMedianHours = stats?.requests.medianResolveHours ?? null
  const resolved = stats?.requests.resolved90d ?? 0
  const resolvedHours = requestsMedianHours !== null ? Math.round(requestsMedianHours) : null

  const phase = listState(statsQuery)
  if (phase === 'error' || phase === 'offline') {
    return <StatsFailed title={t`Couldn't load library stats`} query={statsQuery} />
  }

  if (!stats) {
    return (
      <>
        <StatsInsight>
          <Skeleton h={16} w={320} />
        </StatsInsight>
        <Stack gap="lg" aria-hidden>
          <TotalsTiles />
          <div className="stats-grid-main">
            <Panel p="md">
              <ChartSkeleton h={220} />
            </Panel>
            <Panel p="md">
              <ChartSkeleton h={220} />
            </Panel>
          </div>
          <SimpleGrid cols={{ base: 1, md: 2 }} spacing="lg">
            <Panel p="md">
              <ChartSkeleton h={180} />
            </Panel>
            <Panel p="md">
              <ChartSkeleton h={180} />
            </Panel>
          </SimpleGrid>
        </Stack>
      </>
    )
  }


  const statusItems: SplitBarItem[] = stats.byStatus.map((s) => ({
    key: s.name,
    label: nameLabel(STATUS_LABELS, s.name),
    value: s.count,
    color: statusColor(seriesStatusVisual(s.name).color),
  }))
  const typeItems: SplitBarItem[] = stats.byType.map((s) => ({
    key: s.name,
    label: nameLabel(TYPE_LABELS, s.name),
    value: s.count,
  }))
  const ratingItems: SplitBarItem[] = stats.byContentRating.map((s) => ({
    key: s.name,
    label: nameLabel(CONTENT_RATING_LABELS, s.name),
    value: s.count,
    color: CONTENT_RATING_COLOR[s.name.toLowerCase()],
  }))

  // SplitBar draws nothing for an empty list, so a part with nothing to split leaves no bare heading.
  const composition = [
    { key: 'status', label: t`By status`, items: statusItems },
    { key: 'type', label: t`By type`, items: typeItems },
    { key: 'rating', label: t`Content rating`, items: ratingItems },
  ].filter((part) => part.items.some((item) => item.value > 0))

  // A panel with nothing to show isn't there.
  const showGrowth = growthQuery.isError || !growth || growthData.length > 0
  const showComposition = composition.length > 0
  const showSources = stats.bySource.some((s) => s.files > 0)
  const requests = (
    <FigureStrip
      flush
      figures={[
        {
          label: requestsLabel,
          value: <Plural value={resolved} one="# resolved" other="# resolved" />,
          zero: resolved === 0,
          tip: t`Requests resolved in the last 90 days.`,
          hint:
            resolvedHours === null ? (
              <Trans>{requestsOpen} open</Trans>
            ) : (
              <Trans>
                {requestsOpen} open, median {resolvedHours}h
              </Trans>
            ),
        },
        {
          label: t`Monitor catches`,
          value: stats.monitorCatches,
          hint: t`New chapters fetched automatically, last 30 days.`,
        },
      ]}
    />
  )

  if (seriesCount === 0) {
    return (
      <>
        <StatsInsight>
          <Trans>Nothing in the library yet.</Trans>
        </StatsInsight>
        <TotalsTiles totals={stats.totals} />
      </>
    )
  }

  return (
    <>
      <StatsInsight>
        <Trans>
          <em>
            <Plural value={seriesCount} one="# series" other="# series" />
          </em>{' '}
          and <em>{diskSize}</em> on disk.
        </Trans>
        {topSource && topSourceAttempts > 0 && (
          <span className="stats-insight-dim">
            {' '}
            <Trans>
              {topSourceName} delivered {topSourceRate} of its downloads in the last 30 days.
            </Trans>
          </span>
        )}
      </StatsInsight>

      <Stack gap="lg">
        <TotalsTiles totals={stats.totals} />

        {(showGrowth || showComposition) && (
          <div className="stats-grid-main" data-single={!(showGrowth && showComposition) || undefined}>
            {showGrowth && (
              <Panel
                p="md"
                className="stats-windowed-panel"
                data-stale={growthStale || undefined}
                aria-busy={growthStale || undefined}
              >
                <Group justify="space-between" align="flex-start" className="panel-title-row">
                  <PanelTitle icon={IconTrendingUp}>{t`Growth`}</PanelTitle>
                  <SegmentedControl
                    aria-label={t`Growth`}
                    size="xs"
                    value={growthMetric}
                    onChange={(v) => setGrowthMetric(v as 'series' | 'size')}
                    data={[
                      { value: 'series', label: t`Series` },
                      { value: 'size', label: t`Disk size` },
                    ]}
                  />
                </Group>
                {growthQuery.isError && !growth ? (
                  <StatsFailed inCard title={t`Couldn't load library growth`} query={growthQuery} />
                ) : !growth ? (
                  <ChartSkeleton h={240} />
                ) : (
                  <>
                    <Text size="xs" fw={600} c="var(--ink-3)" mb={4}>
                      {t`Total`}
                    </Text>
                    <AreaChart
                      h={170}
                      data={growthData}
                      dataKey="bucket"
                      curveType="monotone"
                      withGradient
                      withXAxis={false}
                      {...statsChartProps}
                      gridProps={statsGridProps}
                      xAxisProps={growthXAxis}
                      yAxisProps={growthYAxis}
                      valueFormatter={growthMetric === 'size' ? formatBytes : undefined}
                      series={[{ name: 'Total', label: t`Total`, color: statsSeriesColor.you }]}
                    />
                    <Text size="xs" fw={600} c="var(--ink-3)" mt="xs" mb={4}>
                      {t`Added`}
                    </Text>
                    <BarChart
                      h={110}
                      data={growthData}
                      dataKey="bucket"
                      {...statsChartProps}
                      gridProps={statsGridProps}
                      xAxisProps={growthXAxis}
                      yAxisProps={growthYAxis}
                      valueFormatter={growthMetric === 'size' ? formatBytes : undefined}
                      series={[{ name: 'Added', label: t`Added`, color: statsSeriesColor.you }]}
                    />
                  </>
                )}
              </Panel>
            )}

            {showComposition && (
              <Panel p="md">
                <PanelTitle icon={IconChartPie}>{t`Composition`}</PanelTitle>
                <Stack gap="md">
                  {composition.map((part) => (
                    <div key={part.key}>
                      <Text size="xs" fw={600} c="var(--ink-3)" mb={6}>
                        {part.label}
                      </Text>
                      <SplitBar items={part.items} />
                    </div>
                  ))}
                </Stack>
              </Panel>
            )}
          </div>
        )}

        <SimpleGrid cols={{ base: 1, md: showSources ? 2 : 1 }} spacing="lg" className="stats-grid-start">
          {showSources && (
            <Panel p="md">
              <PanelTitle icon={IconCloudDownload}>{t`Sources`}</PanelTitle>
              <SourceReliability sources={stats.bySource} reliability={stats.sourceReliability} />
            </Panel>
          )}

          {stats.largest.length === 0 ? (
            <Panel p="md">
              <PanelTitle icon={IconDatabase}>{t`Requests and monitoring`}</PanelTitle>
              {requests}
            </Panel>
          ) : (
            <Panel p="md">
              <PanelTitle icon={IconDatabase}>{t`Biggest on disk`}</PanelTitle>
              <ul className="stats-rows">
                {stats.largest.map((s) => {
                  return (
                    <li className="stats-row" key={s.seriesId}>
                      <SeriesLine
                        seriesId={s.seriesId}
                        title={s.title}
                        titleLines={1}
                        coverUrl={s.coverUrl}
                        meta={[fileCount(s.files)]}
                        bar={<ProgressBar kind="share" value={s.bytes} max={biggestBytes} size={4} />}
                        end={<span className="stats-row-value">{formatBytes(s.bytes)}</span>}
                      />
                    </li>
                  )
                })}
              </ul>

              <div className="stats-panel-part">
                <PanelTitle order={4}>{t`Requests and monitoring`}</PanelTitle>
                {requests}
              </div>
            </Panel>
          )}
        </SimpleGrid>

        {stats.topGenres.length > 0 && (
          <Panel p="md">
            <PanelTitle icon={IconTags}>{t`Genres in the library`}</PanelTitle>
            <TagChips>
              {stats.topGenres.map((g) => (
                <TagChip key={g.name}>
                  {g.name} {formatNumber(g.count)}
                </TagChip>
              ))}
            </TagChips>
          </Panel>
        )}
      </Stack>
    </>
  )
}
