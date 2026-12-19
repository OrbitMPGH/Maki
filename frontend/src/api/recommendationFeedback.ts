import { useMutation, useQuery, useQueryClient, type InfiniteData, type QueryClient } from '@tanstack/react-query'
import { ApiError, api, apiPost, apiPut, qs } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { RabbitHole } from './rabbitHole'

export interface FeedbackState {
  mangaBakaId: number; suppression: 'none' | 'hidden' | 'dismissed'; exposure: string[]
  dismissedUntilUtc: string | null; revision: number; title: string | null
  sentiment: 'none' | 'liked' | 'disliked'; coverUrl: string | null
  genres: string[] | null; updatedAtUtc: string | null
}

export interface FeedbackActivity {
  id: number; mangaBakaId: number; title: string | null; action: string; occurredAtUtc: string
  stateRevision: number; dismissedUntilUtc: string | null; queueEffect: string
  tasteEffect: string; coverUrl: string | null
}

export interface FeedbackPage<T> {
  items: T[]; nextCursor: number | null; feedbackRevision: number; signalRevision: number
}

export interface AvoidanceLabel {
  label: string; kind: 'tag' | 'genre'; support: number; share: number
  positiveShare: number; positiveSupport: number; shelfCount: number
  examples: { mangaBakaId: number; title: string }[]
}

export interface FeedbackLabData {
  capabilities: {
    feedback: boolean; signalOverrides: boolean; labUi: boolean; personalAddWeighting: boolean; animeSignals: boolean
  }
  versions: { feedbackRevision: number; signalRevision: number }
  rankingMode: 'semantic' | 'fallback'
  summary: {
    visibleShelf: number; personalAdds: number; ratedSources: number; readSources: number
    excluded: number; hidden: number; dismissed: number; exposed: number; liked: number; disliked: number
    pushingDown: number; incognito?: number
  }
  avoids: AvoidanceLabel[]
  sources: {
    mangaBakaId: number; title: string; addedAtUtc: string | null; rating: number | null
    coverUrl: string | null; genres: string[]; isRead: boolean; excluded: boolean
  }[]
  activity: FeedbackPage<FeedbackActivity>
  steering?: SteeringSeed[]
  recommendationAdds?: RecommendationAdds | null
}

export interface SteeringSeed {
  mangaBakaId: number; title: string; coverUrl: string | null; weight: number
  source: 'rating' | 'sofar' | 'liked' | 'finished' | 'read' | 'added'; value: number | null
}

export interface RecommendationAdds {
  added: number; started: number; finished: number
  waiting: { seriesId: number; title: string; coverUrl: string | null }[]
}

export interface FeedbackMutation {
  changed: boolean; eventId: number | null; state: FeedbackState
  feedbackRevision: number; signalRevision: number
  queueEffect: string; tasteEffect: string; feedbackEffect: string; shortlistRemoved: boolean
}

export interface FranchiseFeedbackResult {
  changed: number; titles: { mangaBakaId: number; title: string | null }[]
  feedbackRevision: number; skipped?: number; shortlistRemoved: boolean
}

export interface SignalOverrideState { mangaBakaId: number; ignoreAsSeed: boolean; revision: number }
export interface SignalOverrideMutation { changed: boolean; state: SignalOverrideState; signalRevision: number }

