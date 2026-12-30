import { useCallback, useEffect, useState, type Dispatch, type RefObject, type SetStateAction } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api } from '../../api/client'
import type { ReaderCredits, ReaderManifest } from '../../api/reader'
import { getConnectivity } from '../../lib/connectivity'
import { settleQueuedProgress } from '../../pwa/progressQueue'
import { clampToCut, clampToWindow, creditWindow, tailCut, type PageWindow } from './creditWindow'
import type { ReaderPrefs } from './prefs'
import { resumeOffsetOf } from './stripPosition'
import type { ChapterVisit, CreditsVisit } from './useChapterVisit'

/** A jump to a page: how far down it, and whether the strip scrolls there. */
export interface SeekAt {
  offset: number
  smooth: boolean
}

export const PLAIN_SEEK: SeekAt = { offset: 0, smooth: false }

/** How long a chapter's first render waits for its credit pages. Later than this, only the end is trimmed. */
const CREDITS_WAIT_MS = 1200
let creditsWaitMs = CREDITS_WAIT_MS

export function setCreditsWaitMsForTest(ms: number | null) {
  creditsWaitMs = ms ?? CREDITS_WAIT_MS
}

/**
 * Puts the reader at its place in a chapter that has just opened, and keeps it there when the pages
 * shown change under it: the queued offline progress, the resume, and credit pages found late.
 */
