import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { seriesChapterSummaryKey } from '../../api/bundles'
import { seriesDetailKey } from '../../api/hooks'
import { readerContinueKey } from '../../api/reader'
import type { SeriesEnding } from '../../api/types'
import { hopMark } from '../../components/series/hopMark'
import type { ReadingFoot, ReadingShown } from '../../components/series/readingShown'
import { reduceMotion } from '../../lib/a11yPrefs'
import { pacedMs } from '../../lib/motion'
import { rememberShown, useReturn, type Shown } from '../../lib/shownProgress'

/** The page has opened and stands before anything on it moves. */
const SETTLE_MS = 250
/** Nothing changed by now, and nothing is being asked: it was only opened and closed. */
const UNCHANGED_MS = 3000

/** The moment of a finished series, in seconds: the tick, the panel's rows, the question under the tabs, all at rest. */
const FINISH = [0.3, 0.38, 0.7, 1.7] as const
/** A chapter further: until the lit part of the bar has faded. */
const STEP = 1.2

type ContinueAt = { chapterId: number; page: number } | null
type Names = { readName: string; nextChapter: string | null; foot: ReadingFoot }

interface Live extends Names {
  seriesId: number
  /** The series and where to go on in it are both known. */
  ready: boolean
  /** Null without read tracking. */
  read: number | null
  readable: number
  continueAt: ContinueAt
  ending: SeriesEnding | null
}

interface Before extends Names {
  from: Shown
  continueAt: ContinueAt
  ending: SeriesEnding | null
}

/** The ending the page showed with those numbers. One that has only just arrived waits for its moment. */
function endingBefore({ ending, from }: Before): SeriesEnding | null {
  if (ending?.state === 'again') return ending.reread && { ...ending, reread: { ...ending.reread, read: from.read } }
  return from.readable > 0 && from.read >= from.readable ? ending : null
}

const isChanged = (from: Shown, now: Live) =>
  now.read !== from.read ||
  now.readable !== from.readable ||
  (now.continueAt?.chapterId ?? null) !== from.nextChapterId ||
  (now.continueAt?.page ?? 0) !== from.page

/**
 * The reading progress as the series page draws it. Back from the reader the page opens as it was left,
 * then moves once to what is true now, when that has landed: the bar and its count, the button, and on
 * the last chapter the panel of a finished series (`stage`). At any other time it is `live` as it is.
 */
export function useReadingReturn(live: Live): ReadingShown {
  const queryClient = useQueryClient()
  const { seriesId, ready, read, readable, continueAt, ending } = live
  const back = useReturn(seriesId)
  const held = back !== null
  const [moving, setMoving] = useState<{ before: Before; finish: boolean } | null>(null)
  const [stage, setStage] = useState<ReadingShown['stage']>(3)

  const before = useRef<Before | null>(null)
  if (back && ready && before.current?.from !== back.from) {
    before.current = { from: back.from, continueAt, ending, readName: live.readName, nextChapter: live.nextChapter, foot: live.foot }
  }

  const latest = useRef(live)
  const land = useRef(() => {})
  useLayoutEffect(() => {
    latest.current = live
  })
  useEffect(() => {
    if (!back) return
    // With reduced motion the page changes at once, when everything has landed.
    const still = reduceMotion()
    const opened = performance.now()
    const asking = () =>
      [seriesDetailKey(seriesId), readerContinueKey(seriesId), seriesChapterSummaryKey(seriesId)].some(
        (queryKey) => queryClient.isFetching({ queryKey, exact: true }) > 0,
      )
    const look = () => {
      const now = latest.current
      const passed = performance.now() - opened
      if ((passed < SETTLE_MS && !still) || asking()) return
      if (now.ready && now.read !== null && before.current && isChanged(back.from, now)) {
        if (now.read >= back.from.read && !still) {
          const finish = now.read > back.from.read && now.ending?.state === 'finished'
          setMoving({ before: before.current, finish })
          if (finish) setStage(0)
        }
        back.done()
      } else if (passed >= UNCHANGED_MS) {
        back.done()
      }
    }
    land.current = look
    let soon: ReturnType<typeof setTimeout> | undefined
    // A tick later, so what has just landed is in `latest`.
    const unsubscribe = queryClient.getQueryCache().subscribe(() => {
      clearTimeout(soon)
      soon = setTimeout(look, 16)
    })
    const timer = setInterval(look, SETTLE_MS)
    return () => {
      land.current = () => {}
      unsubscribe()
      clearTimeout(soon)
      clearInterval(timer)
    }
  }, [back, queryClient, seriesId])
  useEffect(() => land.current(), [read, readable, continueAt, ending])

  useEffect(() => {
    if (!moving) return
    const end = () => {
      setMoving(null)
      setStage(3)
    }
    const at = (seconds: number, then: () => void) => setTimeout(then, pacedMs(seconds))
    const timers = moving.finish
      ? [
          at(FINISH[0], () => {
            setStage(1)
            hopMark()
          }),
          at(FINISH[1], () => setStage(2)),
          at(FINISH[2], () => setStage(3)),
          at(FINISH[3], end),
        ]
      : [at(STEP, end)]
    return () => timers.forEach(clearTimeout)
  }, [moving])

  // What useReturn compares with after a chapter was read: what the page showed once it stood still.
  const nextChapterId = continueAt?.chapterId ?? null
  const page = continueAt?.page ?? 0
  const resting = !back && !moving
  const known = ready && read !== null
  useEffect(() => {
    if (resting && known) rememberShown(seriesId, { read, readable, nextChapterId, page })
  }, [resting, known, seriesId, read, readable, nextChapterId, page])
  useEffect(() => {
    if (!moving) return
    // Left in the middle of it: the movement counts as seen.
    return () => {
      const now = latest.current
      if (now.read === null) return
      rememberShown(now.seriesId, {
        read: now.read,
        readable: now.readable,
        nextChapterId: now.continueAt?.chapterId ?? null,
        page: now.continueAt?.page ?? 0,
      })
    }
  }, [moving])

  const skip = () => {
    back?.done()
    setMoving(null)
    setStage(3)
  }

  if (held && before.current) {
    const was = before.current
    return {
      read: was.from.read,
      readable: was.from.readable,
      from: null,
      ending: endingBefore(was),
      stage: 3,
      finishing: false,
      continueAt: was.continueAt,
      readName: was.readName,
      nextChapter: was.nextChapter,
      foot: was.foot,
      was: null,
      held: true,
      skip,
    }
  }
  const was = moving?.before ?? null
  // The button and the last line go with the rows of a finished panel, so until then they are still the old ones.
  const waiting = moving?.finish && stage < 2 ? was : null
  return {
    read,
    readable,
    from: was && was.from.read !== read ? was.from.read : null,
    ending: moving?.finish && stage < 1 ? endingBefore(moving.before) : ending,
    stage,
    finishing: moving?.finish ?? false,
    continueAt: waiting ? waiting.continueAt : continueAt,
    readName: waiting ? waiting.readName : live.readName,
    nextChapter: waiting ? waiting.nextChapter : live.nextChapter,
    foot: waiting ? waiting.foot : live.foot,
    was: was && !moving?.finish ? { readName: was.readName, nextChapter: was.nextChapter } : null,
    held: waiting !== null,
    skip,
  }
}
