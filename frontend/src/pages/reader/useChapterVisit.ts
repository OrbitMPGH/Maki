import { useCallback, useRef, useState, type Dispatch, type SetStateAction } from 'react'
import { createStripTracker, type StripResume } from './stripPosition'

/**
 * Which edges this visit leaves credit pages out of. The start when they were known before the
 * first render, or arrived while the reader was still on the part they leave out; the end once
 * known (null until then), unless the reader is already past where it begins. `cut` is whether the
 * end may also cut the last page shown short, false when a late answer found the cut on screen.
 */
export interface CreditsVisit {
  chapterId: number
  head: boolean
  tail: boolean | null
  cut?: boolean
  /** Became the present chapter while already on screen, so a late answer may not take its start away. */
  adopted?: boolean
}

/** Where a chapter already on screen is when it becomes the present one. */
export interface AdoptedPlace {
  /** From 0, as the chapter's own pages count. */
  page: number
  /** How far down that page the top of the screen is, 0 to 1. */
  offset?: number
  /** Only passed through: nothing is written until the reader moves on, and no recap is offered. */
  lookBack?: boolean
  /** The edges the strip already leaves out. `tail` null while the credit pages are not known. */
  credits?: Pick<CreditsVisit, 'head' | 'tail' | 'cut'>
  /** Drawn from its first page shown, the only time a recap is offered. */
  fromStart?: boolean
}

export interface Adoption extends AdoptedPlace {
  chapterId: number
  credits: Pick<CreditsVisit, 'head' | 'tail' | 'cut'>
  fromStart: boolean
}

/** What the reader knows about its visit to the present chapter. A chapter opens by a resume (`useResume`) or an adoption. */
export function useChapterVisit(
  chapterId: number,
  setPage: Dispatch<SetStateAction<number>>,
  setHalf: Dispatch<SetStateAction<0 | 1>>,
) {
  /** The chapter whose saved position has been applied; gates every progress write. */
  const [resumedFor, setResumedFor] = useState<number | null>(null)
  /** The chapter opened at its first page this visit, the only time a recap is offered. */
  const [startedFor, setStartedFor] = useState<number | null>(null)
  const [recap, setRecap] = useState<{ chapterId: number; phase: 'offer' | 'skipped' | 'done' } | null>(null)
  const [creditsVisit, setCreditsVisit] = useState<CreditsVisit | null>(null)
  /** The chapter whose first render stopped waiting for its credit pages. */
  const [creditsWaited, setCreditsWaited] = useState<number | null>(null)
  /** The chapter whose hidden pages were shown again this visit. */
  const [creditsShown, setCreditsShown] = useState<number | null>(null)
  const [stripTracker] = useState(createStripTracker)
  const [resumedAt, setResumedAt] = useState<StripResume | null>(null)
  // The chapter that opened at an asked page: that page is a look back, not a place to save.
  const [peekFor, setPeekFor] = useState<number | null>(null)
  const [atEnd, setAtEnd] = useState(false)
  const [endChapter, setEndChapter] = useState<number | null>(null)
  /** The end screen came up from the toolbar's next chapter button, maybe mid-chapter, so leaving it finishes nothing by itself. */
  const [endEarly, setEndEarly] = useState(false)
  // The chapter this visit ran off the end of. Sticky, so "Stay here" and paging back cannot take
  // the completion back out of a write that has not gone out yet.
  const [finishedFor, setFinishedFor] = useState<number | null>(null)
  // Set just before navigating to a *previous* chapter: stepping backward off page 1 should land
  // on that chapter's last page, not wherever it was last resumed (page 1 for a completed one).
  const enterAtEndRef = useRef(false)
  const leavingRef = useRef(false)
  const lastTransitionRef = useRef(0)
  const changingChapterRef = useRef(false)
  // A link to one page (Last pages on the series page and Home) opens the chapter there instead of
  // at its saved place, once. From 1, as the strip labels pages.
  const askedPageRef = useRef<{ chapterId: number; page: number } | null>(null)

  const [adopting, setAdopting] = useState<Adoption | null>(null)
  /** Null forgets one whose chapter never became the address. */
  const adopt = useCallback((next: Adoption | null) => setAdopting(next), [])
  // While drawing, not in an effect: the draw the address changes in has to know the new page
  // already, or the page being left would be written as the new chapter's position.
  if (adopting?.chapterId === chapterId) {
    const { page, offset = 0, lookBack = false, credits, fromStart } = adopting
    setAdopting(null)
    setPage(page)
    setHalf(0)
    setResumedFor(chapterId)
    setResumedAt({ chapterId, page, offset })
    setStartedFor(fromStart && !lookBack ? chapterId : null)
    setPeekFor(lookBack ? chapterId : null)
    setCreditsVisit({ chapterId, adopted: true, ...credits })
    setRecap(null)
    setFinishedFor(null)
    setAtEnd(false)
    setEndEarly(false)
  }

  return {
    resumedFor,
    setResumedFor,
    startedFor,
    setStartedFor,
    recap,
    setRecap,
    creditsVisit,
    setCreditsVisit,
    creditsWaited,
    setCreditsWaited,
    creditsShown,
    setCreditsShown,
    stripTracker,
    resumedAt,
    setResumedAt,
    peekFor,
    setPeekFor,
    atEnd,
    setAtEnd,
    endChapter,
    setEndChapter,
    endEarly,
    setEndEarly,
    finishedFor,
    setFinishedFor,
    enterAtEndRef,
    leavingRef,
    lastTransitionRef,
    changingChapterRef,
    askedPageRef,
    adopt,
  }
}

export type ChapterVisit = ReturnType<typeof useChapterVisit>
