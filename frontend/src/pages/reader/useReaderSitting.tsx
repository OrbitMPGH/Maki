import { useEffect, useMemo, useRef, type ReactNode } from 'react'
import { plural, t } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { askCatchUpLeft } from '../../api/home'
import type { ReaderManifest } from '../../api/reader'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { serverChapterLabel } from '../../format'
import { useConnectivity } from '../../lib/connectivity'
import {
  addReadingTime,
  askedOf,
  endSitting,
  enterChapter,
  finishChapter,
  getSitting,
  inSitting,
  keepSitting,
  leftIn,
  reconcileSitting,
  secondsOf,
  useSitting,
  type Sitting,
} from '../../lib/sitting'
import { lengthText, minutesOf } from '../../lib/sittingText'
import type { NextStop } from './useNextStop'
import { useReadingClock } from './useReadingClock'

/** More parts than this are too narrow to tell apart, so the bar is one piece. */
const MAX_PARTS = 8

interface Place {
  position: number
  total: number
  /** Chapters read of each series, with how many there are. */
  parts: { id: number; read: number; of: number }[]
}

function placeOf(sitting: Sitting, chapterId: number): Place {
  const index = sitting.series.findIndex((s) => s.chapters.some((c) => c.id === chapterId))
  const parts = sitting.series.map((s) => ({
    id: s.id,
    read: s.chapters.filter((c) => sitting.done.includes(c.id)).length,
    of: s.chapters.length,
  }))
  return { position: index + 1, total: sitting.series.length, parts }
}

function placeText({ position, total }: Place, minutes: number | null): string {
  if (minutes === null) return plural(total, { one: `${position} of # series`, other: `${position} of # series` })
  const length = lengthText(minutes)
  return plural(total, {
    one: `${position} of # series, about ${length} left`,
    other: `${position} of # series, about ${length} left`,
  })
}

/**
 * The reader's side of a sitting: which of its chapters is open, which are finished, the time spent, and
 * what the bars say about it. Does nothing in a chapter that isn't in one.
 */
