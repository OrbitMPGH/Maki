import { useCallback, useEffect, useRef, type RefObject } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import { flushProgress, readerCreditsQuery, type ReaderManifest } from '../../api/reader'
import { finishChapter } from '../../lib/sitting'
import { warmChapter } from '../../lib/warmChapter'
import { useHeldPicture } from './heldPicture'
import { creditWindow } from './creditWindow'
import { liveStripOffset } from './stripPosition'
import type { AdoptedPlace, ChapterVisit } from './useChapterVisit'
import type { NextStop } from './useNextStop'
import { tellStartsMoved, worthResending } from './useReaderProgress'
import type { ReadingClock } from './useReadingClock'
import { useStripDrawn } from './useStripDrawn'

// A page turn this soon after moving to another chapter or the end screen is the tail of a double tap,
// a fling or a held key, and must not carry on through the next chapter boundary.
const CHAPTER_SETTLE_MS = 800
const FLUSH_WAIT_MS = 2000
/** How long a failed chapter-change write waits before its one retry. */
const FLUSH_RETRY_MS = 3000

export interface LeaveOptions {
  /** Leaving counts as read, even when the debounced write hasn't fired yet. */
  complete?: boolean
}

export interface OpenOptions {
  /** Lands on the last page, as turning back out of the first one does. */
  toEnd?: boolean
  /**
   * The chapter comes before this one, so the pages move the other way. Known by itself for the chapter
   * right before and with `toEnd`.
   */
  back?: boolean
  /** What the opening card says, for a chapter that is neither the one before nor the one after. */
  label?: string
}

/**
 * Everything that ends one chapter and begins another: the write of the chapter being left, the end
 * screen, the held picture and the opening card, and the address.
 */
