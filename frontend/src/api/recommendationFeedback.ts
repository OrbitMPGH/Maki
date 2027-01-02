import {
  useMutation, useQuery, useQueryClient, type InfiniteData, type QueryClient, type UseMutationOptions,
} from '@tanstack/react-query'
import { apiPost, apiPut, useApiQuery } from './apiHelpers'
import { ApiError, api } from './client'
import { randomUUID } from '../lib/uuid'
import type { RabbitHole } from './rabbitHole'
import type { RemovedShortlistEntry } from './shortlist'

export interface FeedbackState {
  mangaBakaId: number
  suppression: 'none' | 'hidden' | 'dismissed'
  exposure: string[]
  dismissedUntilUtc: string | null
  revision: number
  title: string | null
  sentiment: 'none' | 'liked' | 'disliked'
  coverUrl: string | null
  genres: string[] | null
  updatedAtUtc: string | null
}

export interface FeedbackActivity {
  id: number
  mangaBakaId: number
  title: string | null
  action: string
  occurredAtUtc: string
  stateRevision: number
  dismissedUntilUtc: string | null
  queueEffect: string
  tasteEffect: string
  coverUrl: string | null
}

export interface FeedbackPage<T> {
  items: T[]
  nextCursor: number | null
  feedbackRevision: number
  signalRevision: number
}

/** One thing the titles a reader pushed down have in common. Display only; see TasteAvoidanceService. */
export interface AvoidanceLabel {
  label: string
  kind: 'tag' | 'genre'
  support: number
  share: number
  /** The same share of the reader's own shelf. A chip only appears when it is well below `share`. */
  positiveShare: number
  positiveSupport: number
  shelfCount: number
  examples: { mangaBakaId: number; title: string }[]
}

export interface FeedbackLabData {
  capabilities: {
    feedback: boolean; signalOverrides: boolean; labUi: boolean; personalAddWeighting: boolean
    animeSignals: boolean
  }
  versions: { feedbackRevision: number; signalRevision: number }
  rankingMode: 'semantic' | 'fallback'
  summary: {
    visibleShelf: number; personalAdds: number; ratedSources: number; readSources: number
    excluded: number; hidden: number; dismissed: number; exposed: number; liked: number; disliked: number
    pushingDown: number
    /** Fully incognito series, left off the shelf count. Absent from an older server. */
    incognito?: number
  }
  avoids: AvoidanceLabel[]
  sources: {
    mangaBakaId: number; title: string; addedAtUtc: string | null; rating: number | null
    coverUrl: string | null; genres: string[]; isRead: boolean; excluded: boolean
  }[]
  activity: FeedbackPage<FeedbackActivity>
  /** The shelf series weighing most in the recommendations, then the ones below neutral. */
  steering?: SteeringSeed[]
  /** What became of series added from a recommendation. Null under three such adds. */
  recommendationAdds?: RecommendationAdds | null
}

export interface SteeringSeed {
  mangaBakaId: number
  title: string
  coverUrl: string | null
  /** 1.0 is neutral. */
  weight: number
  source: 'rating' | 'sofar' | 'liked' | 'finished' | 'read' | 'added'
  /** The rating, or the chapters read, behind the weight. */
  value: number | null
  /** Set when a last read long ago, or at an unknown time, took the weight below neutral. */
  aged?: 'old' | 'undated' | null
}

export interface RecommendationAdds {
  added: number
  started: number
  finished: number
  waiting: { seriesId: number; title: string; coverUrl: string | null }[]
}

export interface FeedbackMutation {
  changed: boolean
  eventId: number | null
  state: FeedbackState
  feedbackRevision: number
  signalRevision: number
  queueEffect: string
  tasteEffect: string
  feedbackEffect: string
  /** A hide or thumbs down took the title off the caller's shortlist. */
  shortlistRemoved: boolean
  /** The entries it took, for Undo to put back. */
  shortlistEntries?: RemovedShortlistEntry[] | null
}

export interface FranchiseFeedbackResult {
  changed: number
  titles: { mangaBakaId: number; title: string | null }[]
  feedbackRevision: number
  skipped?: number
  shortlistRemoved: boolean
}

export interface SignalOverrideState {
  mangaBakaId: number
  ignoreAsSeed: boolean
  revision: number
}

export interface SignalOverrideMutation {
  changed: boolean
  state: SignalOverrideState
  signalRevision: number
}

