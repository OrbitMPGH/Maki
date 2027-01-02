import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type Dispatch, type ReactNode, type RefObject, type SetStateAction } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError } from '../../api/client'
import {
  fetchReaderEnding,
  fetchReaderManifest,
  manifestServedOffline,
  prefetchBookmarks,
  readerCreditsQuery,
  readerRecapQuery,
  type ReaderEnding,
  type ReaderManifest,
} from '../../api/reader'
import { serverChapterLabel } from '../../format'
import { announce } from '../../lib/announce'
import { dropUnreadable, inSitting, useSitting } from '../../lib/sitting'
import { settleQueuedProgress } from '../../pwa/progressQueue'
import ChapterDivider from './ChapterDivider'
import { CREDITS_MIN_PAGES, creditWindow, tailCut } from './creditWindow'
import { webtoonFromSizes } from './pageShape'
import { enhanceFor, type ReaderPrefs } from './prefs'
import type { StripPart } from './stripParts'
import { infoOf } from './UnreadableChapter'
import type { ChapterChange } from './useChapterChange'
import type { ChapterVisit, CreditsVisit } from './useChapterVisit'
import type { NextStop } from './useNextStop'
import { usePageUrls } from './usePageUrls'

/** On the last page, how long the next chapter still waits for its credit pages and recap. */
const JOIN_WAIT_MS = 1200
/** How long the heading has to stay on the screen after the crossing to have been read. */
const HEADING_READ_MS = 600
/** Sources often name a chapter by its number, alone or before the real title. The heading has it already. */
const NUMBER_IN_TITLE = /^\s*(?:chapter|ch\.?|episode|ep\.?)\s*\d+(?:\.\d+)?\s*[:\-–]?\s*/i

/** A chapter's pages as the strip draws them, without what changes around them. */
export type StripCore = Omit<StripPart, 'server' | 'divider'>

/** Where a joined chapter starts in the strip when that is further down than its first page shown. */
export interface JoinedStart {
  page: number
  /** The share of that page left out from its top. */
  cut: number
  /** What became of the recap it opens with, with "Skip recaps" on: left out, or brought back from the break above. */
  recap: 'skipped' | 'shown' | null
  /** Where it starts with that recap shown; null when that would show nothing more. */
  whole: { page: number; cut: number } | null
}

export type JoinedStarts = ReadonlyMap<number, JoinedStart>

/** Below the credit pages, the banner in the first page shown, and the recap where that is skipped. */
export function joinedStartOf(first: number, headOffset: number, recap: { page: number; offset: number } | null): JoinedStart | null {
  const whole = { page: first, cut: headOffset }
  if (!recap) return headOffset > 0 ? { ...whole, recap: null, whole: null } : null
  if (recap.page > first) return { page: recap.page, cut: recap.offset, recap: 'skipped', whole }
  const cut = Math.max(headOffset, recap.page === first ? recap.offset : 0)
  return { page: first, cut, recap: 'skipped', whole: cut > headOffset ? whole : null }
}

type Edges = Pick<CreditsVisit, 'head' | 'tail' | 'cut'>

/** What is kept of a chapter that has been the present one, for as long as it stays in the strip. */
interface Kept {
  core: StripCore
  manifest: ReaderManifest
  edges: Edges
}

interface Link {
  upper: number
  lower: number
  /** The next chapter's page list, asked for when the join was made ready. */
  manifest: ReaderManifest
  edges: Edges
}

/** About the chapter `to`, asked for from the end of `from`. */
type Answer = { from: number; to: number | null; offline: boolean } & (
  | { state: 'ready'; manifest: ReaderManifest; resumePage: number }
  | { state: 'failed'; info: { hasFile: boolean; seriesId: number }; label: string }
  /** Not joined: the pull at the end opens it, as it opens any chapter. */
  | { state: 'refused' }
)

/** The end screen's answer about a chapter, asked for once when its last pages are near. */
export interface AskedEnding {
  chapterId: number
  ending: ReaderEnding | undefined
}

/**
 * The second chapter of a continuous strip. With auto-advance on, the next chapter is asked for while the
 * last pages of the present one are near and stands below them; the reader scrolls on into it, and
 * `useStripCrossing` makes it the present one. The chapter above stays until the view lets it go, so the
 * strip never holds more than two.
 *
 * Not joined, and left to the pull or the end screen: no next chapter, a skipped number, another series,
 * a chapter already begun (it opens at its saved place), one this device cannot get, and one webtoon
 * detection would open in another layout.
 */
