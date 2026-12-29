import { memo, type ReactNode } from 'react'
import { Group, Skeleton, Stack, Text } from '@mantine/core'
import { plural, t as now } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { confidenceLevel, useSeriesOutlook, type ReleaseOutlookDto } from '../../api/releases'
import type { SeriesDto } from '../../api/types'
import { formatDayRange, formatDecimal, formatRecentDate, formatWeekdayDateTime, windowDay } from '../../format'
import { useLabel } from '../../i18n-context'
import { IconCalendarEvent } from '../../lib/icons'
import { HoverTooltip } from '../series/HoverTooltip'
import { LightBadge } from '../series/lightMantine'
import { ListError, listState } from '../ui/ListState'
import { Note } from '../ui/Note'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { relativeTime } from '../ui/time'
import { CONFIDENCE_LABEL, REFRESH_TIER_TEXT, expectsMore } from './outlookText'
import { releaseRhythm, type ReleaseRhythm } from './releaseRhythm'
import { ReleaseTimeline } from './ReleaseTimeline'

/** Why nothing looks for the next chapter, when the page can tell. */
export type OutlookIdleReason = 'finished' | 'archived' | 'noSource'

type PanelSeries = Pick<SeriesDto, 'status' | 'totalChapters' | 'year'>

/** This many chapters on one day are a source catching up, not a release. */
const BULK_CHAPTERS = 5

/** The series page's "Next chapter" panel. Holds its place with bars until the page's data is in. */
export const NextChapterPanel = memo(function NextChapterPanel({
  seriesId,
  series,
  ready,
  idleReason,
}: {
  seriesId: number
  series: PanelSeries
  /** False while the page's bundle, which carries the outlook, is on its way. */
  ready: boolean
  idleReason?: OutlookIdleReason
}) {
  const { t } = useLingui()
  const outlook = useSeriesOutlook(seriesId, ready)
  const phase = listState(outlook)
  if (outlook.data) return <NextChapterView outlook={outlook.data} series={series} idleReason={idleReason} />
  return (
    <Panel className="series-next-panel series-machine">
      <PanelTitle order={2} icon={IconCalendarEvent}>
        <Trans>Next chapter</Trans>
      </PanelTitle>
      {phase === 'pending' ? (
        <Stack gap={10} className="delayed-fallback" aria-busy>
          <Skeleton h={16} w="45%" radius="sm" />
          <Skeleton h={12} w="70%" radius="sm" />
          <Skeleton h={56} radius="sm" />
          <Skeleton h={12} w="60%" radius="sm" />
        </Stack>
      ) : phase === 'offline' ? (
        <Note tone="neutral">
          <Trans>Not available offline</Trans>
        </Note>
      ) : (
        <ListError title={t`Couldn't load the release outlook`} error={outlook.error} onRetry={outlook.refetch} />
      )}
    </Panel>
  )
})