const affectedKeys = [
  'feedback-lab', 'feedback-states', 'feedback-state', 'feedback-activity', 'signal-overrides',
  'recommendations', 'discover-recent-activity', 'discover-side-interests',
  'discover-cohort', 'discover-rails', 'discover-feed', 'discover-genres',
  'taste-insights', 'taste-profile', 'series-story', 'series-similar', 'home',
  'anime-signals', 'custom-rail-items', 'shortlist-ids', 'shortlist', 'rabbit-hole', 'discover-weekly',
  'creator',
]
// The shortlist is here because a hide or thumbs down, and an add, delete the entry on the server.
// Discover Weekly refetches rather than dropping the title optimistically: only a hide or dismiss
// takes a pick out of a week, and the read is a stored list, not a scan.
const stateKeys = [
  'feedback-lab', 'feedback-states', 'feedback-state', 'feedback-activity', 'signal-overrides',
  'shortlist-ids', 'shortlist', 'discover-weekly',
]
const outputKeys = [
  'recommendations', 'discover-recent-activity', 'discover-side-interests',
  'discover-cohort', 'discover-rails', 'discover-feed', 'discover-genres',
  'taste-insights', 'series-story', 'series-similar', 'custom-rail-items', 'rabbit-hole',
]
const restoresTitle = (action: string) =>
  action === 'clear-suppression' || action === 'clear-exposure' || action === 'clear-sentiment'
const pendingOptimistic = new Map<number, string>()
const pendingStateOptimistic = new Map<number, string>()

function optimisticSentimentFor(action: string): FeedbackState['sentiment'] | null {
  if (action === 'like') return 'liked'
  if (action === 'dislike') return 'disliked'
  if (action === 'clear-sentiment') return 'none'
  return null
}

/**
 * A "Where next" answer without one title: its lanes drop it (and a lane left empty goes, which
 * takes its chip), and the mixed row, whose picks hold the card under `item`, drops it too.
 */
function withoutHopPick(value: unknown, id: number): unknown {
  const hole = value as RabbitHole | undefined
  if (!hole || !Array.isArray(hole.lanes) || !Array.isArray(hole.mixed)) return value
  const isIt = (item: { providerId: string }) => Number(item.providerId) === id
  if (!hole.mixed.some((p) => isIt(p.item)) && !hole.lanes.some((l) => l.items.some(isIt))) return value
  return {
    ...hole,
    lanes: hole.lanes
      .map((l) => ({ ...l, items: l.items.filter((item) => !isIt(item)) }))
      .filter((l) => l.items.length > 0),
    mixed: hole.mixed.filter((p) => !isIt(p.item)),
  }
}

/** One cached answer without a title, in whichever shape its query holds. */
function withoutPick(queryKey: readonly unknown[], value: unknown, id: number): unknown {
  return queryKey[0] === 'rabbit-hole' ? withoutHopPick(value, id) : withoutTitle(value, id)
}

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
  if (value && typeof value === 'object') {
    const obj = value as Record<string, unknown>
    if (Array.isArray(obj.pages)) {
      const restart = obj.pages.findLastIndex(
        (page) => page && typeof page === 'object' && (page as Record<string, unknown>).restartRequired === true,
      )
      const activeStart = restart > 0 ? restart : 0
      let removedSimilar = 0
      let anyPageChanged = false
      const pages = obj.pages.map((page, index) => {
        if (index < activeStart) return page
        if (page && typeof page === 'object' && Array.isArray((page as Record<string, unknown>).similar)) {
          const before = ((page as Record<string, unknown>).similar as unknown[]).length
          const nextPage = withoutTitle(page, id) as Record<string, unknown>
          if (nextPage === page) return page
          anyPageChanged = true
          const after = (nextPage.similar as unknown[]).length
          removedSimilar += before - after
          return nextPage
        }
        const nextPage = withoutTitle(page, id)
        if (nextPage !== page) anyPageChanged = true
        return nextPage
      })
      if (!anyPageChanged) return value
      const adjustedPages = removedSimilar > 0
        ? pages.map((page, index) =>
            index >= activeStart &&
            page &&
            typeof page === 'object' &&
            typeof (page as Record<string, unknown>).totalSimilar === 'number'
              ? {
                  ...(page as Record<string, unknown>),
                  totalSimilar: Math.max(0, ((page as Record<string, unknown>).totalSimilar as number) - removedSimilar),
                }
              : page,
          )
        : pages
      return { ...obj, pages: adjustedPages }
    }
    let changed = false
    const nextObj: Record<string, unknown> = {}
    for (const [key, item] of Object.entries(obj)) {
      const updated = withoutTitle(item, id)
      if (updated !== item) changed = true
      nextObj[key] = updated
    }
    return changed ? nextObj : value
  }
  return value
}

export function useFeedbackLab() {
  return useApiQuery<FeedbackLabData>(['feedback-lab'], '/recommendations/feedback-lab')
}