export function useJoinedStrip({
  chapterId,
  manifest,
  core,
  edges,
  visit,
  vertical,
  detects,
  prefs,
  incognito,
  offline,
  near,
  atLast,
  ahead,
  asked,
  setAsked,
  starts,
  setStarts,
  setPage,
}: {
  chapterId: number
  manifest: ReaderManifest | undefined
  /** The present chapter as the strip draws it, and the credit edges it leaves out. */
  core: StripCore
  edges: Edges
  visit: ChapterVisit
  vertical: boolean
  /** The layout is webtoon detection's choice, so the next chapter has to be a webtoon too. */
  detects: boolean
  prefs: ReaderPrefs
  incognito: boolean
  offline: boolean
  /** The last pages of the present chapter are near, and the last one is on the screen. */
  near: boolean
  atLast: boolean
  ahead: NextStop | null
  asked: AskedEnding | null
  setAsked: (asked: AskedEnding | null) => void
  starts: JoinedStarts
  setStarts: Dispatch<SetStateAction<JoinedStarts>>
  /** Sets the present chapter's page without scrolling to it. */
  setPage: (page: number) => void
}) {
  const queryClient = useQueryClient()
  const { resumedFor, atEnd } = visit
  const [linkState, setLink] = useState<Link | null>(null)
  const [answer, setAnswer] = useState<Answer | null>(null)
  /** The chapter whose last page has been on the screen for as long as the join waits. */
  const [waited, setWaited] = useState<number | null>(null)

  const open = vertical && !atEnd && resumedFor === chapterId && manifest?.chapterId === chapterId
  const kept = useRef(new Map<number, Kept>())
  // The chapter below was read elsewhere or is gone since it was joined, so the sitting goes on with another
  // one. Once it has been scrolled into it stays.
  const { sitting } = useSitting()
  const overtaken =
    linkState !== null &&
    linkState.upper === chapterId &&
    !kept.current.has(linkState.lower) &&
    inSitting(sitting, chapterId) &&
    !inSitting(sitting, linkState.lower)
  const holds =
    linkState !== null &&
    open &&
    !overtaken &&
    (linkState.lower === chapterId || (linkState.upper === chapterId && prefs.autoNextChapter))
  const link = holds ? linkState : null
  useEffect(() => {
    if (linkState && !holds) setLink(null)
  }, [linkState, holds])

  /** The chapters finished by crossing out of them, with the read count that made: their page lists are older than that. */
  const finished = useRef(new Map<number, number>())
  if (open && manifest) kept.current.set(chapterId, { core, manifest, edges })
  useEffect(() => {
    for (const id of kept.current.keys()) {
      if (id !== chapterId && id !== link?.upper && id !== link?.lower) kept.current.delete(id)
    }
  }, [chapterId, link])
  // An answer is only good for the visit it was asked in: the next chapter may be half read by the next one.
  useEffect(() => {
    setAnswer((last) => (last && last.from !== chapterId ? null : last))
    setWaited((last) => (last === chapterId ? last : null))
    if (asked && asked.chapterId !== chapterId) setAsked(null)
  }, [chapterId, asked, setAsked])

  // ---- Making the next chapter ready ----
  const target = ahead && !ahead.skips && ahead.sameSeries ? ahead.chapterId : null
  const known = answer?.from === chapterId && answer.to === target && answer.offline === offline ? answer : null
  const wanted = open && prefs.autoNextChapter && link?.upper !== chapterId && (near || known !== null)
  const wasAsked = asked?.chapterId === chapterId

  // Asked live, so a chapter that has gone or landed since the page list was made is known.
  useEffect(() => {
    if (!wanted || wasAsked) return
    let cancelled = false
    void fetchReaderEnding(chapterId)
      .catch(() => undefined)
      .then((ending) => {
        if (!cancelled) setAsked({ chapterId, ending })
      })
    return () => {
      cancelled = true
    }
  }, [wanted, wasAsked, chapterId, setAsked])

  const asking = wanted && wasAsked && target !== null && known === null
  useEffect(() => {
    if (!asking || target === null) return
    let cancelled = false
    const answered = (next: Answer) => {
      if (!cancelled) setAnswer(next)
    }
    const about = { from: chapterId, to: target, offline }
    void (async () => {
      // This device's own unsent progress for the chapter first, as opening it does.
      const { rows } = await settleQueuedProgress(target)
      const next = await fetchReaderManifest(target)
      const resumePage = rows.reduce((furthest, row) => Math.max(furthest, row.pageIndex), next.resumePage)
      const begun = (next.resumeOffset ?? 0) > 0 || rows.some((row) => (row.pageOffset ?? 0) > 0)
      const joins = next.pageCount > 0 && !begun && (!detects || webtoonFromSizes(next.pageSizes, 0) === true)
      answered(joins ? { ...about, state: 'ready', manifest: next, resumePage } : { ...about, state: 'refused' })
    })().catch((error: unknown) => {
      const info = infoOf(error)
      answered(
        error instanceof ApiError && error.status === 404 && info
          ? { ...about, state: 'failed', info: { hasFile: info.hasFile, seriesId: info.seriesId }, label: info.label }
          : { ...about, state: 'refused' },
      )
    })
    return () => {
      cancelled = true
    }
  }, [asking, target, chapterId, offline, detects])

  // The chapter the credit pages and the recap are read for: the one below once joined, the coming one before.
  const ready = known?.state === 'ready' && link?.upper !== chapterId ? known : null
  const besideId = link ? (link.upper === chapterId ? link.lower : link.upper) : null
  const beside = link ? (link.upper === chapterId ? link.manifest : kept.current.get(link.upper)?.manifest) : undefined
  const read = ready?.manifest ?? beside
  const readsCredits =
    read !== undefined &&
    prefs.hideCredits &&
    read.pageCount >= CREDITS_MIN_PAGES &&
    !offline &&
    !manifestServedOffline(read.chapterId)
  const { data: creditsFound, isError: creditsFailed } = useQuery({
    ...readerCreditsQuery(read?.chapterId ?? 0, read?.pageVersion),
    enabled: readsCredits,
    initialData: read?.credits ? { ...read.credits, pageVersion: read.pageVersion } : undefined,
  })
  // Kept looked at while the chapter above is held, or its answer would be dropped and its pages change.
  const credits = readsCredits ? creditsFound : undefined
  const skips = prefs.autoSkipRecap && ready !== null
  const { data: recap, isError: recapFailed } = useQuery({
    ...readerRecapQuery(ready?.manifest.chapterId ?? 0),
    enabled: skips,
  })

  useEffect(() => {
    if (!open || !atLast) return
    const timer = setTimeout(() => setWaited(chapterId), JOIN_WAIT_MS)
    return () => clearTimeout(timer)
  }, [open, atLast, chapterId])

  const complete = (!readsCredits || credits !== undefined || creditsFailed) && (!skips || recap !== undefined || recapFailed)
  const joining = ready !== null && link === null && (complete || waited === chapterId)
  useEffect(() => {
    if (!joining || !ready) return
    const next = ready.manifest
    const id = next.chapterId
    const found = credits !== undefined
    const window = creditWindow(next.pageCount, credits, found, true)
    if (ready.resumePage > window.first) {
      setAnswer({ from: chapterId, to: id, offline, state: 'refused' })
      return
    }
    const recapEnd = skips && recap?.page != null && recap.page <= window.last ? recap : null
    const start = joinedStartOf(
      window.first,
      credits && credits.headOffset < 1 ? credits.headOffset : 0,
      recapEnd && { page: recapEnd.page!, offset: recapEnd.offset ?? 0 },
    )
    setStarts((all) => {
      const held = new Map([...all].filter(([key]) => key === chapterId))
      if (start && (start.cut > 0 || start.page > window.first)) held.set(id, start)
      return held
    })
    void prefetchBookmarks(queryClient, id)
    setLink({ upper: chapterId, lower: id, manifest: next, edges: { head: found, tail: found ? true : null, cut: true } })
  }, [joining, ready, credits, skips, recap, chapterId, offline, queryClient, setStarts])

  // ---- The other chapter's pages ----
  const lowerIsNext = link !== null && link.upper === chapterId
  const lowerManifest = lowerIsNext ? link.manifest : undefined
  const lowerUrls = usePageUrls(link?.lower ?? 0, lowerManifest?.pageCount ?? 0, lowerManifest?.pageVersion)
  const lowerStart = link ? starts.get(link.lower) : undefined
  // An answer that comes while the chapter is still below trims its end only: its start may be in sight.
  const lowerEdges = useMemo<Edges | null>(
    () => (!link ? null : link.edges.tail === null && credits ? { ...link.edges, tail: true } : link.edges),
    [link, credits],
  )
  const fresh = useMemo<StripCore | null>(() => {
    if (!lowerManifest || !lowerEdges || lowerUrls.length === 0) return null
    const { pageCount } = lowerManifest
    const window = creditWindow(pageCount, credits, lowerEdges.head, Boolean(lowerEdges.tail))
    const first = lowerStart?.page ?? window.first
    return {
      chapterId: lowerManifest.chapterId,
      label: serverChapterLabel(lowerManifest.label),
      urls: lowerUrls.slice(first, window.last + 1),
      first,
      sizes: lowerManifest.pageSizes ?? null,
      firstCut: lowerStart?.cut ?? 0,
      lastCut: tailCut(pageCount, credits, window, Boolean(lowerEdges.tail)),
      enhance: enhanceFor(prefs, lowerManifest.tier),
    }
  }, [lowerManifest, lowerEdges, lowerUrls, lowerStart, credits, prefs])
  const lower = lowerIsNext ? (kept.current.get(link.lower)?.core ?? fresh) : null
  const upper = link && !lowerIsNext ? (kept.current.get(link.upper)?.core ?? null) : null

  // ---- Bringing a skipped recap back ----
  const headedCore = lowerIsNext ? lower : core
  const whole =
    lowerStart?.whole && headedCore?.first === lowerStart.page && headedCore.firstCut === lowerStart.cut ? lowerStart.whole : null
  const show = useRef(() => {})
  show.current = () => {
    if (!link || !whole) return
    const { lower: id } = link
    setStarts((all) => new Map(all).set(id, { ...whole, recap: 'shown', whole: null }))
    if (id === chapterId) {
      // Its page may be a long way down now, with only the break in the middle of the screen to tell.
      setPage(whole.page)
      return
    }
    // Looked back from, it is drawn as it was left.
    const before = kept.current.get(id)
    if (!before) return
    const { first, urls } = before.core
    const core = { ...before.core, first: whole.page, firstCut: whole.cut, urls: lowerUrls.slice(whole.page, first + urls.length) }
    kept.current.set(id, { ...before, core })
  }
  const recapHidden = whole !== null

  // ---- What stands below a chapter's last page ----
  const headed = link && (lowerIsNext ? link.manifest : manifest)
  const headedPages = lowerIsNext ? (lower?.urls.length ?? 0) : core.urls.length
  const aboveManifest = link && !lowerIsNext ? kept.current.get(link.upper)?.manifest : manifest
  // Opened at its last page and not moved in since, it is passed through without being finished.
  const passed = visit.peekFor === chapterId && visit.resumedAt?.chapterId === chapterId && visit.resumedAt.page >= core.first + core.urls.length - 1
  const aboveRead =
    aboveManifest !== undefined &&
    (aboveManifest.completed || finished.current.has(aboveManifest.chapterId) || (lowerIsNext && !incognito && !passed))
  const aboveLabel = aboveManifest ? serverChapterLabel(aboveManifest.label) : ''
  const headedLabel = headed ? serverChapterLabel(headed.label) : ''
  const ownTitle = headed?.title?.replace(NUMBER_IN_TITLE, '')
  const headedTitle = ownTitle && !headedLabel.includes(ownTitle) ? ownTitle : null
  const between = useMemo<ReactNode>(
    () =>
      headedLabel ? (
        <ChapterDivider label={headedLabel} title={headedTitle} aboveLabel={aboveLabel} aboveRead={aboveRead} pages={headedPages} onShowRecap={recapHidden ? () => show.current() : undefined} />
      ) : null,
    [headedLabel, headedTitle, aboveLabel, aboveRead, headedPages, recapHidden],
  )
  const failed = known?.state === 'failed' ? known : null
  // A sitting goes on with its next series instead, from the end screen.
  const failedId = failed?.to ?? null
  useEffect(() => {
    if (failedId !== null) dropUnreadable(failedId)
  }, [failedId])
  const loading = wanted && !lowerIsNext && known?.state !== 'refused' && !failed && target !== null
  const comingLabel = failed ? failed.label : loading ? (ahead?.label ?? null) : null
  const failedInfo = failed?.info ?? null
  const presentLabel = manifest ? serverChapterLabel(manifest.label) : ''
  const tail = useMemo<ReactNode>(
    () =>
      comingLabel ? (
        <ChapterDivider label={serverChapterLabel(comingLabel)} aboveLabel={presentLabel} failed={failedInfo} />
      ) : null,
    [comingLabel, presentLabel, failedInfo],
  )

  const letGo = useCallback(() => setLink(null), [])
  const noRoom = useCallback(
    () => setAnswer({ from: chapterId, to: target, offline, state: 'refused' }),
    [chapterId, target, offline],
  )

  return {
    link,
    kept,
    finished,
    lowerEdges,
    /** The chapter in the strip beside the present one. */
    upper,
    lower,
    beside: besideId !== null && beside ? { chapterId: besideId, manifest: beside, enhance: (lower ?? upper)?.enhance ?? 'off' } : null,
    between,
    /** Below the present chapter: the heading of the joined one, or word of the one still to come. */
    divider: lowerIsNext ? between : tail,
    /** The present chapter's end leads on in the strip, so nothing else opens the next one. */
    runsOn: lowerIsNext || tail !== null,
    /** Another chapter waits for the one above to go. */
    makeRoom: loading && link !== null && !lowerIsNext,
    letGo,
    noRoom,
  }
}

