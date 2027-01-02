import { memo } from 'react'
import { Badge, Text } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { chapterRangeInline, chapterRangeLabel, isAdjusted, type SeriesRequest } from '../../api/requests'
import { Menu } from '../../components/ui/Menu'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { Panel } from '../../components/ui/Panel'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { formatDate, formatNumber } from '../../format'
import { IconArrowBackUp, IconTrash } from '../../lib/icons'
import { formatList } from '../../lib/listFormat'

/** An answered request: how far it is, or how it ended. */
export const AnsweredRow = memo(function AnsweredRow({
  request: r,
  onItsWay,
  pointed,
  busy,
  onDecideNow,
  onRemove,
}: {
  request: SeriesRequest
  onItsWay: boolean
  /** A notification led here. */
  pointed: boolean
  busy: boolean
  onDecideNow: (request: SeriesRequest) => void
  onRemove: (request: SeriesRequest) => void
}) {
  const { t } = useLingui()
  const { title, resolvedBy, editedBy } = r
  const names = formatList(r.people.map((person) => person.name))
  const askedFor = chapterRangeInline(r.originalChapterStart, r.originalChapterEnd)
  const kept = r.status === 'Pending'
  const have = r.have ?? 0
  const wanted = r.wanted ?? 0
  const back = r.returnsAt ? formatDate(r.returnsAt) : null

  const outcome = kept ? (
    <Trans>Back on {back}</Trans>
  ) : !resolvedBy ? null : onItsWay ? (
    <Trans>Approved by {resolvedBy}</Trans>
  ) : (
    <Trans context="request answered">By {resolvedBy}</Trans>
  )
  const queued =
    r.queuedCount != null && r.status === 'Approved' ? (
      <Plural value={r.queuedCount} one="queued # chapter" other="queued # chapters" />
    ) : null

  return (
    <Panel p="sm" data-reflow={`request:${r.id}`} data-request={r.id} data-reflow-back={pointed ? 'row' : undefined} className="requests-answered">
      <SeriesLine
        size="lg"
        data-card="sm"
        seriesId={r.seriesId}
        title={title}
        coverUrl={r.coverUrl}
        metaLines="all"
        meta={[
          r.year,
          chapterRangeLabel(r.chapterStart, r.chapterEnd),
          <Trans key="byline" context="request byline">
            {names}, <TimeAgo value={r.created} />
          </Trans>,
        ]}
        beside={
          kept ? (
            <Badge size="sm" variant="light" color="var(--neutral)">
              <Trans>Later</Trans>
            </Badge>
          ) : r.status === 'Rejected' ? (
            <Badge size="sm" variant="light" color="var(--danger)">
              <Trans>Rejected</Trans>
            </Badge>
          ) : (
            !onItsWay && (
              <Badge size="sm" variant="light" color="var(--ok)">
                <Trans>Approved</Trans>
              </Badge>
            )
          )
        }
        end={
          <Menu position="bottom-end" withinPortal sheetTitle={title}>
            <Menu.Target>
              <OverflowButton aria-label={t`More actions for ${title}`} loading={busy} data-reflow-focus />
            </Menu.Target>
            <Menu.Dropdown>
              {kept && (
                <Menu.Item leftSection={<IconArrowBackUp size={16} />} onClick={() => onDecideNow(r)}>
                  <Trans>Decide now</Trans>
                </Menu.Item>
              )}
              <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => onRemove(r)}>
                <Trans>Delete request</Trans>
              </Menu.Item>
            </Menu.Dropdown>
          </Menu>
        }
      >
        {onItsWay && (
          <div className="requests-way">
            {wanted > 0 ? (
              <>
                <ProgressBar kind="working" moving={(r.waiting ?? 0) > 0} value={have} max={wanted} />
                <span className="tnum">
                  <Trans>
                    {formatNumber(have)} of {formatNumber(wanted)} chapters here
                  </Trans>
                </span>
              </>
            ) : (
              <Trans>No source has listed a chapter yet</Trans>
            )}
          </div>
        )}
        {isAdjusted(r) && (
          <Text size="xs" c="var(--ink-3)" mt={2}>
            {editedBy ? (
              <Trans>
                Adjusted by {editedBy}, asked for {askedFor}
              </Trans>
            ) : (
              <Trans>Adjusted, asked for {askedFor}</Trans>
            )}
          </Text>
        )}
        {(outcome || queued) && (
          <Text size="xs" c="var(--ink-3)" mt={4}>
            {outcome && queued ? (
              <Trans context="request outcome">
                {outcome}, {queued}
              </Trans>
            ) : (
              (outcome ?? queued)
            )}
          </Text>
        )}
        {r.resolutionNote && (
          <Text size="sm" mt={2} className="requests-reply">
            {r.resolutionNote}
          </Text>
        )}
      </SeriesLine>
    </Panel>
  )
})
