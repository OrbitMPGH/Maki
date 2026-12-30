import type { ReactNode } from 'react'
import { ActionIcon, Badge, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { chapterRangeInline, chapterRangeLabel, type SeriesRequest } from '../../api/requests'
import { Menu } from '../../components/ui/Menu'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { Panel } from '../../components/ui/Panel'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { Tooltip } from '../../components/ui/Tooltip'
import { useLabel } from '../../i18n-context'
import { IconExternalLink } from '../../lib/icons'

const STATUS_COLOR: Record<SeriesRequest['status'], string> = {
  Pending: 'var(--warn)',
  Processing: 'var(--info)',
  Approved: 'var(--ok)',
  Rejected: 'var(--danger)',
}

/** Descriptors, not strings: this table is built once, when the module loads. */
const STATUS_LABEL: Record<SeriesRequest['status'], MessageDescriptor> = {
  Pending: msg`Pending`,
  Processing: msg`Approval in progress`,
  Approved: msg`Approved`,
  Rejected: msg`Rejected`,
}

/** One request: what was asked for, by whom, and what came of it. */
export function RequestRow({
  request: r,
  showStatus,
  actions,
  menu,
  busy,
}: {
  request: SeriesRequest
  /** For a list that mixes open and answered requests. */
  showStatus: boolean
  actions?: ReactNode
  /** `Menu.Item`s. Without them the row has no menu. */
  menu?: ReactNode
  /** Something chosen in the menu is running. */
  busy?: boolean
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  // Named locals, because a placeholder Lingui numbers `{0}` tells a translator nothing.
  const askedFor = chapterRangeInline(r.originalChapterStart, r.originalChapterEnd)
  const { title, editedBy, resolvedBy, requestedBy, resolutionNote } = r
  const outcome =
    r.status === 'Processing' ? (
      resolutionNote
    ) : resolvedBy ? (
      r.status === 'Approved' ? (
        <Trans>Approved by {resolvedBy}</Trans>
      ) : (
        <Trans>Rejected by {resolvedBy}</Trans>
      )
    ) : (
      renderLabel(STATUS_LABEL[r.status])
    )
  const queued =
    r.queuedCount != null && r.status === 'Approved' ? (
      <Plural value={r.queuedCount} one="queued # chapter" other="queued # chapters" />
    ) : null
  const outcomeLine = queued ? (
    <Trans context="request outcome">
      {outcome}, {queued}
    </Trans>
  ) : (
    outcome
  )

  return (
    <Panel p="sm">
      <SeriesLine
        size="lg"
        className="requests-row"
        data-card="sm"
        seriesId={r.seriesId}
        title={r.title}
        coverUrl={r.coverUrl}
        metaLines="all"
        meta={[
          r.year,
          r.editedAt ? (
            <Text key="range" span inherit c="var(--ink)" fw={600}>
              {chapterRangeLabel(r.chapterStart, r.chapterEnd)}
            </Text>
          ) : (
            chapterRangeLabel(r.chapterStart, r.chapterEnd)
          ),
          <Trans key="byline" context="request byline">
            {requestedBy}, <TimeAgo value={r.created} />
          </Trans>,
        ]}
        pills={
          <>
            {/* The Pending tab and a resolved request's own line already say it. */}
            {(showStatus || r.status === 'Processing') && (
              <Badge size="sm" variant="light" color={STATUS_COLOR[r.status]}>
                {renderLabel(STATUS_LABEL[r.status])}
              </Badge>
            )}
            <Badge size="sm" variant="light" color="var(--neutral)">
              {r.kind === 'NewSeries' ? t`New series` : t`Chapters`}
            </Badge>
          </>
        }
        end={
          <>
            {actions && <div className="requests-row-actions">{actions}</div>}
            <div className="requests-row-more">
              {r.seriesId != null && (
                <Tooltip label={t`Open series`}>
                  <ActionIcon
                    component={Link}
                    to={`/series/${r.seriesId}`}
                    variant="subtle"
                    color="var(--neutral)"
                    aria-label={t`Open ${title}`}
                  >
                    <IconExternalLink size={17} />
                  </ActionIcon>
                </Tooltip>
              )}
              {menu && (
                <Menu position="bottom-end" withinPortal sheetTitle={title}>
                  <Menu.Target>
                    <OverflowButton aria-label={t`More actions for ${title}`} loading={busy} />
                  </Menu.Target>
                  <Menu.Dropdown>{menu}</Menu.Dropdown>
                </Menu>
              )}
            </div>
          </>
        }
      >
        {/* The admin's range is what will be queued, so it leads, but what was actually
            asked for has to stay visible, or a trimmed request reads as the requester's
            own. */}
        {r.editedAt && (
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

        {r.note && (
          <Text size="sm" mt={4} style={{ whiteSpace: 'pre-line' }}>
            {r.note}
          </Text>
        )}

        {r.status !== 'Pending' && (r.status !== 'Processing' || r.resolutionNote) && (
          <Text size="xs" c="var(--ink-3)" mt={4}>
            {resolutionNote && r.status !== 'Processing' ? (
              <Trans context="request outcome">
                {outcomeLine}. {resolutionNote}
              </Trans>
            ) : (
              outcomeLine
            )}
          </Text>
        )}
      </SeriesLine>
    </Panel>
  )
}