export function useFeedbackStates(cursor?: number, sort?: 'recent' | 'title') {
  return useQuery({
    queryKey: ['feedback-states', cursor, sort],
    queryFn: ({ signal }) => api<FeedbackPage<FeedbackState>>(
      `/recommendations/feedback?limit=100${cursor ? `&cursor=${cursor}` : ''}${sort ? `&sort=${sort}` : ''}`, { signal }),
  })
}

export function useFeedbackState(id: number) {
  return useQuery({
    queryKey: ['feedback-state', id], enabled: Number.isSafeInteger(id) && id > 0,
    queryFn: async () => {
      try { return await api<FeedbackState>(`/recommendations/feedback/${id}`) }
      catch (error) {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      }
    },
  })
}

/** The revision a feedback write has to quote, read fresh so a title with earlier feedback does not 409. */
export async function currentFeedbackRevision(client: QueryClient, id: number): Promise<number> {
  const state = await client.fetchQuery({
    queryKey: ['feedback-state', id],
    staleTime: 0,
    queryFn: async () => {
      try { return await api<FeedbackState>(`/recommendations/feedback/${id}`) }
      catch (error) {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      }
    },
  })
  return state?.revision ?? 0
}

export function useSignalOverrides() {
  return useApiQuery<SignalOverrideState[]>(['signal-overrides'], '/recommendations/signal-overrides')
}

/**
 * `lazy` refetches only the feedback state the user is looking at and marks every rail, feed and
 * taste query stale for its next mount. A thumb, hide or dismiss already removes the title
 * optimistically, and refetching every mounted rail and each loaded page of the recommendations feed per click is
 * expensive on the server. Undo, franchise hides, signal overrides and the clear-suppression,
 * clear-exposure and clear-sentiment actions use `full`, because a title coming back cannot be predicted client-side.
 */
