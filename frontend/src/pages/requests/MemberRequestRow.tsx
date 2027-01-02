import type { MouseEvent, ReactNode } from 'react'
import { Button } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { chapterRangeInline, chapterRangeLabel, isAdjusted, type SeriesRequest } from '../../api/requests'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { chapterLabel, formatDate } from '../../format'
import { IconArchive, IconBook, IconClock, IconLock, IconX, type Icon } from '../../lib/icons'
import { isPlainPress, useOpenNextChapter } from '../stats/useOpenNextChapter'
import { RequestTrack } from './RequestTrack'
import { stageOf } from './track'

/** An answer that has no track: a no, a not yet, or a yes this person can't follow. */
function Answer({ icon: AnswerIcon, title, children }: { icon: Icon; title: string; children?: ReactNode }) {
  return (
    <div className="request-answer">
      <AnswerIcon size={16} aria-hidden />
      <div>
        <span className="request-answer-title">{title}</span>
        {children && <span className="request-answer-text">{children}</span>}
      </div>
    </div>
  )
}

/** Opens the chapter a request brought. Without a range it goes on where this person is in the series. */
function ReadButton({ request: r, ready }: { request: SeriesRequest; ready: boolean }) {
  const { t } = useLingui()
  const { openNext, waiting } = useOpenNextChapter()
  const { seriesId, firstChapterId, firstChapterNumber, title } = r
  if (seriesId == null || firstChapterId == null) return null
  const first = `/read/${firstChapterId}`
  const goOn = ready && r.chapterStart == null
  const label =
    goOn || firstChapterNumber == null
      ? t({ message: 'Read', context: 'open to read' })
      : t`Read ${chapterLabel(firstChapterNumber)}`

  // Looked up on the press: this list is older than the place somebody has read to since.
  const open = (e: MouseEvent) => {
    if (!goOn || !isPlainPress(e)) return
    e.preventDefault()
    void openNext(seriesId, first)
  }

  return (
    <Button
      component={Link}
      to={first}
      variant="light"
      size="sm"
      leftSection={<IconBook size={16} />}
      loading={waiting !== null}
      onClick={open}
      aria-label={`${label}, ${title}`}
    >
      {label}
    </Button>
  )
}

/** One request of a member: what they asked for, how far it is, and the one thing to do about it. */
export function MemberRequestRow({
  request: r,
  pointed,
  askAgain,
  onTakeBack,
  onAskAgain,
}: {
  request: SeriesRequest
  /** A notification led here. */
  pointed: boolean
  askAgain: boolean
  onTakeBack: (request: SeriesRequest) => void
  onAskAgain: (request: SeriesRequest) => void
}) {
  const { t } = useLingui()
  const stage = stageOf(r)
  const { title, editedBy, resolutionNote, returnsAt, chapterCount, others } = r
  const askedFor = chapterRangeInline(r.originalChapterStart, r.originalChapterEnd)
  const some = r.chapterStart != null || r.chapterEnd != null
  const back = returnsAt ? formatDate(returnsAt) : ''

  let state: ReactNode
  switch (stage) {
    case 'refused':
      state = (
        <Answer icon={IconX} title={t`Not this time`}>
          {resolutionNote}
        </Answer>
      )
      break
    case 'later':
      state = (
        <Answer icon={IconClock} title={t`Not yet`}>
          {resolutionNote ? `${resolutionNote} ` : null}
          <Trans>It comes up again on {back}.</Trans>
        </Answer>
      )
      break
    case 'hidden':
      state = (
        <Answer icon={IconLock} title={t`Approved`}>
          <Trans>It's in a folder you can't open. Ask an admin for access.</Trans>
        </Answer>
      )
      break
    case 'gone':
      state = <Answer icon={IconArchive} title={t`No longer in the library`} />
      break
    default:
      state = (
        <>
          <RequestTrack request={r} stage={stage} />
          {resolutionNote && <span className="request-answer-text">{resolutionNote}</span>}
        </>
      )
  }

  const waiting = stage === 'waiting' || stage === 'later'
  return (
    <li className="request-mine" data-reflow={`request:${r.id}`} data-reflow-back={pointed ? 'row' : undefined} data-request={r.id} data-stage={stage}>
      <SeriesLine
        size="lg"
        seriesId={stage === 'coming' || stage === 'ready' ? r.seriesId : null}
        title={title}
        coverUrl={r.coverUrl}
        metaLines="all"
        meta={[
          some || r.kind === 'Chapters' ? (
            chapterRangeLabel(r.chapterStart, r.chapterEnd)
          ) : chapterCount ? (
            <Plural key="chapters" value={chapterCount} one="# chapter" other="# chapters" />
          ) : null,
          <Trans key="asked" comment="When this person asked for a series, such as Asked 3h ago">
            Asked <TimeAgo value={r.created} />
          </Trans>,
          others > 0 && (
            <Plural
              key="others"
              value={others}
              one="You and # other"
              other="You and # others"
            />
          ),
        ]}
      >
        {isAdjusted(r) && (
          <span className="request-mine-more">
            {editedBy ? (
              <Trans>
                Adjusted by {editedBy}, asked for {askedFor}
              </Trans>
            ) : (
              <Trans>Adjusted, asked for {askedFor}</Trans>
            )}
          </span>
        )}
        {r.note && (
          <span className="request-mine-more" data-note>
            {r.note}
          </span>
        )}
      </SeriesLine>
      <div className="request-mine-state">{state}</div>
      <div className="request-mine-end">
        {waiting ? (
          <Button variant="subtle" size="sm" onClick={() => onTakeBack(r)} aria-label={t`Take back the request for ${title}`}>
            <Trans>Take back</Trans>
          </Button>
        ) : askAgain ? (
          <Button variant="subtle" size="sm" onClick={() => onAskAgain(r)} aria-label={t`Ask for ${title} again`}>
            <Trans>Ask again</Trans>
          </Button>
        ) : stage === 'coming' || stage === 'ready' ? (
          <ReadButton request={r} ready={stage === 'ready'} />
        ) : null}
      </div>
    </li>
  )
}
