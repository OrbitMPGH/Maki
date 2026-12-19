import { useEffect, useRef } from 'react'
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query'
import { api, apiPost, currentSession } from './client'
import { useApiQuery } from './queryHelpers'
import type { RecommendationItem } from './hooks'

export interface WeeklyReason {
  key: 'feel' | 'coread' | 'theme' | 'readers' | 'shelf'
  term: string | null; title: string | null; titleId: string | null
}

export interface WeeklyPick {
  position: number; item: RecommendationItem; type: string | null
  authors: string[]; genres: string[]; reason: WeeklyReason | null
}

export type WeeklyState = 'Ready' | 'InsufficientSignals' | 'CatalogueUnavailable' | 'NoMatches' | 'Missing'

export interface WeeklyIssue {
  week: string; currentWeek: string; isCurrent: boolean; nextRefreshUtc: string
  state: WeeklyState; generatedAtUtc: string | null; picks: WeeklyPick[]
  earlierWeek: string | null; laterWeek: string | null
}

export interface WeeklyHistoryEntry {
  week: string; count: number; ids: number[]
  thumbs: { providerId: string; thumbUrl: string | null; thumbHash: string | null }[]
}

interface WeeklyHistoryPage { weeks: WeeklyHistoryEntry[]; nextCursor: string | null }

export const discoverWeeklyKey = (week: string | null) => ['discover-weekly', week ?? 'current'] as const

const CHECK_MS = 60_000
const STALE_MS = 10 * 60_000

export function useDiscoverWeekly(week: string | null, enabled = true) {
  const client = useQueryClient()
  const query = useApiQuery<WeeklyIssue>(
    discoverWeeklyKey(week),
    week ? `/recommendations/weekly/${week}` : '/recommendations/weekly',
    { enabled, staleTime: STALE_MS, refetchOnWindowFocus: week === null, refetchOnReconnect: week === null },
  )
  const next = query.data?.isCurrent ? query.data.nextRefreshUtc : null
  useEffect(() => {
    const due = next ? Date.parse(next) : NaN
    if (!Number.isFinite(due)) return
    // Poll every minute + on tab return because a single long setTimeout drifts across sleep.
    const check = () => {
      if (Date.now() >= due) void client.invalidateQueries({ queryKey: ['discover-weekly'] })
    }
    const timer = window.setInterval(check, CHECK_MS)
    document.addEventListener('visibilitychange', check)
    return () => {
      window.clearInterval(timer)
      document.removeEventListener('visibilitychange', check)
    }
  }, [client, next])
  return query
}

export function useDiscoverWeeklyHistory(enabled: boolean) {
  return useInfiniteQuery({
    queryKey: ['discover-weekly', 'history'],
    queryFn: ({ pageParam }) =>
      api<WeeklyHistoryPage>(`/recommendations/weekly/history${pageParam ? `?cursor=${encodeURIComponent(pageParam)}` : ''}`),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
    enabled,
    staleTime: STALE_MS,
  })
}

const SEEN_RATIO = 0.5
const SEEN_MS = 1000
const BATCH_MAX = 100
const FLUSH_MS = 5000

const pending = new Set<number>()
const sent = new Set<number>()
let flushTimer: number | undefined
let queuedSession = currentSession()

function sameSession(): boolean {
  const session = currentSession()
  if (session === queuedSession) return true
  queuedSession = session
  pending.clear()
  sent.clear()
  return false
}

function flush() {
  flushTimer = undefined
  if (!sameSession() || pending.size === 0) return
  const ids = [...pending].slice(0, BATCH_MAX)
  for (const id of ids) {
    pending.delete(id)
    sent.add(id)
  }
  void apiPost('/recommendations/weekly/impressions', { ids }).catch(() => {})
  if (pending.size > 0) flushTimer = window.setTimeout(flush, FLUSH_MS)
}

function queue(id: number) {
  sameSession()
  if (!Number.isSafeInteger(id) || id <= 0 || sent.has(id)) return
  pending.add(id)
  flushTimer ??= window.setTimeout(flush, FLUSH_MS)
}

const watched = new Map<Element, { id: number; timer: number | undefined }>()
let observer: IntersectionObserver | null = null

if (typeof document !== 'undefined') {
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState !== 'hidden') return
    for (const w of watched.values()) {
      if (w.timer !== undefined) window.clearTimeout(w.timer)
      w.timer = undefined
    }
    flush()
  })
}

function unwatch(el: Element) {
  const w = watched.get(el)
  if (w?.timer !== undefined) window.clearTimeout(w.timer)
  watched.delete(el)
  observer?.unobserve(el)
}

function sharedObserver(): IntersectionObserver {
  return (observer ??= new IntersectionObserver(
    (entries) => {
      for (const entry of entries) {
        const w = watched.get(entry.target)
        if (!w) continue
        if (entry.intersectionRatio >= SEEN_RATIO && document.visibilityState === 'visible') {
          w.timer ??= window.setTimeout(() => {
            w.timer = undefined
            if (document.visibilityState !== 'visible') return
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
  ))
}

export function useSeenCard<T extends Element>(providerId: string | undefined, enabled = true) {
  const ref = useRef<T | null>(null)
  useEffect(() => {
    const el = ref.current
    const id = Number(providerId)
    sameSession()
    if (!enabled || !el || !Number.isSafeInteger(id) || id <= 0 || sent.has(id) || typeof IntersectionObserver === 'undefined') {
      return
    }
    watched.set(el, { id, timer: undefined })
    sharedObserver().observe(el)
    return () => unwatch(el)
  }, [providerId, enabled])
  return ref
}