export function NextChapterView({
  outlook,
  series,
  idleReason,
}: {
  outlook: ReleaseOutlookDto
  series: PanelSeries
  idleReason?: OutlookIdleReason
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { windowStart, windowEnd, announcedAt, announcedBy, hits, checked, confidence } = outlook

  // Done, and nothing announced or still due: how long it was is all there is to say.
  if (!expectsMore(outlook) && series.status === 'Completed') {
    const size = lengthOf(series, outlook.endYear ?? null)
    return (
      <Panel className="series-next-panel series-machine">
        <PanelTitle order={2} icon={IconCalendarEvent}>
          <Trans>Release</Trans>
        </PanelTitle>
        <Text className="series-next-headline">
          {idleReason === 'finished' ? <Trans>Finished, nothing more to come</Trans> : <Trans>Finished</Trans>}
        </Text>
        {size && <Text className="series-next-line">{size}</Text>}
        {idleReason !== 'finished' && <CheckLine outlook={outlook} idleReason={idleReason} />}
      </Panel>
    )
  }

  const range = windowStart && windowEnd ? formatDayRange(windowStart, windowEnd) : null
  const announced = announcedAt ? formatWeekdayDateTime(announcedAt) : null
  const level = confidenceLevel(confidence)
  // Nothing is late as long as nothing looks for it.
  const late = outlook.state === 'Late' && outlook.refreshing
  const showsWindow = range !== null && (outlook.state === 'Expected' || late)
  const rhythm = showsWindow ? null : releaseRhythm(outlook)
  const days = outlook.interval == null ? null : Math.max(1, Math.round(outlook.interval))
  const usually =
    days == null || rhythm?.kind === 'bursts' || rhythm?.kind === 'uneven'
      ? null
      : plural(days, { one: 'Usually every day.', other: 'Usually every # days.' })

  const estimate: ReactNode =
    outlook.state === 'Expected' && range ? (
      <Trans>Likely {range}</Trans>
    ) : late && range ? (
      <Trans>Later than expected</Trans>
    ) : (
      rhythm && rhythmHeadline(rhythm)
    )
  const sentences = [
    late && range ? t`Maki guessed ${range}.` : null,
    rhythm && rhythmSentence(rhythm),
    usually,
    lastChapter(outlook),
  ].filter(Boolean)

  return (
    <Panel className="series-next-panel series-machine">
      <Group justify="space-between" align="center" wrap="nowrap" className="panel-title-row">
        <PanelTitle order={2} icon={IconCalendarEvent}>
          <Trans>Next chapter</Trans>
        </PanelTitle>
        {showsWindow && (
          <HoverTooltip
            maw={260}
            label={t`${hits} of the last ${checked} chapters came out inside the window drawn for them.`}
          >
            <LightBadge color={level === 'medium' ? 'var(--neutral)' : 'var(--brand)'} tabIndex={0}>
              {renderLabel(CONFIDENCE_LABEL[level])}
            </LightBadge>
          </HoverTooltip>
        )}
      </Group>
      <Text className="series-next-headline">
        {announced && announcedBy ? (
          <Trans>
            {announcedBy} has it scheduled for {announced}
          </Trans>
        ) : (
          estimate
        )}
      </Text>
      <Text className="series-next-line">
        {announced && showsWindow && <>{estimate}. </>}
        {sentences.join(' ')}
      </Text>
      <ReleaseTimeline outlook={showsWindow ? outlook : { ...outlook, windowStart: null, windowEnd: null }} />
      <CheckLine outlook={outlook} idleReason={idleReason} />
    </Panel>
  )
}

/** Why and when Maki looks next, or that it doesn't. */
function CheckLine({ outlook, idleReason }: { outlook: ReleaseOutlookDto; idleReason?: OutlookIdleReason }) {
  const renderLabel = useLabel()
  const { nextCheckAt } = outlook
  const nextDue = nextCheckAt != null && new Date(nextCheckAt).getTime() <= Date.now()
  const next = nextCheckAt && !nextDue ? relativeTime(nextCheckAt) : null
  return (
    <Text className="series-next-check">
      {idleReason === 'archived' ? (
        <Trans>Not checked for new chapters: the series is archived.</Trans>
      ) : outlook.refreshing ? (
        <>
          {renderLabel(REFRESH_TIER_TEXT[outlook.refreshTier])}{' '}
          {nextDue ? <Trans>The next check is due.</Trans> : next && <Trans>Next check {next}.</Trans>}
        </>
      ) : idleReason === 'noSource' ? (
        <Trans>Not checked for new chapters: no source is switched on.</Trans>
      ) : idleReason === 'finished' ? (
        <Trans>Not checked for new chapters: the series is finished and every chapter is listed.</Trans>
      ) : (
        <Trans>Not checked for new chapters: it is finished and complete, or has no source switched on.</Trans>
      )}
    </Text>
  )
}

function rhythmHeadline(rhythm: ReleaseRhythm): ReactNode {
  switch (rhythm.kind) {
    case 'quiet': {
      const { count } = rhythm
      return rhythm.unit === 'days'
        ? plural(count, { one: 'Quiet for # day', other: 'Quiet for # days' })
        : rhythm.unit === 'months'
          ? plural(count, { one: 'Quiet for # month', other: 'Quiet for # months' })
          : plural(count, { one: 'Quiet for # year', other: 'Quiet for # years' })
    }
    case 'bursts':
      return <Trans>Comes in bursts</Trans>
    case 'uneven':
      return <Trans>No steady rhythm</Trans>
    case 'unseen':
      return <Trans>No estimate</Trans>
    default:
      return <Trans>No estimate yet</Trans>
  }
}

function rhythmSentence(rhythm: ReleaseRhythm): string | null {
  switch (rhythm.kind) {
    case 'bursts': {
      const { longest } = rhythm
      return plural(longest, {
        one: 'Several chapters close together, then up to # day without one.',
        other: 'Several chapters close together, then up to # days without one.',
      })
    }
    case 'uneven': {
      const { shortest, longest } = rhythm
      return plural(longest, {
        one: 'New chapters come every day.',
        other: `New chapters come ${shortest} to # days apart.`,
      })
    }
    case 'fewDays':
      return now`Not enough release history for an estimate yet.`
    case 'noDays':
      return now`None of its sources says when a chapter came out.`
    default:
      return null
  }
}

/** "Ch. 100 came out on Dec 3.", or how many came at once when a source listed a pile of them that day. */
function lastChapter({ releases, lastRelease }: ReleaseOutlookDto): string | null {
  const last = releases?.at(-1)
  if (!last) {
    if (!lastRelease) return null
    const when = relativeTime(lastRelease)
    return now`Last chapter ${when}.`
  }
  const day = formatRecentDate(windowDay(last.at))
  if (last.chapters >= BULK_CHAPTERS) {
    return plural(last.chapters, {
      one: `# chapter was listed on ${day}.`,
      other: `# chapters were listed on ${day}.`,
    })
  }
  if (last.label === null) return now`The last chapter came out on ${day}.`
  const number = formatDecimal(Number(last.label))
  return now`Ch. ${number} came out on ${day}.`
}

/** "203 chapters, 2019 to 2024.", as much of it as is known. */
function lengthOf({ totalChapters, year }: PanelSeries, endYear: number | null): string | null {
  const from = year === null ? null : String(year)
  const to = endYear === null ? null : String(endYear)
  const years = from && to && from !== to ? now`${from} to ${to}` : to
  if (totalChapters === null) return years
  return years
    ? plural(totalChapters, { one: `# chapter, ${years}`, other: `# chapters, ${years}` })
    : plural(totalChapters, { one: '# chapter', other: '# chapters' })
}
