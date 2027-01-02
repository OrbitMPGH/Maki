import { useSyncExternalStore } from 'react'

/** What a card shows of a title added during this visit. */
export type FollowedMark = 'adding' | 'onItsWay' | 'ready'

/**
 * The marks alone, so a cover can read them without loading what follows the adds
 * (`lib/followedAddsStore.ts` and `components/discover/followAdds.tsx`, which come with the window).
 */
let marks: ReadonlyMap<string, FollowedMark> = new Map()
const markListeners = new Set<() => void>()

export function setFollowedMarks(next: ReadonlyMap<string, FollowedMark>): void {
  marks = next
  for (const listener of markListeners) listener()
}

function subscribe(listener: () => void) {
  markListeners.add(listener)
  return () => {
    markListeners.delete(listener)
  }
}

/** Null for a title that wasn't added during this visit, that nothing is on its way for, or that was opened since. */
export function useFollowedAdd(providerId: string): FollowedMark | null {
  return useSyncExternalStore(subscribe, () => marks.get(providerId) ?? null)
}

export interface FollowedAddsNews {
  /** A series left the library, whoever removed it. */
  removed: (seriesId: number) => void
  /** The app shows another address. */
  path: (pathname: string) => void
}

let news: FollowedAddsNews | null = null
let pathname = window.location.pathname

/** What the rest of the app tells about followed adds. Nobody listens before the first add. */
export const followedAddsNews: FollowedAddsNews = {
  removed: (seriesId) => news?.removed(seriesId),
  path: (next) => {
    pathname = next
    news?.path(next)
  },
}

/** The address the app shows now. */
export const shownPathname = () => pathname

export function listenForFollowedAdds(listener: FollowedAddsNews): void {
  news = listener
}
