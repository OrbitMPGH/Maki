import { memo, useRef } from 'react'
import { Badge, Text } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { chapterRangeInline, chapterRangeLabel, isAdjusted, type SeriesRequest } from '../../api/requests'
import { TYPE_LABELS } from '../../components/CatalogueFilters'
import { ContentRatingChip } from '../../components/ContentRatingChip'
import { isMatureRating } from '../../components/series/heroViews'
import { Menu } from '../../components/ui/Menu'
import { MetaList } from '../../components/ui/MetaList'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { Panel } from '../../components/ui/Panel'
import { seriesStatusVisual } from '../../components/ui/status'
import { Thumb } from '../../components/ui/Thumb'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import { IconPencil, IconTrash } from '../../lib/icons'
import { formatList } from '../../lib/listFormat'
import type { Answer } from './decide'
import { DecidePanel, type DecidePanelHandle } from './DecidePanel'
import { FoldedText } from './FoldedText'

/** Faces that fit beside the names. */
const FACES = 3

/** A request with everything it takes to decide on it, and the answers filled in beside it. */
export const DecideCard = memo(function DecideCard({
  request: r,
  missing,
  folded,
  pointed,
  onHold,
  onAnswer,
  onRemove,
}: {
  request: SeriesRequest
  /** Chapters a yes would queue. Undefined until it is known, and for a series that isn't here. */
  missing: number | undefined
  /** The synopsis starts closed, so more cards fit. */
  folded: boolean
  /** A notification led here. */
  pointed: boolean
  /** An answer is on its way to the server, or came back as an error. */
  onHold: (id: number, held: boolean) => void
  onAnswer: (answer: Answer, focusWasHere: boolean) => void
  onRemove: (request: SeriesRequest) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const card = useRef<HTMLDivElement>(null)
  const panel = useRef<DecidePanelHandle>(null)
  const { title, editedBy } = r
  const askedFor = chapterRangeInline(r.originalChapterStart, r.originalChapterEnd)
  const names = formatList(r.people.map((person) => person.name))
  const notes = r.people.filter((person) => person.note)
  const range = chapterRangeLabel(r.chapterStart, r.chapterEnd)
  const here = r.seriesId !== null
  const type = r.type ? (TYPE_LABELS[r.type] ? renderLabel(TYPE_LABELS[r.type]) : r.type) : null
  const status = r.publicationStatus && r.publicationStatus !== 'Unknown' ? r.publicationStatus : null

  const name = (
    <h2 className="requests-card-title">
      {here ? (
        <Link to={`/series/${r.seriesId}`} className="requests-card-link">
          {title}
        </Link>
      ) : (
        title
      )}
    </h2>
  )

  return (
    <Panel
      ref={card}
      p="md"
      className="requests-card"
      data-reflow={`request:${r.id}`}
      data-request={r.id}
      data-reflow-back={pointed ? 'row' : undefined}
    >
      <Thumb src={r.coverUrl} size="lg" aria-hidden className="requests-card-cover" data-series-cover={r.seriesId ?? undefined} />
      <div className="requests-card-text">
        <div className="requests-card-top">
          <div className="requests-card-head">
            {name}
            {r.status === 'Pending' && (
              <Menu position="bottom-end" withinPortal sheetTitle={title}>
                <Menu.Target>
                  <OverflowButton aria-label={t`More actions for ${title}`} />
                </Menu.Target>
                <Menu.Dropdown>
                  <Menu.Item leftSection={<IconPencil size={16} />} onClick={() => panel.current?.openRange()}>
                    <Trans>Change the chapter range</Trans>
                  </Menu.Item>
                  <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => onRemove(r)}>
                    <Trans>Delete request</Trans>
                  </Menu.Item>
                </Menu.Dropdown>
              </Menu>
            )}
          </div>
          <MetaList
            className="requests-card-meta"
            items={
              here
                ? [
                    t`In your library`,
                    range,
                    missing === undefined ? null : missing === 0 ? (
                      <Trans key="missing">None of them missing</Trans>
                    ) : (
                      <Trans key="missing">{formatNumber(missing)} of them missing</Trans>
                    ),
                  ]
                : [
                    type,
                    r.year,
                    r.chapterCount ? (
                      <Plural key="chapters" value={r.chapterCount} one="# chapter" other="# chapters" />
                    ) : null,
                    status && renderLabel(seriesStatusVisual(status).label),
                    isMatureRating(r.contentRating) && <ContentRatingChip key="rating" rating={r.contentRating} />,
                  ]
            }
          />
        </div>

        <div className="requests-asked" data-noted={notes.length > 0 || undefined}>
          <span className="requests-faces" aria-hidden>
            {r.people.slice(0, FACES).map((person) => (
              <span key={person.id} className="requests-face">
                {person.name.charAt(0).toUpperCase()}
              </span>
            ))}
          </span>
          <div className="requests-asked-text">
            <div className="requests-asked-line">
              <span>
                <Trans context="request byline">
                  <b>{names}</b>, <TimeAgo value={r.created} />
                </Trans>
              </span>
              {r.returnsAt && (
                <Badge size="sm" variant="light" color="var(--warn)">
                  <Trans>Back again</Trans>
                </Badge>
              )}
            </div>
            {isAdjusted(r) && (
              <Text size="xs" c="var(--ink-3)">
                {editedBy ? (
                  <Trans>
                    Adjusted by {editedBy}, asked for {askedFor}
                  </Trans>
                ) : (
                  <Trans>Adjusted, asked for {askedFor}</Trans>
                )}
              </Text>
            )}
            {notes.map((person) => (
              <div key={person.id}>
                {r.people.length > 1 && <div className="requests-note-by">{person.name}</div>}
                <FoldedText className="requests-note" text={person.note!} lines={4} name={t`Note`} />
              </div>
            ))}
          </div>
        </div>

        {r.synopsis && (
          <FoldedText className="requests-synopsis" text={r.synopsis} lines={2} name={t`Synopsis`} closed={folded} />
        )}
      </div>
      <DecidePanel ref={panel} card={card} request={r} names={names} missing={missing} onHold={onHold} onAnswer={onAnswer} />
    </Panel>
  )
})