const affectedKeys = [
  'feedback-lab', 'feedback-states', 'feedback-state', 'feedback-activity', 'signal-overrides',
  'recommendations', 'discover-recent-activity', 'discover-side-interests',
  'discover-cohort', 'discover-rails', 'discover-feed', 'discover-genres',
  'taste-insights', 'taste-profile', 'series-related', 'series-similar', 'home',
  'anime-signals', 'custom-rail-items', 'shortlist-ids', 'shortlist', 'rabbit-hole', 'discover-weekly',
]
const stateKeys = [
  'feedback-lab', 'feedback-states', 'feedback-state', 'feedback-activity', 'signal-overrides',
  'shortlist-ids', 'shortlist', 'discover-weekly',
]
const outputKeys = [
  'recommendations', 'discover-recent-activity', 'discover-side-interests',
  'discover-cohort', 'discover-rails', 'discover-feed', 'discover-genres',
  'taste-insights', 'series-related', 'series-similar', 'custom-rail-items', 'rabbit-hole',
]
const RESTORE_ACTIONS = new Set(['clear-suppression', 'clear-exposure', 'clear-sentiment'])
const REMOVE_ACTIONS = new Set(['hide', 'dismiss', 'mark-exposed', 'like', 'dislike'])
const SENTIMENT_MAP: Record<string, FeedbackState['sentiment']> = {
  like: 'liked',
  dislike: 'disliked',
  'clear-sentiment': 'none',
}
const pendingOptimistic = new Map<number, string>()
const pendingStateOptimistic = new Map<number, string>()

function withoutHopPick(value: unknown, id: number): unknown {
  const hole = value as RabbitHole | undefined
  if (!hole || !Array.isArray(hole.lanes) || !Array.isArray(hole.mixed)) return value
  const isIt = (item: { providerId: string }) => Number(item.providerId) === id
  if (!hole.mixed.some((p) => isIt(p.item)) && !hole.lanes.some((l) => l.items.some(isIt))) return value
  return {
    ...hole,
    lanes: hole.lanes.map((l) => ({ ...l, items: l.items.filter((i) => !isIt(i)) })).filter((l) => l.items.length > 0),
    mixed: hole.mixed.filter((p) => !isIt(p.item)),
  }
}

const withoutPick = (queryKey: readonly unknown[], value: unknown, id: number): unknown =>
  queryKey[0] === 'rabbit-hole' ? withoutHopPick(value, id) : withoutTitle(value, id)

function withoutTitle(value: unknown, id: number): unknown {
  if (Array.isArray(value)) {
    let changed = false
    const next: unknown[] = []
    for (const item of value) {
      if (item && typeof item === 'object' && 'providerId' in item && Number(item.providerId) === id) {
        changed = true
        continue
      }
      const updated = withoutTitle(item, id)
      if (updated !== item) changed = true
      next.push(updated)
    }
    return changed ? next : value
  }
  if (!value || typeof value !== 'object') return value
  const obj = value as Record<string, unknown>
  if (Array.isArray(obj.pages)) {
    const restart = obj.pages.findLastIndex(
      (p) => p && typeof p === 'object' && (p as Record<string, unknown>).restartRequired === true,
    )
    const activeStart = restart > 0 ? restart : 0
    let removedSimilar = 0
    let anyPageChanged = false
    const pages = obj.pages.map((page, idx) => {
      if (idx < activeStart) return page
      const rec = page && typeof page === 'object' ? (page as Record<string, unknown>) : null
      const before = rec && Array.isArray(rec.similar) ? rec.similar.length : -1
      const nextPage = withoutTitle(page, id)
      if (nextPage === page) return page
      anyPageChanged = true
      if (before >= 0) removedSimilar += before - ((nextPage as Record<string, unknown>).similar as unknown[]).length
      return nextPage
    })
    if (!anyPageChanged) return value
    const adjustedPages = removedSimilar > 0
      ? pages.map((p, idx) =>
          idx >= activeStart && p && typeof p === 'object' && typeof (p as Record<string, unknown>).totalSimilar === 'number'
            ? { ...(p as Record<string, unknown>), totalSimilar: Math.max(0, ((p as Record<string, unknown>).totalSimilar as number) - removedSimilar) }
            : p,
        )
      : pages
    return { ...obj, pages: adjustedPages }
  }
  let changed = false
  const nextObj: Record<string, unknown> = {}
  for (const [k, item] of Object.entries(obj)) {
    const updated = withoutTitle(item, id)
    if (updated !== item) changed = true
    nextObj[k] = updated
  }
  return changed ? nextObj : value
}

