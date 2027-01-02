import '../../styles/reader'
import { Button, Group } from '@mantine/core'
import { IconAlertTriangle, IconArrowLeft, IconArrowRight, IconCircleCheck, IconNote } from '../../lib/icons'
import { type CSSProperties, type ReactNode, useEffect, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { Plural, Trans } from '@lingui/react/macro'
import { useReaderEnding, type ReaderManifest } from '../../api/reader'
import { useDismissCompleteHint, useSeriesQueue } from '../../api/hooks'
import { useChangeReadingStatus } from '../../components/series/ReadingStatus'
import { useChapterNotes } from '../../api/notes'
import NoteBody from '../../components/notes/NoteBody'
import { useAuthorLabel } from '../../components/notes/useAuthorLabel'
import { formatDateTime, formatReadingTime, serverChapterLabel } from '../../format'
import { useCoverColour } from '../../lib/coverTint'
import ChapterEndDownloads from './ChapterEndDownloads'
import ChapterEndOutlook from './ChapterEndOutlook'
import ChapterEndRating from './ChapterEndRating'
import ChapterEndSitting from './ChapterEndSitting'
import { activeDownloads, caughtUpHere, seriesFinishedHere, seriesSecondsLeft } from './endScreen'
import { useNextStop, useOwnNextStop } from './useNextStop'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { inSitting, useSitting } from '../../lib/sitting'

/**
 * Every chapter the reader kept is read and the series has ended, and only chapters the reader switched
 * off are unread. Shown under "You finished the series" too: the read mark can reach the last chapter
 * while a switched-off one below it keeps the series from completing. The server never asks while
 * another chapter is expected.
 */
function ChapterEndComplete({ seriesId, leftOut }: { seriesId: number; leftOut: number }) {
  const changeStatus = useChangeReadingStatus()
  const dismiss = useDismissCompleteHint()
  const [answered, setAnswered] = useState(false)
  if (answered) return null
  return (
    <div className="reader-end-complete">
      <span className="reader-end-note">
        {leftOut > 0 ? (
          <Plural
            value={leftOut}
            one="You've read every chapter you kept. # chapter was left out. Done with this series?"
            other="You've read every chapter you kept. # chapters were left out. Done with this series?"
          />
        ) : (
          <Trans>You've read every chapter. Done with this series?</Trans>
        )}
      </span>
      <Group gap="xs" mt="xs">
        <Button
          size="compact-sm"
          variant="light"
          leftSection={<IconCircleCheck size={16} />}
          onClick={() => {
            setAnswered(true)
            changeStatus(seriesId, 'Completed')
          }}
        >
          <Trans>Mark completed</Trans>
        </Button>
        <Button
          size="compact-sm"
          variant="subtle"
          color="gray"
          className="reader-end-quiet"
          onClick={() => {
            setAnswered(true)
            dismiss.mutate(seriesId)
          }}
        >
          <Trans>Not yet</Trans>
        </Button>
      </Group>
    </div>
  )
}

/**
 * The newest two shared notes, or a way to leave the first one. Nothing while the list is unavailable,
 * except on a chapter the manifest says has no notes, whose answer is known before the list loads.
 */
function ChapterEndNotes({
  chapterId,
  noteCount,
  onOpenNotes,
}: {
  chapterId: number
  noteCount: number
  onOpenNotes: () => void
}) {
  const { data, isError } = useChapterNotes(chapterId)
  const authorLabel = useAuthorLabel()
  const shared = data
    ? data.filter((n) => n.visibility === 'shared' && n.deleted === null)
    : noteCount === 0 && !isError
      ? []
      : null
  if (!shared) return null
  const count = shared.length
  const newest = shared.slice(-2).reverse()
  return (
    <div className="reader-end-notes">
      {count > 0 ? (
        <>
          <span className="reader-end-eyebrow">
            <Trans>Notes</Trans>
          </span>
          {newest.map((note) => {
            const who = authorLabel(note)
            return (
              <div key={note.id} className="reader-end-note-item">
                <span className="reader-end-note-head">
                  {who} <time dateTime={note.createdAt}>{formatDateTime(note.createdAt)}</time>
                </span>
                <div className="reader-end-note-text">
                  <NoteBody text={note.body} />
                </div>
              </div>
            )
          })}
          <Button
            variant="subtle"
            color="gray"
            size="compact-sm"
            className="reader-end-quiet"
            leftSection={<IconNote size={16} />}
            onClick={onOpenNotes}
          >
            <Plural value={count} one="Show all # note" other="Show all # notes" />
          </Button>
        </>
      ) : (
        <Button
          variant="subtle"
          color="gray"
          size="compact-sm"
          className="reader-end-quiet"
          leftSection={<IconNote size={16} />}
          onClick={onOpenNotes}
        >
          <Trans>Add a note</Trans>
        </Button>
      )}
    </div>
  )
}

/**
 * Shown when a page turn runs off the last page and auto-advance is off, the next chapter on disk
 * skips some, or there is nothing to advance to. Names what comes next, so the second press is a
 * choice made knowing where it goes.
 */
export default function ChapterEnd({
  manifest,
  readingCounted,
  rtl,
  early = false,
  onNext,
  onStay,
  onOpenNotes,
  ratingPrompt,
  leaving = false,
}: {
  manifest: ReaderManifest
  readingCounted: boolean
  rtl: boolean
  /** Opened from the toolbar before the last page, where Escape goes back to the page. */
  early?: boolean
  /** Takes the chapter to open, which is the live next one when it arrived after the manifest. */
  onNext: (chapterId: number) => void
  onStay: () => void
  onOpenNotes: () => void
  /** The "how is it so far?" line, when a checkpoint is waiting. */
  ratingPrompt?: ReactNode
  /** True while fading back out to the page after "Stay here" or stepping back. */
  leaving?: boolean
}) {
  // Read live, so a chapter that finishes downloading while this is up shows as the next one. The
  // manifest stays as it was when the chapter opened; this overlays what has moved since.
  const { data: ending } = useReaderEnding(manifest.seriesId, manifest.chapterId)
  const live = ending ?? manifest
  const { seriesChapterCount } = live
  const next = useNextStop(manifest, ending)
  const own = useOwnNextStop(manifest, ending)
  const { sitting } = useSitting()
  // In a sitting the next series takes the next chapter's place, and so does the end of the list. All that
  // is said about the finished chapter goes by its own series.
  const planned = inSitting(sitting, manifest.chapterId) && (next === null || !next.sameSeries)
  const nextCover = planned && next ? next.coverUrl : null
  const nextChapterLabel = next?.label ? serverChapterLabel(next.label) : null
  const chapterLabel = serverChapterLabel(manifest.label)
  // The ending's read count already includes this chapter once its completing write has landed.
  const readCount = Math.min(
    seriesChapterCount,
    live.seriesReadCount + (readingCounted && !ending?.completed ? 1 : 0),
  )
  const unread = Math.max(0, seriesChapterCount - readCount)
  const pending = Math.max(0, live.seriesWantedCount - seriesChapterCount)
  const gap = next?.skips ?? null
  const [gapFrom, gapTo] = gap ?? [0, 0]
  const hasNext = (planned ? own : next) !== null
  const finished = seriesFinishedHere(manifest, ending, readingCounted)
  const askRating = finished && ending != null && ending.rating == null && !ending.rateHintDismissed
  // Once asked, the line stays: rating refetches the ending with a rating, and the answer it shows
  // (the nudges, Break it down) has to outlive that.
  const [askedRating, setAskedRating] = useState(false)
  if (askRating && !askedRating) setAskedRating(true)
  const timeLeft =
    finished || caughtUpHere(unread, seriesChapterCount, live.seriesWantedCount)
      ? null
      : seriesSecondsLeft(manifest.readingPace, readCount)
  const timeLeftText = timeLeft != null ? formatReadingTime(timeLeft) : ''
  const queue = useSeriesQueue(manifest.seriesId, !hasNext && pending > 0)
  const downloads = activeDownloads(queue.data?.items ?? [])
  const downloading = downloads.working.length + downloads.waiting.length > 0
  const forwardKey = rtl ? '←' : '→'
  // Focus lands on the heading, not a button: Space activates a button on key-up, so a button focused
  // by the very page turn that opened this screen would take that key-up as a click.
  const root = useRef<HTMLDivElement>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => {
    if (!leaving) {
      heading.current?.focus()
      return
    }
    const active = document.activeElement
    if (active instanceof HTMLElement && root.current?.contains(active)) active.blur()
  }, [leaving])

  const tint = useCoverColour(nextCover ?? manifest.seriesCoverUrl)

  return (
    <div
      ref={root}
      className="reader-end"
      data-tint={tint ? '' : undefined}
      data-leaving={leaving || undefined}
      aria-hidden={leaving || undefined}
      inert={leaving || undefined}
      style={tint ? ({ '--reader-end-tint': tint } as CSSProperties) : undefined}
    >
      <div className="reader-end-body">
        <div className="reader-end-top">
          <div className="reader-end-finished">
            {/* One picture: with another series next, that one's cover stands beside its name below. */}
            {manifest.seriesCoverUrl && !nextCover && (
              <img className="reader-end-cover" src={manifest.seriesCoverUrl} alt="" />
            )}
            <div className="reader-end-heading">
              {!hasNext && !(planned && !next && !finished && unread === 0 && sitting?.whole) && (
                <span className="reader-end-eyebrow">
                  {finished ? (
                    <Trans>You finished the series</Trans>
                  ) : unread === 0 ? (
                    <Trans>You're caught up</Trans>
                  ) : (
                    <Trans>Last chapter on disk</Trans>
                  )}
                </span>
              )}
              <h1 ref={heading} tabIndex={-1} className="reader-end-title" style={{ outline: 'none' }}>
                {chapterLabel}
              </h1>
              <span className="reader-end-series">{manifest.seriesTitle}</span>
              {seriesChapterCount > 0 && (
                <div className="reader-end-meter">
                  <ProgressBar kind="read" value={readCount} max={seriesChapterCount} size={4} className="reader-end-meter-track" />
                  <span>
                    <Trans>
                      {readCount} of {seriesChapterCount} read
                    </Trans>
                  </span>
                </div>
              )}
              {timeLeft != null && (
                <span className="reader-end-timeleft">
                  <Trans>About {timeLeftText} left in the series</Trans>
                </span>
              )}
            </div>
          </div>
          {/* Under the cover and heading rather than in the heading, so the cover keeps its foot on
              the progress line instead of hanging below a taller block. */}
          {finished ? (askRating || askedRating) && <ChapterEndRating seriesId={manifest.seriesId} soFar={ending?.provisionalRating ?? null} /> : ratingPrompt}
        </div>

        {next && !planned ? (
          <div className="reader-end-next">
            <span className="reader-end-next-label">{nextChapterLabel}</span>
            {gap && (
              <span className="reader-end-gap">
                <IconAlertTriangle size={18} aria-hidden />
                <span>
                  {gapFrom === gapTo ? (
                    <Trans>Chapter {gapFrom} isn't downloaded, so this skips it.</Trans>
                  ) : (
                    <Trans>
                      Chapters {gapFrom} to {gapTo} aren't downloaded, so this skips them.
                    </Trans>
                  )}
                </span>
              </span>
            )}
            <Group gap="xs" mt="md">
              <Button onClick={() => onNext(next.chapterId)} rightSection={<IconArrowRight size={16} />}>
                {nextChapterLabel ? <Trans>Read {nextChapterLabel}</Trans> : <Trans>Next chapter</Trans>}
              </Button>
              {gap && (
                <Button
                  component={Link}
                  to={`/series/${manifest.seriesId}`}
                  variant="subtle"
                  color="gray"
                  className="reader-end-quiet"
                >
                  <Trans>Back to series</Trans>
                </Button>
              )}
              <Button variant="subtle" color="gray" className="reader-end-quiet" onClick={onStay}>
                <Trans>Stay here</Trans>
              </Button>
            </Group>
            <span className="reader-end-hint">
              {early ? (
                <Trans>{forwardKey} or Space opens it, Esc goes back to the page.</Trans>
              ) : (
                <Trans>{forwardKey} or Space opens it, Esc goes back to the series.</Trans>
              )}
            </span>
          </div>
        ) : hasNext ? null : (
          <div className={planned ? 'reader-end-own' : 'reader-end-next'}>
            {downloading ? (
              <ChapterEndDownloads items={queue.data?.items ?? []} />
            ) : (
              !finished &&
              (pending > 0 || unread > 0) && (
                <span className="reader-end-note">
                  {pending > 0 ? (
                    <Plural
                      value={pending}
                      one="# more chapter is wanted. It shows up here once it downloads."
                      other="# more chapters are wanted. They show up here once they download."
                    />
                  ) : (
                    <Plural
                      value={unread}
                      one="# earlier chapter is still unread."
                      other="# earlier chapters are still unread."
                    />
                  )}
                </span>
              )
            )}
            {!finished && !downloading && unread === 0 && pending === 0 && (
              <ChapterEndOutlook seriesId={manifest.seriesId} />
            )}
            {!downloading && unread === 0 && pending === 0 && ending?.leftOutToComplete != null && (
              <ChapterEndComplete seriesId={manifest.seriesId} leftOut={ending.leftOutToComplete} />
            )}
            {!planned && (
              <Group gap="xs" mt="md">
                <Button component={Link} to={`/series/${manifest.seriesId}`} leftSection={<IconArrowLeft size={16} />}>
                  <Trans>Back to series</Trans>
                </Button>
                <Button variant="subtle" color="gray" className="reader-end-quiet" onClick={onStay}>
                  <Trans>Stay here</Trans>
                </Button>
              </Group>
            )}
          </div>
        )}
        {planned && (
          <ChapterEndSitting
            seriesTitle={manifest.seriesTitle}
            next={next}
            own={own}
            rtl={rtl}
            early={early}
            leaving={leaving}
            onNext={onNext}
            onStay={onStay}
          />
        )}

        <ChapterEndNotes chapterId={manifest.chapterId} noteCount={manifest.noteCount ?? 0} onOpenNotes={onOpenNotes} />
      </div>
    </div>
  )
}
