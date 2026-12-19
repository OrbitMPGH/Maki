import { useCallback, useSyncExternalStore } from 'react'
import {
  QueryObserver,
  useMutation,
  useQuery,
  useQueryClient,
  type QueryClient,
  type UseMutationOptions,
} from '@tanstack/react-query'
import { api, apiDelete, apiPatch, apiPost, apiPut } from './client'
import { invalidateAll, useApiMutation, useApiQuery } from './queryHelpers'
import { CUSTOM_RAIL_PREFIX } from './customRails'
import { DISCOVER_SECTIONS, HOME_SECTIONS, type DiscoverRail, type HomeSectionKey, type RecommendationItem } from './hooks'

export interface ShortlistSource { savedFrom: string; savedFromDetail?: string | null }

export const OTHER_SOURCE: ShortlistSource = { savedFrom: 'other' }
export const SEARCH_SOURCE: ShortlistSource = { savedFrom: 'search' }
export const CATALOGUE_SOURCE: ShortlistSource = { savedFrom: 'catalogue' }
export const SERIES_SOURCE: ShortlistSource = { savedFrom: 'series' }
export const ANIME_SOURCE: ShortlistSource = { savedFrom: 'anime' }
export const WHERE_NEXT_SOURCE: ShortlistSource = { savedFrom: 'wherenext' }

const SECTION_SOURCES = new Map<string, ShortlistSource>(DISCOVER_SECTIONS.map((k) => [k, { savedFrom: `rail:${k}` }]))
const HOME_SOURCES = new Map<string, ShortlistSource>(HOME_SECTIONS.map((k) => [k, { savedFrom: `rail:${k}` }]))

export const sectionSource = (key: string): ShortlistSource => SECTION_SOURCES.get(key) ?? OTHER_SOURCE
export const homeSectionSource = (key: HomeSectionKey): ShortlistSource => HOME_SOURCES.get(key) ?? OTHER_SOURCE

export function railSource(rail: Pick<DiscoverRail, 'key' | 'title' | 'genre'>): ShortlistSource {
  if ((DISCOVER_SECTIONS as readonly string[]).includes(rail.key)) return sectionSource(rail.key)
  if (rail.key.startsWith(CUSTOM_RAIL_PREFIX)) return { savedFrom: rail.key, savedFromDetail: rail.title }
  return rail.genre ? sectionSource('genres') : OTHER_SOURCE
}

export interface ShortlistStatusChange { from: string; to: string }
export interface ShortlistLibraryState { seriesId: number | null; archived: boolean }

export interface ShortlistEntry {
  mangaBakaId: number; title: string; item: RecommendationItem | null; type: string | null
  hasAnime: boolean; note: string | null; savedFrom: string; savedFromDetail: string | null
  createdAtUtc: string; statusChange: ShortlistStatusChange | null
  newChapters: number | null; library: ShortlistLibraryState | null
}

export interface ShortlistList { catalogueAvailable: boolean; entries: ShortlistEntry[] }
export interface ShortlistIdsResponse { ids: number[]; count: number }

export interface RemovedShortlistEntry {
  mangaBakaId: number; title: string; note: string | null; savedFrom: string
  savedFromDetail: string | null; savedStatus: string | null; savedTotalChapters: number | null; createdAtUtc: string
}

export const SHORTLIST_IDS_KEY = ['shortlist-ids'] as const
const LIST_KEY = ['shortlist'] as const
const SHORTLIST_KEYS = [SHORTLIST_IDS_KEY, LIST_KEY] as const
const IDS_QUERY = {
  queryKey: SHORTLIST_IDS_KEY,
  queryFn: () => api<ShortlistIdsResponse>('/shortlist/ids'),
  staleTime: 10 * 60 * 1000,
} as const

const toCount = (data: ShortlistIdsResponse) => data.count
export const useShortlistCount = () => useQuery({ ...IDS_QUERY, select: toCount })

interface ShortlistStore {
  listeners: Set<() => void>
  lastNotified: ShortlistIdsResponse | undefined
  observer: QueryObserver<ShortlistIdsResponse> | null
  unsubscribe: (() => void) | null
}

const shortlistStores = new WeakMap<QueryClient, ShortlistStore>()
const idSetCache = new WeakMap<ShortlistIdsResponse, Set<number>>()

