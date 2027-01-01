import { useContext } from 'react'
import { Button } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { queueRunText } from '../../api/queue'
import type { QueueFinishedDto } from '../../api/queueSeries'
import { confidenceLevel, type UpcomingSeriesDto } from '../../api/releases'
import { warmReaderCredits } from '../../api/reader'
import { CONFIDENCE_LABEL } from '../../components/releases/outlookText'
import { Panel } from '../../components/ui/Panel'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { WorkColumnsContext } from '../../components/ui/WorkColumns'
import { formatDayRange, formatWeekdayDate } from '../../format'
import { useLabel } from '../../i18n-context'
import { IconBook, IconCalendarEvent, IconCircleCheck } from '../../lib/icons'

/** Opens the series' first unread chapter. */
export function ReadButton({ chapterId, seriesTitle }: { chapterId: number; seriesTitle: string }) {
  const { t } = useLingui()
  return (
    <Button
      component={Link}
      to={`/read/${chapterId}`}
      size="compact-sm"
      variant="light"
      leftSection={<IconBook size={16} />}
      aria-label={t`Read ${seriesTitle}`}
      onPointerEnter={() => warmReaderCredits(chapterId)}
      onFocus={() => warmReaderCredits(chapterId)}
    >
      <Trans context="open to read">Read</Trans>
    </Button>
  )
}

/** The last series that got something, for reading it now. Below the history, on a narrow page, it would only repeat it. */
export function JustFinished({ finished, onAll }: { finished: QueueFinishedDto[]; onAll: () => void }) {
  const { t } = useLingui()
  const { beside } = useContext(WorkColumnsContext)
  if (!beside) return null
  return (
    <>
      <SectionHeader
        icon={IconCircleCheck}
        title={t`Just finished`}
        action={
          <Button variant="subtle" size="compact-sm" onClick={onAll}>
            <Trans>All history</Trans>
          </Button>
        }
      />
      <Panel p={0} className="queue-side-list">
        {finished.map((item) => (
          <SeriesLine
            key={item.seriesId}
            seriesId={item.seriesId}
            title={item.title}
            titleLines={1}
            coverUrl={item.coverUrl}
            meta={[queueRunText(item)]}
            keep={<TimeAgo value={item.finishedAt} />}
            end={item.readChapterId !== null && <ReadButton chapterId={item.readChapterId} seriesTitle={item.title} />}
          />
        ))}
      </Panel>
    </>
  )
}

/** The soonest few of Upcoming. Spans, because a day would promise more than Maki knows. */
export function ExpectedThisWeek({ expected, onAll, wide }: { expected: UpcomingSeriesDto[]; onAll: () => void; wide?: boolean }) {
  const { t } = useLingui()
  const lines = expected.map((item) => (
    <SeriesLine key={item.seriesId} seriesId={item.seriesId} title={item.title} titleLines={1} coverUrl={item.coverUrl}>
      <When item={item} />
    </SeriesLine>
  ))
  return (
    <>
      <SectionHeader
        icon={IconCalendarEvent}
        title={t`Expected this week`}
        action={
          <Button variant="subtle" size="compact-sm" onClick={onAll}>
            <Trans>See Upcoming</Trans>
          </Button>
        }
      />
      {wide ? (
        <div className="queue-expected">
          {lines.map((line) => (
            <Panel key={line.key} p="sm">
              {line}
            </Panel>
          ))}
        </div>
      ) : (
        <Panel p={0} className="queue-side-list">
          {lines}
        </Panel>
      )}
    </>
  )
}

/** The same bar and diamond as on Upcoming, so a guess never looks as sure as an announcement. */
function When({ item: { outlook } }: { item: UpcomingSeriesDto }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  if (outlook.announcedAt) {
    const day = formatWeekdayDate(outlook.announcedAt)
    return (
      <span className="upcoming-legend-item queue-when">
        <span className="upcoming-announced" />
        {t`Announced for ${day}`}
      </span>
    )
  }
  if (!outlook.windowStart || !outlook.windowEnd) return null
  const level = confidenceLevel(outlook.confidence)
  return (
    <span className="upcoming-legend-item queue-when" data-tip={renderLabel(CONFIDENCE_LABEL[level])}>
      <span className="upcoming-bar" data-level={level} />
      {formatDayRange(outlook.windowStart, outlook.windowEnd)}
    </span>
  )
}