export type JoinedStrip = ReturnType<typeof useJoinedStrip>

/**
 * What happens as the middle of the screen passes from one chapter of the strip to the other. Going down,
 * the chapter above is finished exactly as opening the next one finishes it, which is not at all when its
 * last pages could not be loaded. Going up, it is only looked back into: nothing is written for it until the reader moves inside it.
 */
export function useStripCrossing({
  joined,
  chapterId,
  manifest,
  visit,
  tracking,
  readingCounted,
  holdingProgress,
  saveLeaving,
  adopt,
}: {
  joined: JoinedStrip
  chapterId: number
  manifest: ReaderManifest | undefined
  visit: ChapterVisit
  tracking: boolean
  /** The present chapter counts as read already, by the page on record. */
  readingCounted: boolean
  holdingProgress: () => boolean
  saveLeaving: ChapterChange['saveLeaving']
  adopt: ChapterChange['adopt']
}) {
  /** The chapter asked for. The address takes a draw to follow, and the strip may report again before it. */
  const entering = useRef<number | null>(null)
  // A layout effect: the strip reports again from an effect of its own, which would find it still set.
  useLayoutEffect(() => {
    entering.current = null
  }, [chapterId])

  const latest = useRef<(id: number, page: number, offset: number) => void>(() => {})
  latest.current = (id, page, offset) => {
    const { link, kept, finished, lower, lowerEdges } = joined
    if (!link || !manifest || id === chapterId || entering.current !== null || visit.leavingRef.current) return
    const down = id === link.lower
    if (!down && id !== link.upper) return
    const before = kept.current.get(id)
    const next = before?.manifest ?? (down ? link.manifest : null)
    const edges = before?.edges ?? (down ? lowerEdges : null)
    if (!next || !edges) return
    entering.current = id

    const complete = down && (visit.stripTracker.end?.() ?? 'shown') === 'shown'
    const finishes = down ? (complete || readingCounted) && tracking && !holdingProgress() : readingCounted
    void saveLeaving({ complete })
    const seriesReadCount = manifest.seriesReadCount + (finishes && !manifest.completed ? 1 : 0)
    if (finishes) finished.current.set(chapterId, seriesReadCount)
    const adopted = adopt(
      id,
      {
        ...next,
        completed: next.completed || finished.current.has(id),
        seriesReadCount: Math.max(next.seriesReadCount, seriesReadCount, finished.current.get(id) ?? 0),
      },
      { page, offset, lookBack: !down, credits: edges, fromStart: down && !before && page === lower?.first },
    )
    if (adopted) announce(serverChapterLabel(next.label))
    else entering.current = null
  }
  return useCallback((id: number, page: number, offset: number) => latest.current(id, page, offset), [])
}

/**
 * True when the present chapter was scrolled into so fast that its heading was gone before it could be
 * read. It then gets the card that a chapter opened any other way has.
 */
export function useMissedHeading(chapterId: number, crossed: boolean, root: RefObject<HTMLElement | null>): boolean {
  const [missed, setMissed] = useState<number | null>(null)
  useEffect(() => {
    const heading = crossed && root.current?.querySelector('.reader-divider[data-state="next"]')
    if (!heading) return
    const since = performance.now()
    const observer = new IntersectionObserver((entries) => {
      if (entries.at(-1)?.isIntersecting) return
      observer.disconnect()
      if (performance.now() - since < HEADING_READ_MS) setMissed(chapterId)
    })
    observer.observe(heading)
    return () => {
      observer.disconnect()
      setMissed(null)
    }
  }, [chapterId, crossed, root])
  return missed === chapterId
}