export function useResume({
  chapterId,
  manifest,
  isFetching,
  isError,
  mode,
  pageCount,
  page,
  half,
  shownTo,
  visit: chapterVisit,
  window: { first, last },
  windowRef,
  credits: { found: creditsFound, wanted: creditsWanted, pending: creditsPending, held: creditsHeld, shown: credits, visit },
  surface,
  seekToPage,
  setZoom,
  zoomAnimate,
  rebaseProgress,
}: {
  chapterId: number
  manifest: ReaderManifest | undefined
  isFetching: boolean
  isError: boolean
  mode: ReaderPrefs['mode']
  pageCount: number
  page: number
  half: 0 | 1
  /** The last page on screen. */
  shownTo: number
  visit: ChapterVisit
  window: PageWindow
  /** The window every explicit jump is held to. */
  windowRef: RefObject<PageWindow>
  credits: {
    /** The answer, whether this visit asks for one, still waits for it, and holds the first render for it. */
    found: ReaderCredits | undefined
    wanted: boolean
    pending: boolean
    held: boolean
    /** The answer while its pages are left out, and the edges this visit applies it to. */
    shown: ReaderCredits | undefined
    visit: CreditsVisit | null
  }
  surface: HTMLDivElement | null
  seekToPage: (index: number, toHalf?: 0 | 1, at?: SeekAt) => void
  setZoom: Dispatch<SetStateAction<number>>
  zoomAnimate: RefObject<boolean>
  rebaseProgress: () => void
}) {
  const queryClient = useQueryClient()
  const {
    resumedFor,
    setResumedFor,
    startedFor,
    setStartedFor,
    setCreditsVisit,
    setCreditsWaited,
    setCreditsShown,
    stripTracker,
    setResumedAt,
    setPeekFor,
    atEnd,
    setAtEnd,
    setFinishedFor,
    enterAtEndRef,
    leavingRef,
    lastTransitionRef,
    changingChapterRef,
    askedPageRef,
  } = chapterVisit
  /**
   * Where to resume once this device's queued progress for the chapter is accounted for. Offline, a
   * queued row is newer than anything the manifest says, so it wins.
   */
  const [queued, setQueued] = useState<{ chapterId: number; resumePage: number; resumeOffset: number; finished: boolean } | null>(null)

  /**
   * Before resuming, lets the chapter's queued offline progress reach the server (briefly). While
   * offline, whatever is still waiting is folded in. Online it is left to the replay: the server
   * keeps a queued completion that arrives stale unless the chapter was marked unread since.
   */
  useEffect(() => {
    if (!manifest || isFetching || isError || resumedFor === manifest.chapterId) return
    if (queued?.chapterId === manifest.chapterId) return
    let cancelled = false
    const opened = manifest
    void (async () => {
      const { rows, sent } = await settleQueuedProgress(opened.chapterId)
      let base: ReaderManifest = opened
      // What went out changed the server's copy since this manifest was fetched.
      if (sent) {
        const fresh = await api<ReaderManifest>(`/reader/chapter/${opened.chapterId}`).catch(() => null)
        if (fresh && !cancelled) {
          base = fresh
          queryClient.setQueryData(['reader-manifest', opened.chapterId], fresh)
        }
      }
      if (cancelled) return
      const waiting = getConnectivity() === 'offline' ? rows : []
      const resumePage = waiting.reduce((furthest, row) => Math.max(furthest, row.pageIndex), base.resumePage)
      setQueued({
        chapterId: opened.chapterId,
        resumePage,
        resumeOffset: resumeOffsetOf(waiting, resumePage, base),
        finished: waiting.some((row) => row.completed),
      })
    })()
    return () => {
      cancelled = true
    }
  }, [manifest, isFetching, isError, resumedFor, queued, queryClient])

  /**
   * Resume where the chapter was left off, once per chapter, and only off a freshly fetched
   * manifest. React Query serves the cached one first on a reopen, and its `resumePage` is a
   * snapshot from the previous visit: applying it would jump to page 1 and then save that.
   */
  useEffect(() => {
    // A failed refetch leaves the cached manifest in place, and its resumePage is the previous
    // visit's snapshot: resuming from it would start writing that position back.
    if (!manifest || isFetching || isError || resumedFor === manifest.chapterId) return
    if (queued?.chapterId !== manifest.chapterId) return
    if (creditsHeld) return
    setResumedFor(manifest.chapterId)
    setQueued(null)
    const toEnd = enterAtEndRef.current
    enterAtEndRef.current = false
    // Credit pages known by now are left out from the start; ones that arrive later trim only the end.
    const found = creditsWanted ? creditsFound : undefined
    setCreditsVisit({ chapterId: manifest.chapterId, head: found !== undefined, tail: found !== undefined ? true : null, cut: true })
    setCreditsShown(null)
    setCreditsWaited(null)
    const shown = creditWindow(manifest.pageCount, found, true, true)
    const lastPage = Math.max(0, manifest.pageCount - 1)
    const link = askedPageRef.current
    const asked = link?.chapterId === manifest.chapterId ? link.page : null
    if (asked !== null) askedPageRef.current = null
    // Turning back into a chapter lands on its last page: a look back too, so turning forward again
    // without moving inside it does not complete it.
    setPeekFor(asked !== null || toEnd ? manifest.chapterId : null)
    const stored =
      asked !== null ? Math.min(asked, lastPage) : queued.resumePage <= lastPage ? Math.max(0, queued.resumePage) : 0
    // A position inside a run of pages left out opens at the nearest page shown.
    const saved = clampToWindow(stored, shown)
    const resumed = asked === null && !toEnd && saved === queued.resumePage ? queued.resumeOffset : 0
    const fromStart = !toEnd && saved === shown.first && stored <= shown.first && resumed === 0
    // Opened at its first page shown, the strip starts below a banner fused into the top of it. A
    // position inside a banner cut from the bottom of the last page shown opens at the cut.
    const cut = !toEnd && found && saved === shown.last ? tailCut(manifest.pageCount, found, shown, true) : 0
    const offset = clampToCut(fromStart && found ? found.headOffset : resumed, cut)
    seekToPage(toEnd ? shown.last : saved, 0, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
    setResumedAt({ chapterId: manifest.chapterId, page: saved, offset })
    setStartedFor(fromStart ? manifest.chapterId : null)
    setZoom(1)
    zoomAnimate.current = false
    setAtEnd(false)
    // A completion still in the queue rides along on this visit's own writes, as if finished here.
    setFinishedFor(queued.finished ? manifest.chapterId : null)
    leavingRef.current = false
    if (changingChapterRef.current) lastTransitionRef.current = Date.now()
    changingChapterRef.current = false
  }, [
    manifest,
    isFetching,
    isError,
    resumedFor,
    queued,
    seekToPage,
    creditsHeld,
    creditsWanted,
    creditsFound,
    // The same between draws, all of them.
    setResumedFor,
    setCreditsVisit,
    setCreditsShown,
    setCreditsWaited,
    setPeekFor,
    setResumedAt,
    setStartedFor,
    setZoom,
    setAtEnd,
    setFinishedFor,
    zoomAnimate,
    askedPageRef,
    enterAtEndRef,
    leavingRef,
    lastTransitionRef,
    changingChapterRef,
  ])

  // The chapter asked for could not be opened, so the resume above never runs. Its page links back into
  // the chapter this reader still has resumed, where the next page turn has to work again.
  useEffect(() => {
    if (!isError || resumedFor === chapterId) return
    leavingRef.current = false
    enterAtEndRef.current = false
    changingChapterRef.current = false
  }, [isError, resumedFor, chapterId, leavingRef, enterAtEndRef, changingChapterRef])

  // The first render waits for the credit pages only so long.
  useEffect(() => {
    if (!creditsPending || resumedFor === chapterId) return
    const timer = setTimeout(() => setCreditsWaited(chapterId), creditsWaitMs)
    return () => clearTimeout(timer)
  }, [creditsPending, resumedFor, chapterId, setCreditsWaited])

  /** Lands explicitly where the reader already is, so a strip whose pages change keeps its place. */
  const holdPlace = useCallback(() => {
    const place = stripTracker.get()
    const offset = mode === 'vertical' && place?.page === page ? place.offset : 0
    seekToPage(page, half, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
  }, [stripTracker, mode, page, half, seekToPage])

  /**
   * Whether the line a late answer would cut the last page shown at is already above the bottom of the
   * screen: the reader is looking at the banner, so the strip is not shortened under them.
   */
  const cutOnScreen = useCallback(
    (trimmed: PageWindow) => {
      const cut = mode === 'vertical' ? tailCut(pageCount, credits, trimmed, true) : 0
      if (cut <= 0 || !surface) return false
      const image = surface.querySelector<HTMLElement>(`.reader-strip-part[data-chapter="${chapterId}"] img[data-chapter-page="${trimmed.last}"]`)
      if (!image) return false
      const box = image.getBoundingClientRect()
      return box.height > 0 && box.top + box.height * (1 - cut) < surface.getBoundingClientRect().bottom
    },
    [mode, pageCount, credits, surface, chapterId],
  )

  // Credit pages that arrive after the chapter opened still skip the start while the reader is on
  // the part it leaves out, landing where an answer known on opening would have. The end is trimmed
  // unless the reader is already past where it begins.
  useEffect(() => {
    if (!visit || visit.tail !== null || !credits) return
    const fromStart = startedFor === chapterId
    const place = stripTracker.get()
    const above = place?.page === page ? place.offset : 0
    const inBanner = fromStart && mode === 'vertical' && page === credits.headPages && above < credits.headOffset
    const head = visit.head || (!visit.adopted && (page < credits.headPages || inBanner))
    const trimmed = creditWindow(pageCount, credits, head, true)
    const tail = shownTo <= trimmed.last
    setCreditsVisit({ ...visit, head, tail, cut: tail && !cutOnScreen(trimmed) })
    if (head && !visit.head) {
      const offset = fromStart ? credits.headOffset : 0
      rebaseProgress()
      setResumedAt({ chapterId, page: credits.headPages, offset })
      seekToPage(credits.headPages, 0, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
      // The strip keeps its place by itself when pages below it go; a jump would undo a scroll in progress.
    } else if (tail && mode !== 'vertical') holdPlace()
  }, [visit, credits, shownTo, pageCount, holdPlace, startedFor, chapterId, stripTracker, page, mode, rebaseProgress, seekToPage, cutOnScreen, setCreditsVisit, setResumedAt])

  // Turning the setting back on mid-chapter can leave the reader on a page no longer shown.
  useEffect(() => {
    if (resumedFor === chapterId && !atEnd && (page < first || page > last)) seekToPage(page)
  }, [resumedFor, chapterId, atEnd, page, first, last, seekToPage])

  const showCredits = useCallback(() => {
    setCreditsShown(chapterId)
    // The jump below must not be held to the window that is going away.
    windowRef.current = creditWindow(pageCount, undefined, false, false)
    if (page === first && first > 0) seekToPage(0)
    else holdPlace()
  }, [chapterId, page, first, pageCount, seekToPage, holdPlace, setCreditsShown, windowRef])

  return { holdPlace, showCredits }
}