export function useChapterChange({
  chapterId,
  manifest,
  pageCount,
  visit,
  rootRef,
  tracking,
  finished,
  recordedTo,
  holdCompletion,
  clock,
  stripOffset,
  handOverProgress,
  holdingProgress,
  invalidateProgress,
  ahead,
  stop,
  autoAdvance,
  hideCredits,
  endReady = true,
  holdPlace,
  hideBars,
}: {
  chapterId: number
  manifest: ReaderManifest | undefined
  pageCount: number
  visit: ChapterVisit
  rootRef: RefObject<HTMLDivElement | null>
  tracking: boolean
  finished: boolean
  /** The furthest page on record, and whether reaching the last one is held back (half a wide page). */
  recordedTo: number
  holdCompletion: boolean
  clock: ReadingClock
  stripOffset: number | undefined
  handOverProgress: (write: () => Promise<void>) => Promise<void>
  holdingProgress: () => boolean
  invalidateProgress: (seriesId: number) => void
  /** What follows by the chapter's own page list, and by the end screen's live answer while that is up. */
  ahead: NextStop | null
  stop: NextStop | null
  autoAdvance: boolean
  hideCredits: boolean
  endReady?: boolean
  holdPlace: () => void
  hideBars: () => void
}) {
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const { held, hold: holdPicture, release: releasePicture, opening, open: setOpening } = useHeldPicture(chapterId)
  useStripDrawn(rootRef, opening?.chapterId === chapterId, releasePicture)
  const mountedRef = useRef(true)
  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
    }
  }, [])
  const {
    resumedFor,
    peekFor,
    atEnd,
    setAtEnd,
    setEndChapter,
    endEarly,
    setEndEarly,
    setFinishedFor,
    stripTracker,
    enterAtEndRef,
    leavingRef,
    lastTransitionRef,
    changingChapterRef,
    adopt: applyAdoption,
  } = visit

  /** The card that names the chapter being opened. A second call for the same chapter changes nothing. */
  const announce = useCallback(
    (target: number, label?: string) => {
      if (!manifest) return
      const back = target === manifest.previousChapterId
      const known = [stop, ahead].find((next) => next?.chapterId === target)
      const seriesTitle = known?.seriesTitle ?? manifest.seriesTitle
      const coverUrl = known ? known.coverUrl : manifest.seriesCoverUrl
      setOpening((current) =>
        current?.chapterId === target ? current : { chapterId: target, label: known?.label ?? label ?? null, back, seriesTitle, coverUrl },
      )
    },
    [manifest, stop, ahead, setOpening],
  )

  /**
   * Writes the position of the chapter on screen before it is left. Resolves once the write has landed
   * or a short grace period is over: a hung save must not freeze the page turn. Null when there is
   * nothing to write. Everything it needs, the clock's seconds too, is taken before it returns.
   */
  const saveLeaving = useCallback(
    ({ complete = false }: LeaveOptions = {}): Promise<void> | null => {
      // Same gate as the position writer: before the resume lands, `page` is 0 and not a position.
      // A chapter still held where it was opened (an asked page, or its end after turning back into
      // it) is left without a write, so passing through it never completes it.
      if (!manifest) return null
      const done = complete || finished
      const held = !finished && (tracking ? holdingProgress() : peekFor === manifest.chapterId)
      // Incognito too, where nothing is written but the sitting still goes on.
      if (done && !held && resumedFor === manifest.chapterId) finishChapter(manifest.chapterId)
      if (!tracking || held) return null
      // Banked time belongs to the chapter being left, and the next chapter's clock starts
      // from nothing, so it has to go out with this write or it is lost.
      const seconds = clock.take()
      const { chapterId: leftId, seriesId, marks } = manifest
      const at = done ? pageCount - 1 : recordedTo
      // Where in a tall slice the reader left it, or going back a chapter would reopen it at the slice's top.
      const offset = done ? undefined : liveStripOffset(stripTracker, recordedTo, stripOffset)
      // The chain keeps running after navigating, so the position still lands, and what is
      // written after going back into this chapter stays behind it.
      const flushed = handOverProgress(async () => {
        const completed = done || (holdCompletion ? false : undefined)
        // Nothing resends this write once the reader has moved on, so a failure (a Wi-Fi blip, a
        // server restart) gets one more try. Without the seconds, which may have been counted.
        await flushProgress(leftId, seriesId, at, completed, seconds, pageCount, offset, marks).catch(async (error: unknown) => {
          tellStartsMoved(error)
          if (!worthResending(error)) return
          await new Promise((resolve) => setTimeout(resolve, FLUSH_RETRY_MS))
          await flushProgress(leftId, seriesId, at, completed, undefined, pageCount, offset, marks).catch(() => {})
        })
        invalidateProgress(seriesId)
      })
      return Promise.race([flushed, new Promise<void>((resolve) => setTimeout(resolve, FLUSH_WAIT_MS))])
    },
    [
      manifest,
      tracking,
      finished,
      holdingProgress,
      clock,
      pageCount,
      recordedTo,
      stripTracker,
      stripOffset,
      handOverProgress,
      holdCompletion,
      invalidateProgress,
      peekFor,
      resumedFor,
    ],
  )

  /** Goes to another chapter: the picture of this one, the card, the address. Writes nothing, see `saveLeaving`. */
  const openChapter = useCallback(
    (target: number, { toEnd = false, back = toEnd || target === manifest?.previousChapterId }: OpenOptions = {}) => {
      leavingRef.current = true
      enterAtEndRef.current = toEnd
      announce(target)
      // ReaderPage stays mounted across /read/:chapterId changes, so a manifest cached from an
      // earlier visit to `target` would otherwise be served as-is (staleTime is Infinity) with its
      // now-stale resumePage. Drop it so the coming mount always fetches fresh.
      queryClient.removeQueries({ queryKey: ['reader-manifest', target] })
      changingChapterRef.current = true
      applyAdoption(null)
      holdPicture(target, rootRef.current, back)
      navigate(`/read/${target}`, { replace: true })
    },
    [manifest, announce, queryClient, applyAdoption, holdPicture, rootRef, navigate, leavingRef, enterAtEndRef, changingChapterRef],
  )

  /** Saves the chapter on screen, then opens `target`. Nothing for null, or while already on the way out. */
  const goTo = useCallback(
    async (target: number | null, { complete, toEnd = false, back, label }: LeaveOptions & OpenOptions = {}) => {
      if (target === null || leavingRef.current) return
      leavingRef.current = true
      enterAtEndRef.current = toEnd
      announce(target, label)
      const saving = saveLeaving({ complete })
      if (saving) {
        // The pages load while the write goes out.
        warmChapter(target, { toEnd })
        await saving
      }
      // Left the reader during the grace wait (Escape, browser back): do not pull the user back in.
      if (!mountedRef.current) return
      openChapter(target, { toEnd, back })
    },
    [announce, saveLeaving, openChapter, leavingRef, enterAtEndRef],
  )

  /**
   * Makes a chapter already on screen the present one, without a resume, a seek, a held picture or
   * the end screen. `next` is its page list, freshly asked for, and `place` where the reader is in
   * it: the first position the reader may write for it. Call `saveLeaving` first, which takes the
   * clock's seconds for the chapter being left; what is left on the clock here goes to neither.
   * False while a chapter change is under way.
   */
  const adopt = useCallback(
    (target: number, next: ReaderManifest, place: AdoptedPlace): boolean => {
      if (leavingRef.current) return false
      clock.take()
      const found = hideCredits
        ? next.credits
          ? { ...next.credits, pageVersion: next.pageVersion }
          : queryClient.getQueryData(readerCreditsQuery(target, next.pageVersion).queryKey)
        : undefined
      const credits = place.credits ?? { head: found !== undefined, tail: found !== undefined ? true : null, cut: true }
      const { first } = creditWindow(next.pageCount, found, credits.head, true)
      queryClient.setQueryData(['reader-manifest', target], next)
      enterAtEndRef.current = false
      changingChapterRef.current = false
      lastTransitionRef.current = Date.now()
      applyAdoption({ ...place, chapterId: target, credits, fromStart: place.fromStart ?? place.page <= first })
      navigate(`/read/${target}`, { replace: true })
      return true
    },
    [clock, hideCredits, queryClient, applyAdoption, navigate, leavingRef, enterAtEndRef, changingChapterRef, lastTransitionRef],
  )

  const endShown = useCallback(() => (stripTracker.end?.() ?? 'shown') === 'shown', [stripTracker])

  const reachEnd = useCallback((shown = endShown()) => {
    lastTransitionRef.current = Date.now()
    setAtEnd(true)
    setEndEarly(!shown)
    if (manifest) setEndChapter(manifest.chapterId)
    if (shown && manifest && tracking && !holdingProgress()) setFinishedFor(manifest.chapterId)
  }, [manifest, tracking, holdingProgress, endShown, lastTransitionRef, setAtEnd, setEndEarly, setEndChapter, setFinishedFor])

  // Chapters missing between this one and the next on disk, or another series. Running off the last page
  // then stops at the end screen even with auto-advance on, or the reader lands there without noticing.
  const skipsAhead = ahead != null && (ahead.skips != null || !ahead.sameSeries)
  const advances = autoAdvance && !skipsAhead

  const settling = useCallback(() => Date.now() - lastTransitionRef.current < CHAPTER_SETTLE_MS, [lastTransitionRef])

  // Skipping ahead is not finishing: only leaving from the last page counts as read.
  const leavesFinished = recordedTo >= pageCount - 1 && !holdCompletion

  const openFromEnd = useCallback(
    (target: number | null) => void goTo(target, { complete: !endEarly || leavesFinished }),
    [goTo, endEarly, leavesFinished],
  )

  /** The toolbar's next chapter button: the end screen first when it would skip chapters, from any page. */
  const toolbarNextChapter = () => {
    if (atEnd) {
      if (endReady && !settling()) openFromEnd(stop?.chapterId ?? null)
      return
    }
    if (!skipsAhead) {
      void goTo(ahead?.chapterId ?? null, { complete: leavesFinished })
      return
    }
    lastTransitionRef.current = Date.now()
    // "Stay here" remounts the pages, which land on the last seek.
    holdPlace()
    hideBars()
    setEndEarly(true)
    setEndChapter(chapterId)
    setAtEnd(true)
  }

  /**
   * The strip ran past its last page, where the paged layouts turn past theirs. With auto-advance off,
   * or chapters missing in between, the end screen comes first: the jump is a deliberate second press.
   * A chapter whose last pages could not be loaded is left the same way, but not finished. Every way past
   * the end comes through here. True when the next chapter is on its way.
   */
  const continuousPastEnd = useCallback(() => {
    if (settling()) return false
    const complete = endShown() || leavesFinished
    if (!ahead || !advances) {
      reachEnd(complete)
      return false
    }
    void goTo(ahead.chapterId, { complete })
    return true
  }, [ahead, advances, goTo, reachEnd, settling, endShown, leavesFinished])

  return {
    goTo,
    saveLeaving,
    openChapter,
    adopt,
    reachEnd,
    openFromEnd,
    toolbarNextChapter,
    continuousPastEnd,
    settling,
    held,
    opening,
    releasePicture,
  }
}

export type ChapterChange = ReturnType<typeof useChapterChange>