function idsSetOf(data: ShortlistIdsResponse | undefined): Set<number> | null {
  if (!data) return null
  let set = idSetCache.get(data)
  if (!set) idSetCache.set(data, (set = new Set(data.ids)))
  return set
}

function subscribeShortlist(client: QueryClient, onStoreChange: () => void): () => void {
  let store = shortlistStores.get(client)
  if (!store) {
    store = { listeners: new Set(), lastNotified: undefined, observer: null, unsubscribe: null }
    shortlistStores.set(client, store)
  }
  store.listeners.add(onStoreChange)
  if (!store.unsubscribe) {
    store.lastNotified = client.getQueryData<ShortlistIdsResponse>(SHORTLIST_IDS_KEY)
    const observer = new QueryObserver<ShortlistIdsResponse>(client, IDS_QUERY)
    store.observer = observer
    store.unsubscribe = observer.subscribe((result) => {
      if (result.data !== store.lastNotified) {
        store.lastNotified = result.data
        for (const listener of store.listeners) listener()
      }
    })
  }
  return () => {
    store.listeners.delete(onStoreChange)
    if (store.listeners.size === 0 && store.unsubscribe) {
      store.unsubscribe()
      store.unsubscribe = null
      store.observer?.destroy()
      store.observer = null
    }
  }
}

export const useShortlistIds = () => useQuery({ ...IDS_QUERY, select: idsSetOf })

/** Subscribes per card so a save only re-renders the affected card. */
export function useIsShortlisted(providerId: string): boolean {
  const client = useQueryClient()
  const id = Number(providerId)
  const subscribe = useCallback((listener: () => void) => subscribeShortlist(client, listener), [client])
  return useSyncExternalStore(subscribe, () =>
    Number.isSafeInteger(id) && id > 0
      ? (idsSetOf(client.getQueryData<ShortlistIdsResponse>(SHORTLIST_IDS_KEY))?.has(id) ?? false)
      : false,
  )
}

export const useShortlist = (enabled = true) => useApiQuery<ShortlistList>(LIST_KEY, '/shortlist', { enabled })

const patchList = (qc: QueryClient, update: (entries: ShortlistEntry[]) => ShortlistEntry[]) =>
  qc.setQueryData<ShortlistList>(LIST_KEY, (list) => (list ? { ...list, entries: update(list.entries) } : list))

function patchIds(qc: QueryClient, id: number, present: boolean) {
  qc.setQueryData<ShortlistIdsResponse>(SHORTLIST_IDS_KEY, (data) => {
    const ids = data?.ids ?? []
    const count = data?.count ?? 0
    if (ids.includes(id) === present) return data ?? { ids, count }
    return present
      ? { ids: [...ids, id], count: count + 1 }
      : { ids: ids.filter((x) => x !== id), count: Math.max(0, count - 1) }
  })
}

const matchesEntry = (e: ShortlistEntry, id: number) => e.mangaBakaId === id || e.item?.providerId === String(id)

type SaveShortlistVars = { id: number; source: ShortlistSource; note?: string }

function saveToShortlistOptions(
  qc: QueryClient,
): UseMutationOptions<void, Error, SaveShortlistVars, { wasSaved: boolean }> {
  return {
    mutationFn: ({ id, source, note }) =>
      apiPut<void>(`/shortlist/${id}`, {
        savedFrom: source.savedFrom,
        savedFromDetail: source.savedFromDetail ?? undefined,
        note: note || undefined,
      }),
    onMutate: async ({ id }) => {
      await qc.cancelQueries({ queryKey: SHORTLIST_IDS_KEY })
      const wasSaved = qc.getQueryData<ShortlistIdsResponse>(SHORTLIST_IDS_KEY)?.ids.includes(id) ?? false
      patchIds(qc, id, true)
      return { wasSaved }
    },
    onError: (_err, { id }, ctx) => patchIds(qc, id, ctx?.wasSaved ?? false),
    onSettled: () => invalidateAll(qc, SHORTLIST_KEYS),
  }
}