async function fetchFeedbackState(id: number): Promise<FeedbackState | null> {
  try {
    return await api<FeedbackState>(`/recommendations/feedback/${id}`)
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return null
    throw error
  }
}

export const useFeedbackLab = () => useApiQuery<FeedbackLabData>(['feedback-lab'], '/recommendations/feedback-lab')

export const useFeedbackStates = (cursor?: number, sort?: 'recent' | 'title') =>
  useQuery({
    queryKey: ['feedback-states', cursor, sort],
    queryFn: ({ signal }) =>
      api<FeedbackPage<FeedbackState>>(`/recommendations/feedback${qs({ limit: 100, cursor: cursor || undefined, sort })}`, { signal }),
  })

export const useFeedbackState = (id: number) =>
  useQuery({
    queryKey: ['feedback-state', id],
    enabled: Number.isSafeInteger(id) && id > 0,
    queryFn: () => fetchFeedbackState(id),
  })

export async function currentFeedbackRevision(client: QueryClient, id: number): Promise<number> {
  const state = await client.fetchQuery({
    queryKey: ['feedback-state', id],
    staleTime: 0,
    queryFn: () => fetchFeedbackState(id),
  })
  return state?.revision ?? 0
}

export const useFeedbackActivity = (cursor?: number) =>
  useQuery({
    queryKey: ['feedback-activity', cursor],
    queryFn: ({ signal }) =>
      api<FeedbackPage<FeedbackActivity>>(`/recommendations/feedback/activity${qs({ limit: 40, cursor: cursor || undefined })}`, { signal }),
  })

export const useSignalOverrides = () =>
  useApiQuery<SignalOverrideState[]>(['signal-overrides'], '/recommendations/signal-overrides')

/**
 * `lazy` refetches only feedback state and marks rails/feeds stale for next mount (optimistic patch already updated them).
 * `full` refetches everything because restored titles cannot be predicted client-side.
 */
function useRefreshRecommendations() {
  const client = useQueryClient()
  return (scope: 'full' | 'lazy' = 'full') => {
    // Trim inactive multi-page feeds so returning to Discover refetches 1 page instead of up to 25.
    for (const query of client.getQueryCache().findAll({ queryKey: ['recommendations'], type: 'inactive' })) {
      const data = query.state.data as InfiniteData<unknown> | undefined
      if (data && Array.isArray(data.pages) && data.pages.length > 1) {
        client.setQueryData(query.queryKey, {
          pages: data.pages.slice(0, 1),
          pageParams: Array.isArray(data.pageParams) ? data.pageParams.slice(0, 1) : data.pageParams,
        })
      }
    }
    for (const key of affectedKeys) {
      void client.invalidateQueries({
        queryKey: [key],
        refetchType: scope === 'lazy' && !stateKeys.includes(key) ? 'none' : 'active',
      })
    }
  }
}