function refreshRecommendations(client: QueryClient, scope: 'full' | 'lazy' = 'full') {
  // Trim only inactive multi-page feeds so returning to Discover later refetches 1 page instead
  // of up to 25, while an actively scrolled feed keeps its loaded pages on Undo or franchise hide.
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

export interface FeedbackCommand {
  id: number
  action: string
  medium?: string
  expectedRevision: number
  clientMutationId: string
}

export interface UndoFeedbackCommand {
  eventId: number
  expectedRevision: number
  clientMutationId: string
}

const putFeedback = ({ id, action, medium, expectedRevision, clientMutationId }: FeedbackCommand) =>
  apiPut<FeedbackMutation>(`/recommendations/feedback/${id}`, { action, medium, expectedRevision, clientMutationId })

/** Sends it once more against the revision the server holds, for a caller that never read the state. */
async function putFeedbackFresh(client: QueryClient, command: FeedbackCommand): Promise<FeedbackMutation> {
  try {
    return await putFeedback(command)
  } catch (error) {
    if (!(error instanceof ApiError && error.status === 409)) throw error
    const expectedRevision = await currentFeedbackRevision(client, command.id)
    return putFeedback({ ...command, expectedRevision, clientMutationId: randomUUID() })
  }
}

interface FeedbackRollback {
  snapshots: [readonly unknown[], unknown, unknown][]
  stateSnapshot: { prev: FeedbackState | null | undefined; stored: FeedbackState | null | undefined } | null
}

function feedbackOptions(
  client: QueryClient,
  send: (command: FeedbackCommand) => Promise<FeedbackMutation> = putFeedback,
): UseMutationOptions<FeedbackMutation, Error, FeedbackCommand, FeedbackRollback> {
  return {
    mutationFn: send,
    onMutate: async (command) => {
      const nextSentiment = optimisticSentimentFor(command.action)
      let stateSnapshot:
        | { prev: FeedbackState | null | undefined; stored: FeedbackState | null | undefined }
        | null = null
      if (nextSentiment !== null) {
        pendingStateOptimistic.set(command.id, command.clientMutationId)
        await client.cancelQueries({ queryKey: ['feedback-state', command.id] })
        const prev = client.getQueryData<FeedbackState | null>(['feedback-state', command.id])
        const optimistic: FeedbackState = prev
          ? {
              ...prev,
              sentiment: nextSentiment,
              suppression: nextSentiment === 'disliked' ? 'hidden' : prev.suppression,
            }
          : {
              mangaBakaId: command.id,
              suppression: nextSentiment === 'disliked' ? 'hidden' : 'none',
              exposure: [],
              dismissedUntilUtc: null,
              revision: command.expectedRevision,
              title: null,
              sentiment: nextSentiment,
              coverUrl: null,
              genres: null,
              updatedAtUtc: null,
            }
        const stored = client.setQueryData<FeedbackState | null>(['feedback-state', command.id], optimistic)
        stateSnapshot = { prev, stored }
      }

      const snapshots: [readonly unknown[], unknown, unknown][] = []
      if (['hide', 'dismiss', 'mark-exposed', 'like', 'dislike'].includes(command.action)) {
        pendingOptimistic.set(command.id, command.clientMutationId)
        for (const key of outputKeys) {
          await client.cancelQueries({ queryKey: [key] })
          for (const [queryKey, value] of client.getQueriesData({ queryKey: [key] })) {
            const optimistic = withoutPick(queryKey, value, command.id)
            if (optimistic === value) continue
            client.setQueryData(queryKey, optimistic)
            snapshots.push([queryKey, value, client.getQueryData(queryKey)])
          }
        }
      }
      return { snapshots, stateSnapshot }
    },
    onError: (_error, command, context) => {
      if (context?.stateSnapshot && pendingStateOptimistic.get(command.id) === command.clientMutationId) {
        pendingStateOptimistic.delete(command.id)
        if (client.getQueryData(['feedback-state', command.id]) === context.stateSnapshot.stored) {
          if (context.stateSnapshot.prev === undefined) {
            client.removeQueries({ queryKey: ['feedback-state', command.id], exact: true })
          } else {
            client.setQueryData(['feedback-state', command.id], context.stateSnapshot.prev)
          }
        }
      }
      if (pendingOptimistic.get(command.id) === command.clientMutationId) {
        pendingOptimistic.delete(command.id)
        for (const [queryKey, value, optimistic] of context?.snapshots ?? []) {
          if (client.getQueryData(queryKey) !== optimistic) continue
          let restored = value
          for (const pendingId of pendingOptimistic.keys()) restored = withoutPick(queryKey, restored, pendingId)
          client.setQueryData(queryKey, restored)
        }
      }
      refreshRecommendations(client, 'lazy')
    },
    onSuccess: (result, command) => {
      if (pendingStateOptimistic.get(command.id) === command.clientMutationId) {
        pendingStateOptimistic.delete(command.id)
      }
      client.setQueryData(['feedback-state', command.id], result.state)
      if (pendingOptimistic.get(command.id) === command.clientMutationId) pendingOptimistic.delete(command.id)
      refreshRecommendations(client, restoresTitle(command.action) ? 'full' : 'lazy')
    },
    meta: { silent: true },
  }
}

export function useMutateFeedback() {
  const client = useQueryClient()
  return useMutation(feedbackOptions(client))
}

/**
 * The same write without a component: it finishes after the card that asked for it has gone, and
 * costs a page of cards nothing. `fresh` sends once more after a conflict.
 */
export function executeFeedback(client: QueryClient, command: FeedbackCommand, fresh = false): Promise<FeedbackMutation> {
  const options = feedbackOptions(client, fresh ? (sent) => putFeedbackFresh(client, sent) : undefined)
  return client.getMutationCache().build(client, options).execute(command)
}

/**
 * One suppression applied to every member of a title's franchise. No optimistic removal: the
 * members are not known until the server answers, and the refresh below is what takes them off the
 * rails.
 */
export function useMutateFranchiseFeedback() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ id, action, clientMutationId }: {
      id: number; action: 'hide' | 'dismiss'; clientMutationId: string
    }) => apiPost<FranchiseFeedbackResult>(
      `/recommendations/feedback/${id}/franchise`,
      { action, clientMutationId },
    ),
    onSuccess: () => refreshRecommendations(client),
    meta: { silent: true },
  })
}

function undoFeedbackOptions(client: QueryClient): UseMutationOptions<FeedbackMutation, Error, UndoFeedbackCommand> {
  return {
    mutationFn: ({ eventId, expectedRevision, clientMutationId }) => apiPost<FeedbackMutation>(
      `/recommendations/feedback/events/${eventId}/undo`,
      { expectedRevision, clientMutationId },
    ),
    onSuccess: () => refreshRecommendations(client),
    meta: { silent: true },
  }
}

export function useUndoFeedback() {
  const client = useQueryClient()
  return useMutation(undoFeedbackOptions(client))
}

export function executeUndoFeedback(client: QueryClient, command: UndoFeedbackCommand): Promise<FeedbackMutation> {
  return client.getMutationCache().build(client, undoFeedbackOptions(client)).execute(command)
}

export function useMutateSignalOverride() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ignoreAsSeed, expectedRevision, clientMutationId }: {
      id: number; ignoreAsSeed: boolean; expectedRevision: number; clientMutationId: string
    }) => apiPut<SignalOverrideMutation>(
      `/recommendations/signal-overrides/${id}`,
      { ignoreAsSeed, expectedRevision, clientMutationId },
    ),
    onSuccess: () => refreshRecommendations(client),
    meta: { silent: true },
  })
}

export { affectedKeys }