export function useReaderSitting({
  manifest,
  chapterId,
  besideId,
  chapterOpen,
  page,
  atLastPage,
  finished,
  peeked,
  atEnd,
  paused,
  autoScrolling,
  incognito,
  ahead,
}: {
  manifest: ReaderManifest | undefined
  chapterId: number
  /** The other chapter of a joined strip. */
  besideId: number | null
  chapterOpen: boolean
  /** The furthest page on screen. */
  page: number
  /** The page on record is the last one, on the condition that completes the chapter. */
  atLastPage: boolean
  /** The end was reached and the chapter is written as read. */
  finished: boolean
  /** Opened at a page it was sent to, only to be looked at. */
  peeked: boolean
  atEnd: boolean
  /** Something covers the page, so nothing is being read. */
  paused: boolean
  autoScrolling: boolean
  incognito: boolean
  ahead: NextStop | null
}): { status: ReactNode; footStatus: ReactNode; stripNext: { hasNext: boolean; label: string | null } } {
  const { i18n } = useLingui()
  const { sitting } = useSitting()
  const offline = useConnectivity() === 'offline'
  // Looking back from the chapter below into one that is finished is still part of it.
  const lookingBack = besideId !== null && sitting?.current === besideId && sitting.done.includes(chapterId)
  const active = lookingBack || inSitting(sitting, chapterId)

  // Its own clock: the one that times the chapter gives its seconds away with every write.
  const timing = active && chapterOpen && !atEnd
  const clock = useReadingClock(timing, paused, autoScrolling)
  useEffect(() => {
    if (!timing) return
    const flush = () => addReadingTime(clock.take())
    window.addEventListener('pagehide', flush)
    return () => {
      window.removeEventListener('pagehide', flush)
      flush()
    }
  }, [timing, chapterId, incognito, clock])

  // The order of these matters: the time read so far is kept before incognito stops keeping it, and the
  // chapter on screen is entered again after the kept sitting has come back.
  useEffect(() => {
    if (!incognito) return
    keepSitting(false)
    return () => keepSitting(true)
  }, [incognito])
  useEffect(() => {
    if (chapterOpen) enterChapter(chapterId)
  }, [chapterOpen, chapterId, incognito])
  // Finished when the reader's own writes say so. One opened at its last page (a one-page chapter, or one
  // turned back into) has written nothing yet; leaving it forward finishes it, see `saveLeaving`.
  const opened = useRef<{ chapterId: number; page: number; moved: boolean } | null>(null)
  useEffect(() => {
    if (!chapterOpen) {
      opened.current = null
      return
    }
    if (opened.current?.chapterId !== chapterId) opened.current = { chapterId, page, moved: false }
    else if (opened.current.page !== page) opened.current.moved = true
    if (finished || (atLastPage && (opened.current.moved || (atEnd && !peeked)))) finishChapter(chapterId)
  }, [chapterOpen, chapterId, page, atLastPage, finished, atEnd, peeked, incognito])

  // A list read to its end is over once the reader is left.
  useEffect(
    () => () => {
      const { sitting: now } = getSitting()
      if (now && leftIn(now).length === 0) endSitting()
    },
    [],
  )

  // Asked when a chapter opens and again at its end, so what was read elsewhere or deleted meanwhile is
  // out of the list before the reader is sent there.
  useEffect(() => {
    if (!active || offline) return
    const { sitting: now } = getSitting()
    const asked = now ? askedOf(now, chapterId) : []
    if (asked.length === 0) return
    let stale = false
    askCatchUpLeft(asked)
      .then((answer) => {
        if (!stale) reconcileSitting(asked, answer)
      })
      .catch(() => {})
    return () => {
      stale = true
    }
  }, [active, offline, chapterId, atEnd])

  const place = useMemo(() => (sitting && active ? placeOf(sitting, chapterId) : null), [sitting, active, chapterId])
  const pageCount = chapterOpen ? (manifest?.pageCount ?? 0) : 0
  const seconds = useMemo(() => {
    if (!sitting || !active) return null
    const left = leftIn(sitting).flatMap((s) => s.chapters)
    return left.length === 0
      ? null
      : secondsOf(left.map((c) => (c.id === chapterId && pageCount > 0 ? { ...c, page: Math.min(page, pageCount), pageCount } : c)))
  }, [sitting, active, chapterId, page, pageCount])
  const minutes = seconds === null ? null : minutesOf(seconds)

  // The bars are drawn again for a new object, so these stay the same one until the words change.
  const locale = i18n.locale
  const { status, footStatus } = useMemo(() => {
    if (!place) return { status: null, footStatus: null }
    const text = placeText(place, minutes)
    const parts =
      place.parts.length <= MAX_PARTS
        ? place.parts
        : [{ id: 0, read: place.parts.reduce((n, p) => n + p.read, 0), of: place.parts.reduce((n, p) => n + p.of, 0) }]
    return {
      status: (
        <span className="reader-sitting">
          <span className="reader-sitting-text">{text}</span>
          <span className="reader-sitting-parts" aria-hidden>
            {parts.map((part) => (
              <ProgressBar key={part.id} kind="read" value={part.read} max={part.of} size={4} />
            ))}
          </span>
        </span>
      ),
      footStatus: <span className="reader-sitting-foot">{text}</span>,
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [place, minutes, locale])

  // Pulled past its end, the strip opens the end screen: with another series next, and at the end of the sitting.
  const own = ahead?.label ? serverChapterLabel(ahead.label) : null
  const nextTitle = ahead?.seriesTitle ?? ''
  const label = ahead ? (ahead.sameSeries ? own : own ? t`${nextTitle}, ${own}` : nextTitle) : null
  const goesOn = ahead === null && active && manifest?.nextChapterId != null
  return {
    status,
    footStatus,
    stripNext: { hasNext: ahead !== null || goesOn, label: goesOn ? t`The end of this sitting` : label },
  }
}