export function useMutateFeedback() {
  const refresh = useRefreshRecommendations()
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ...body }: {
      id: number; action: string; medium?: string; expectedRevision: number; clientMutationId: string
    }) => apiPut<FeedbackMutation>(`/recommendations/feedback/${id}`, body),
    onMutate: async (cmd) => {
      const nextSentiment = SENTIMENT_MAP[cmd.action] ?? null
      let stateSnapshot: { prev: FeedbackState | null | undefined; stored: FeedbackState | null | undefined } | null = null
      if (nextSentiment !== null) {
        pendingStateOptimistic.set(cmd.id, cmd.clientMutationId)
        await client.cancelQueries({ queryKey: ['feedback-state', cmd.id] })
        const prev = client.getQueryData<FeedbackState | null>(['feedback-state', cmd.id])
        const optimistic: FeedbackState = prev
          ? { ...prev, sentiment: nextSentiment, suppression: nextSentiment === 'disliked' ? 'hidden' : prev.suppression }
          : {
              mangaBakaId: cmd.id, suppression: nextSentiment === 'disliked' ? 'hidden' : 'none', exposure: [],
              dismissedUntilUtc: null, revision: cmd.expectedRevision, title: null, sentiment: nextSentiment,
              coverUrl: null, genres: null, updatedAtUtc: null,
            }
        stateSnapshot = { prev, stored: client.setQueryData<FeedbackState | null>(['feedback-state', cmd.id], optimistic) }
      }

      const snapshots: [readonly unknown[], unknown, unknown][] = []
      if (REMOVE_ACTIONS.has(cmd.action)) {
        pendingOptimistic.set(cmd.id, cmd.clientMutationId)
        for (const key of outputKeys) {
          await client.cancelQueries({ queryKey: [key] })
          for (const [queryKey, value] of client.getQueriesData({ queryKey: [key] })) {
            const optimistic = withoutPick(queryKey, value, cmd.id)
            if (optimistic === value) continue
            client.setQueryData(queryKey, optimistic)
            snapshots.push([queryKey, value, client.getQueryData(queryKey)])
          }
        }
      }
      return { snapshots, stateSnapshot }
    },
    onError: (_err, cmd, ctx) => {
      if (ctx?.stateSnapshot && pendingStateOptimistic.get(cmd.id) === cmd.clientMutationId) {
        pendingStateOptimistic.delete(cmd.id)
        if (client.getQueryData(['feedback-state', cmd.id]) === ctx.stateSnapshot.stored) {
          if (ctx.stateSnapshot.prev === undefined) client.removeQueries({ queryKey: ['feedback-state', cmd.id], exact: true })
          else client.setQueryData(['feedback-state', cmd.id], ctx.stateSnapshot.prev)
        }
      }
      if (pendingOptimistic.get(cmd.id) === cmd.clientMutationId) {
        pendingOptimistic.delete(cmd.id)
        for (const [queryKey, value, optimistic] of ctx?.snapshots ?? []) {
          if (client.getQueryData(queryKey) !== optimistic) continue
          let restored = value
          for (const pendingId of pendingOptimistic.keys()) restored = withoutPick(queryKey, restored, pendingId)
          client.setQueryData(queryKey, restored)
        }
      }
      refresh('lazy')
    },
    onSuccess: (result, cmd) => {
      if (pendingStateOptimistic.get(cmd.id) === cmd.clientMutationId) pendingStateOptimistic.delete(cmd.id)
      client.setQueryData(['feedback-state', cmd.id], result.state)
      if (pendingOptimistic.get(cmd.id) === cmd.clientMutationId) pendingOptimistic.delete(cmd.id)
      refresh(RESTORE_ACTIONS.has(cmd.action) ? 'full' : 'lazy')
    },
    meta: { silent: true },
  })
}

export function useMutateFranchiseFeedback() {
  const refresh = useRefreshRecommendations()
  return useApiMutation(
    ({ id, ...body }: { id: number; action: 'hide' | 'dismiss'; clientMutationId: string }) =>
      apiPost<FranchiseFeedbackResult>(`/recommendations/feedback/${id}/franchise`, body),
    { onSuccess: () => refresh(), meta: { silent: true } },
  )
}

export function useUndoFeedback() {
  const refresh = useRefreshRecommendations()
  return useApiMutation(
    ({ eventId, ...body }: { eventId: number; expectedRevision: number; clientMutationId: string }) =>
      apiPost<FeedbackMutation>(`/recommendations/feedback/events/${eventId}/undo`, body),
    { onSuccess: () => refresh(), meta: { silent: true } },
  )
}

export function useMutateSignalOverride() {
  const refresh = useRefreshRecommendations()
  return useApiMutation(
    ({ id, ...body }: { id: number; ignoreAsSeed: boolean; expectedRevision: number; clientMutationId: string }) =>
      apiPut<SignalOverrideMutation>(`/recommendations/signal-overrides/${id}`, body),
    { onSuccess: () => refresh(), meta: { silent: true } },
  )
}

export { affectedKeys }
