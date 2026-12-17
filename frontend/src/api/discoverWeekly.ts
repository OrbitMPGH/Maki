import { useEffect, useRef } from 'react'
import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from './client'
import type { RecommendationItem } from './hooks'

/** Why a pick was chosen. The client words it; the server only says which kind and what it can name. */
export interface WeeklyReason {
  key: 'feel' | 'coread' | 'theme' | 'readers' | 'shelf'
  /** The story tag a `theme` reason names. */
  term: string | null
  /** One of the reader's own titles the reason names, when one is still visible to them. */
  title: string | null
  titleId: string | null
}

export interface WeeklyPick {
  position: number
  item: RecommendationItem
  /** The work's format (manga, manhwa, ...), when the catalogue has one. */
  type: string | null
  authors: string[]
  genres: string[]
  reason: WeeklyReason | null
}

export type WeeklyState = 'Ready' | 'InsufficientSignals' | 'CatalogueUnavailable' | 'NoMatches' | 'Missing'

export interface WeeklyIssue {
  /** The Monday shown, yyyy-MM-dd. */
  week: string
  currentWeek: string
  isCurrent: boolean
  /** When the next week starts, as a UTC instant. */
  nextRefreshUtc: string
  state: WeeklyState
  generatedAtUtc: string | null
  picks: WeeklyPick[]
  earlierWeek: string | null
  laterWeek: string | null
}

export interface WeeklyHistoryEntry {
  week: string
  count: number
  ids: number[]
  thumbs: { providerId: string; thumbUrl: string | null; thumbHash: string | null }[]
}

interface WeeklyHistoryPage {
  weeks: WeeklyHistoryEntry[]
  nextCursor: string | null
}

/** One key for both placements, so Home and Discover always show the same week the same way. */
export const discoverWeeklyKey = (week: string | null) => ['discover-weekly', week ?? 'current'] as const

/** The longest a timer is trusted for; past it the query refetches on its own focus and reconnect anyway. */
const MAX_TIMER_MS = 24 * 60 * 60 * 1000

/**
 * A week of Discover Weekly. `week` null is the current one. Refetches when the window regains
 * focus or the connection returns (a laptop waking on a Monday), and once the next week starts.
 */
export function useDiscoverWeekly(week: string | null, enabled = true) {
  const client = useQueryClient()
  const query = useQuery({
    queryKey: discoverWeeklyKey(week),
    queryFn: () => api<WeeklyIssue>(week ? `/recommendations/weekly/${week}` : '/recommendations/weekly'),
    enabled,
    staleTime: 10 * 60 * 1000,
    refetchOnWindowFocus: week === null,
    refetchOnReconnect: week === null,
  })
  const next = query.data?.isCurrent ? query.data.nextRefreshUtc : null
  useEffect(() => {
    if (!next) return
    const wait = Date.parse(next) - Date.now()
    if (!Number.isFinite(wait) || wait > MAX_TIMER_MS) return
    const timer = window.setTimeout(
      () => void client.invalidateQueries({ queryKey: ['discover-weekly'] }),
      Math.max(1000, wait + 1000),
    )
    return () => window.clearTimeout(timer)
  }, [client, next])
  return query
}

/** Earlier weeks for the Previous weeks menu, newest first, a page at a time. */
export function useDiscoverWeeklyHistory(enabled: boolean) {
  return useInfiniteQuery({
    queryKey: ['discover-weekly', 'history'],
    queryFn: ({ pageParam }) =>
      api<WeeklyHistoryPage>(
        `/recommendations/weekly/history${pageParam ? `?cursor=${encodeURIComponent(pageParam)}` : ''}`,
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
    enabled,
    staleTime: 10 * 60 * 1000,
  })
}

/** At least this share of a card on screen... */
const SEEN_RATIO = 0.5
/** ...for this long counts as seen. */
const SEEN_MS = 1000
/** Ids are sent in batches, at most this many, and at most this often. */
const BATCH_MAX = 100
const FLUSH_MS = 5000

const pending = new Set<number>()
const sent = new Set<number>()
let flushTimer: number | undefined

function flush() {
  flushTimer = undefined
  if (pending.size === 0) return
  const ids = [...pending].slice(0, BATCH_MAX)
  for (const id of ids) {
    pending.delete(id)
    sent.add(id)
  }
  void api('/recommendations/weekly/impressions', { method: 'POST', body: JSON.stringify({ ids }) }).catch(() => {
    // A lost batch only means Discover Weekly may offer one of these titles; nothing to tell anyone.
  })
  if (pending.size > 0) flushTimer = window.setTimeout(flush, FLUSH_MS)
}

function queue(id: number) {
  if (!Number.isSafeInteger(id) || id <= 0 || sent.has(id)) return
  pending.add(id)
  flushTimer ??= window.setTimeout(flush, FLUSH_MS)
}

if (typeof document !== 'undefined') {
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden') flush()
  })
}

interface Watched {
  id: number
  timer: number | undefined
}

const watched = new Map<Element, Watched>()
let observer: IntersectionObserver | null = null

/** One observer for every card: Discover mounts a few hundred at once. */
function sharedObserver(): IntersectionObserver {
  observer ??= new IntersectionObserver(
    (entries) => {
      for (const entry of entries) {
        const w = watched.get(entry.target)
        if (!w) continue
        if (entry.intersectionRatio >= SEEN_RATIO && document.visibilityState === 'visible') {
          w.timer ??= window.setTimeout(() => {
            queue(w.id)
            unwatch(entry.target)
          }, SEEN_MS)
        } else if (w.timer !== undefined) {
          window.clearTimeout(w.timer)
          w.timer = undefined
        }
      }
    },
    { threshold: [0, SEEN_RATIO] },
  )
  return observer
}

function unwatch(el: Element) {
  const w = watched.get(el)
  if (w?.timer !== undefined) window.clearTimeout(w.timer)
  watched.delete(el)
  observer?.unobserve(el)
}

/**
 * Records a discovery card the reader actually saw: at least half on screen for a second while the
 * tab is visible. Prefetched and offscreen cards never count. Kept separate from feedback on the
 * server, and used only so Discover Weekly does not offer a title the reader just scrolled past.
 * Returns a ref for the card's root element.
 */
export function useSeenCard<T extends Element>(providerId: string | undefined, enabled = true) {
  const ref = useRef<T | null>(null)
  useEffect(() => {
    const el = ref.current
    const id = Number(providerId)
    if (!enabled || !el || !Number.isSafeInteger(id) || id <= 0 || sent.has(id) || typeof IntersectionObserver === 'undefined') {
      return
    }
    watched.set(el, { id, timer: undefined })
    sharedObserver().observe(el)
    return () => unwatch(el)
  }, [providerId, enabled])
  return ref
}