function removeFromShortlistOptions(
  qc: QueryClient,
): UseMutationOptions<RemovedShortlistEntry | undefined, Error, { id: number }> {
  return {
    mutationFn: ({ id }) => apiDelete<RemovedShortlistEntry | undefined>(`/shortlist/${id}`),
    onMutate: async ({ id }) => {
      await qc.cancelQueries({ queryKey: SHORTLIST_IDS_KEY })
      await qc.cancelQueries({ queryKey: LIST_KEY })
      patchIds(qc, id, false)
      patchList(qc, (entries) => entries.filter((e) => !matchesEntry(e, id)))
    },
    onError: (_err, { id }) => patchIds(qc, id, true),
    onSettled: () => invalidateAll(qc, SHORTLIST_KEYS),
  }
}

function restoreShortlistEntryOptions(
  qc: QueryClient,
): UseMutationOptions<void, Error, RemovedShortlistEntry> {
  return {
    mutationFn: (entry) => apiPost<void>(`/shortlist/${entry.mangaBakaId}/restore`, entry),
    onMutate: async (entry) => {
      await qc.cancelQueries({ queryKey: SHORTLIST_IDS_KEY })
      patchIds(qc, entry.mangaBakaId, true)
    },
    onError: (_err, entry) => patchIds(qc, entry.mangaBakaId, false),
    onSettled: () => invalidateAll(qc, SHORTLIST_KEYS),
  }
}

const exec = <TData, TVars, TCtx>(
  qc: QueryClient,
  opts: UseMutationOptions<TData, Error, TVars, TCtx>,
  vars: TVars,
) => qc.getMutationCache().build(qc, opts).execute(vars)

export const executeSaveToShortlist = (client: QueryClient, vars: SaveShortlistVars) =>
  exec(client, saveToShortlistOptions(client), vars)
export const useSaveToShortlist = () => useMutation(saveToShortlistOptions(useQueryClient()))

export const executeRemoveFromShortlist = (client: QueryClient, vars: { id: number }) =>
  exec(client, removeFromShortlistOptions(client), vars)
export const useRemoveFromShortlist = () => useMutation(removeFromShortlistOptions(useQueryClient()))

export const executeRestoreShortlistEntry = (client: QueryClient, entry: RemovedShortlistEntry) =>
  exec(client, restoreShortlistEntryOptions(client), entry)
export const useRestoreShortlistEntry = () => useMutation(restoreShortlistEntryOptions(useQueryClient()))

export function useSaveManyToShortlist() {
  const qc = useQueryClient()
  return useApiMutation(
    async (entries: { id: number; source: ShortlistSource }[]) => {
      const added: number[] = []
      let failed = 0
      for (const { id, source } of entries) {
        try {
          const saved = await apiPut<{ created?: boolean } | undefined>(`/shortlist/${id}`, {
            savedFrom: source.savedFrom,
            savedFromDetail: source.savedFromDetail ?? undefined,
          })
          patchIds(qc, id, true)
          if (saved?.created) added.push(id)
        } catch {
          failed++
        }
      }
      return { added, failed }
    },
    { onSettled: () => invalidateAll(qc, SHORTLIST_KEYS) },
  )
}

export function useRemoveManyFromShortlist() {
  const qc = useQueryClient()
  return useApiMutation(
    async (ids: number[]) => {
      for (const id of ids) {
        await apiDelete<RemovedShortlistEntry | undefined>(`/shortlist/${id}`)
        patchIds(qc, id, false)
      }
    },
    { onSettled: () => invalidateAll(qc, SHORTLIST_KEYS) },
  )
}

export function useUpdateShortlistNote() {
  const qc = useQueryClient()
  return useApiMutation(
    ({ id, note }: { id: number; note: string }) => apiPatch<void>(`/shortlist/${id}`, { note }),
    {
      onMutate: ({ id, note }) =>
        patchList(qc, (entries) =>
          entries.map((e) => (matchesEntry(e, id) ? { ...e, note: note.trim() || null } : e)),
        ),
      onSettled: () => void qc.invalidateQueries({ queryKey: LIST_KEY }),
    },
  )
}

export function useAcknowledgeShortlistChange() {
  const qc = useQueryClient()
  return useApiMutation(
    ({ id }: { id: number }) => apiPost<void>(`/shortlist/${id}/acknowledge`),
    { onSettled: () => invalidateAll(qc, SHORTLIST_KEYS) },
  )
}
