import { memo } from 'react'
import { Divider, Group, Skeleton, Stack, Text } from '@mantine/core'
import { IconCalendarEvent } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { confidenceLevel, useSeriesOutlook, type ReleaseOutlookDto } from '../../api/releases'
import { formatDayRange, formatWeekdayDateTime } from '../../format'
import { useLabel } from '../../i18n-context'
import { PanelTitle } from '../ui/PanelTitle'
import { LightBadge } from '../series/lightMantine'
import { HoverTooltip } from '../series/HoverTooltip'
import { relativeTime } from '../ui/time'
import { Note } from '../ui/Note'
import { ListError, listState } from '../ui/ListState'
import { CONFIDENCE_LABEL, REFRESH_TIER_TEXT, expectsMore } from './outlookText'

/** Why there is no next chapter to wait for, when the page can tell: no enabled source, or finished and all listed. */
export type OutlookIdleReason = 'noSource' | 'finished'

/** The series page's "Next chapter" block. Holds its place with bars while the outlook loads. */
export const ReleaseOutlookSummary = memo(function ReleaseOutlookSummary({
  seriesId,
  divided,
  idleReason,
}: {
  seriesId: number
  divided?: boolean
  idleReason?: OutlookIdleReason
}) {
  const { t } = useLingui()
  const outlook = useSeriesOutlook(seriesId)
  const phase = listState(outlook)
  return (
    <>
      {outlook.data ? (
        <ReleaseOutlookView outlook={outlook.data} idleReason={idleReason} />
      ) : (
        <Stack gap={6} className="release-outlook">
          <PanelTitle>
            <Trans>Next chapter</Trans>
          </PanelTitle>
          {phase === 'pending' ? (
            <Stack gap={8} className="delayed-fallback" aria-busy>
              <Skeleton h={14} w="60%" radius="sm" />
              <Skeleton h={12} w="80%" radius="sm" />
              <Skeleton h={12} w="70%" radius="sm" />
            </Stack>
          ) : phase === 'offline' ? (
            <Note tone="neutral">
              <Trans>Not available offline</Trans>
            </Note>
          ) : (
            <ListError title={t`Couldn't load the release outlook`} error={outlook.error} onRetry={outlook.refetch} />
          )}
        </Stack>
      )}
      {divided && <Divider my="md" color="var(--hairline)" />}
    </>
  )
})

export function ReleaseOutlookView({ outlook, idleReason }: { outlook: ReleaseOutlookDto; idleReason?: OutlookIdleReason }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const { state, windowStart, windowEnd, announcedAt, announcedBy, hits, checked, lastRelease, nextCheckAt } = outlook
  const days = outlook.interval == null ? null : Math.max(1, Math.round(outlook.interval))
  const usually = days == null ? null : plural(days, { one: 'Usually every day.', other: 'Usually every # days.' })
  const range = windowStart && windowEnd ? formatDayRange(windowStart, windowEnd) : null
  const last = lastRelease ? relativeTime(lastRelease) : null
  const level = confidenceLevel(outlook.confidence)
  const showsWindow = (state === 'Expected' || state === 'Late') && range
  const announced = announcedAt ? formatWeekdayDateTime(announcedAt) : null
  const nextDue = nextCheckAt != null && new Date(nextCheckAt).getTime() <= Date.now()
  const next = nextCheckAt && !nextDue ? relativeTime(nextCheckAt) : null

  if (idleReason === 'finished' && !expectsMore(outlook)) {
    return (
      <Stack gap={6} className="release-outlook">
        <PanelTitle>
          <Trans>Release</Trans>
        </PanelTitle>
        <Text size="sm">
          <Trans>Finished, nothing more to come.</Trans>
        </Text>
      </Stack>
    )
  }

  return (
    <Stack gap={6} className="release-outlook">
      <Group justify="space-between" align="baseline" wrap="nowrap" className="panel-title-row">
        <PanelTitle>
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

      {announced && announcedBy && (
        <Group gap={6} wrap="nowrap" className="release-announced">
          <IconCalendarEvent size={16} aria-hidden />
          <Text size="sm" fw={600}>
            <Trans>
              {announcedBy} has it scheduled for {announced}
            </Trans>
          </Text>
        </Group>
      )}

      <Text size="sm">
        {state === 'Expected' && range ? (
          <Trans>Likely {range}</Trans>
        ) : state === 'Late' && range ? (
          <Trans>Later than expected. Maki guessed {range}.</Trans>
        ) : state === 'Stalled' ? (
          <Trans>Quiet for longer than its usual rhythm, so there is no estimate.</Trans>
        ) : state === 'Irregular' ? (
          <Trans>Releases too irregularly to estimate.</Trans>
        ) : (
          <Trans>Not enough release history for an estimate yet.</Trans>
        )}
      </Text>

      {(usually || last) && (
        <Text size="xs" c="var(--ink-3)">
          {usually}
          {usually && last && ' '}
          {last && <Trans>Last chapter {last}.</Trans>}
        </Text>
      )}

      <Text size="xs" c="var(--ink-3)">
        {outlook.refreshing ? (
          <>
            {renderLabel(REFRESH_TIER_TEXT[outlook.refreshTier])}
            {' '}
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
    </Stack>
  )
}
