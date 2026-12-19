import {
  keepPreviousData,
  useInfiniteQuery,
  useMutation,
  useQuery,
  useQueryClient,
  type InfiniteData,
  type QueryClient,
} from '@tanstack/react-query'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { api, apiDelete, apiPost, qs } from './client'
import { invalidateAll, useApiMutation, useApiQuery } from './queryHelpers'
import { useSaveSettingsRecord } from './settingsRecord'

export type InboxEventType =
  | 'newChapterAvailable' | 'smartDownloadQueued' | 'chapterDownloaded' | 'downloadFailed'
  | 'achievementUnlocked' | 'levelUp' | 'requestSubmitted' | 'requestApproved' | 'requestRejected'
  | 'requestEdited' | 'healthIssue' | 'updateAvailable' | 'importFinished' | 'backupFinished'
  | 'sourceMatchFinished' | 'importListFinished' | 'followedCreatorRelease' | 'chapterUpgraded'
  | 'upgradeRestoreFailed' | 'torrentProposalPending' | 'volumeUpgraded' | 'accountSecurity'
  | 'seriesStatusChanged' | 'noteReply' | 'customSourceUpdated' | 'chapterDelisted'
  | 'newRelatedWork' | 'upscalingGpuFound' | 'discoverWeekly'

export type InboxLevel = 'info' | 'warning' | 'error'

export interface InboxItem {
  id: number; type: InboxEventType; level: InboxLevel; title: string; body: string
  seriesId: number | null; chapterId: number | null; url: string | null; coverUrl: string | null
  createdAt: string; read: boolean; badge?: { icon: string; tier: number } | null; repeatCount?: number
}

export interface InboxPage { items: InboxItem[]; unread: number; nextCursor: number | null }
export interface InboxPrefs { types: Record<string, boolean>; toasts: boolean; seriesDefault: string }
export interface InboxPush extends Omit<InboxItem, 'read' | 'coverUrl'> { unread: number; stack?: string | null }

export const INBOX_CATEGORIES: {
  id: string; label: MessageDescriptor; types: InboxEventType[]; adminOnly?: boolean; multiUserOnly?: boolean
}[] = [
  { id: 'library', label: msg`Library`, types: ['newChapterAvailable', 'seriesStatusChanged', 'sourceMatchFinished', 'importListFinished', 'chapterDelisted'] },
  { id: 'discover', label: msg`Discover`, types: ['followedCreatorRelease', 'newRelatedWork', 'discoverWeekly'] },
  { id: 'downloads', label: msg`Downloads`, types: ['chapterDownloaded', 'downloadFailed', 'chapterUpgraded', 'upgradeRestoreFailed', 'torrentProposalPending', 'volumeUpgraded'] },
  { id: 'progress', label: msg`Progress`, types: ['achievementUnlocked', 'levelUp'] },
  { id: 'requests', label: msg`Requests`, types: ['requestSubmitted', 'requestApproved', 'requestRejected', 'requestEdited'], multiUserOnly: true },
  { id: 'notes', label: msg`Notes`, types: ['noteReply'], multiUserOnly: true },
  { id: 'system', label: msg`System`, types: ['healthIssue', 'updateAvailable', 'importFinished', 'backupFinished', 'customSourceUpdated', 'upscalingGpuFound'], adminOnly: true },
]

export const visibleInboxCategories = (isAdmin: boolean, singleUser: boolean) =>
  INBOX_CATEGORIES.filter((c) => (!c.adminOnly || isAdmin) && (!c.multiUserOnly || !singleUser))

export const INBOX_TYPE_LABELS: Record<InboxEventType, MessageDescriptor> = {
  newChapterAvailable: msg`New chapters available`,
  smartDownloadQueued: msg`Smart download queued chapters`,
  chapterDownloaded: msg`Chapters downloaded automatically`,
  downloadFailed: msg`Automatic download failed`,
  achievementUnlocked: msg`Achievement unlocked`,
  levelUp: msg`Level up`,
  requestSubmitted: msg`Somebody filed a request`,
  requestApproved: msg`Your request was approved`,
  requestRejected: msg`Your request was declined`,
  requestEdited: msg`Your request was adjusted`,
  healthIssue: msg`Health issue`,
  updateAvailable: msg`Update available`,
  importFinished: msg`Library import finished`,
  backupFinished: msg`Backup taken`,
  sourceMatchFinished: msg`Source matching finished`,
  importListFinished: msg`Import list finished`,
  followedCreatorRelease: msg`New series from creators you follow`,
  chapterUpgraded: msg`Chapter upgraded`,
  upgradeRestoreFailed: msg`Upgrade restore failed`,
  torrentProposalPending: msg`Volume release proposed`,
  volumeUpgraded: msg`Volume upgraded`,
  accountSecurity: msg`Account security`,
  seriesStatusChanged: msg`Series status changed`,
  noteReply: msg`Replies to your notes`,
  customSourceUpdated: msg`Custom source updated by its repository`,
  chapterDelisted: msg`Downloaded chapters no longer listed`,
  newRelatedWork: msg`New sequels and spin-offs`,
  upscalingGpuFound: msg`Intel GPU found for upscaling`,
  discoverWeekly: msg`Discover Weekly is ready`,
}

export const INBOX_TYPE_DESCRIPTIONS: Partial<Record<InboxEventType, MessageDescriptor>> = {
  followedCreatorRelease: msg`Follow someone from their creator page.`,
  newRelatedWork: msg`When the catalogue lists a new work related to a series you read.`,
  upgradeRestoreFailed: msg`The file is waiting in the trash folder.`,
  noteReply: msg`Someone replied in a thread you wrote or joined.`,
  chapterDelisted: msg`Every source that listed them has stopped, which can mean a source filed them here by mistake.`,
  upscalingGpuFound: msg`Once for each Intel GPU that server upscaling's setup did not use.`,
  discoverWeekly: msg`Once a week, when new picks arrive. Never names the titles.`,
}

export const INBOX_ADMIN_ONLY: InboxEventType[] = [
  'requestSubmitted', 'healthIssue', 'updateAvailable', 'importFinished',
  'backupFinished', 'upgradeRestoreFailed', 'upscalingGpuFound',
]

const FEED_KEY = ['inbox', 'feed'] as const
export const INBOX_UNREAD_KEY = ['inbox', 'unread']
const INBOX_KEYS = [FEED_KEY, INBOX_UNREAD_KEY] as const

export function useInbox(filter?: { unreadOnly?: boolean; type?: InboxEventType | null }, enabled = true) {
  const unreadOnly = filter?.unreadOnly ?? false
  const type = filter?.type ?? null
  return useInfiniteQuery({
    queryKey: ['inbox', 'feed', unreadOnly, type],
    initialPageParam: null as number | null,
    queryFn: ({ pageParam }) =>
      api<InboxPage>(`/inbox${qs({ before: pageParam, unreadOnly: unreadOnly || undefined, type })}`),
    getNextPageParam: (last) => last.nextCursor,
    enabled,
    placeholderData: keepPreviousData,
  })
}

export const useInboxUnread = () =>
  useApiQuery<{ count: number }>(INBOX_UNREAD_KEY, '/inbox/unread-count', { refetchInterval: 300_000 })

type FeedEntry = [readonly unknown[], InfiniteData<InboxPage> | undefined]
type RemovedItem = { key: readonly unknown[]; pageIndex: number; itemIndex: number; item: InboxItem }

let activeInboxMutations = 0

async function beginInboxMutation(qc: QueryClient): Promise<FeedEntry[]> {
  activeInboxMutations++
  await Promise.all([qc.cancelQueries({ queryKey: FEED_KEY }), qc.cancelQueries({ queryKey: INBOX_UNREAD_KEY })])
  return qc.getQueriesData<InfiniteData<InboxPage>>({ queryKey: FEED_KEY })
}

function endInboxMutation(qc: QueryClient) {
  activeInboxMutations = Math.max(0, activeInboxMutations - 1)
  if (activeInboxMutations === 0) invalidateAll(qc, INBOX_KEYS)
}

const isUnreadInFeeds = (feeds: FeedEntry[], id: number) =>
  feeds.some(([, data]) => data?.pages.some((p) => p.items.some((i) => i.id === id && !i.read)))

function adjustUnread(qc: QueryClient, delta: number, createIfMissing = false) {
  qc.setQueryData<{ count: number }>(INBOX_UNREAD_KEY, (curr) =>
    curr ? { count: Math.max(0, curr.count + delta) } : createIfMissing ? { count: Math.max(0, delta) } : curr,
  )
}

function restoreRemoved(qc: QueryClient, removed: RemovedItem[], bumpUnread: boolean) {
  for (const { key, pageIndex, itemIndex, item } of removed) {
    qc.setQueryData<InfiniteData<InboxPage>>(key, (curr) => {
      if (!curr?.pages[pageIndex] || curr.pages.some((p) => p.items.some((e) => e.id === item.id))) return curr
      return {
        ...curr,
        pages: curr.pages.map((page, idx) => {
          const unread = bumpUnread ? page.unread + 1 : page.unread
          if (idx !== pageIndex) return bumpUnread ? { ...page, unread } : page
          const items = [...page.items]
          items.splice(Math.min(itemIndex, items.length), 0, item)
          return { ...page, unread, items }
        }),
      }
    })
  }
}

export function useMarkInboxRead() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'read'],
    mutationFn: (id: number) => apiPost<void>(`/inbox/${id}/read`),
    onMutate: async (id) => {
      const feeds = await beginInboxMutation(qc)
      const wasUnread = isUnreadInFeeds(feeds, id)
      const removed: RemovedItem[] = []
      for (const [key, data] of feeds) {
        if (!data) continue
        const unreadOnly = key[2] === true
        qc.setQueryData<InfiniteData<InboxPage>>(key, {
          ...data,
          pages: data.pages.map((page, pageIndex) => {
            const unread = wasUnread ? Math.max(0, page.unread - 1) : page.unread
            if (!unreadOnly) return { ...page, unread, items: page.items.map((i) => (i.id === id ? { ...i, read: true } : i)) }
            const itemIndex = page.items.findIndex((i) => i.id === id)
            if (itemIndex !== -1) removed.push({ key, pageIndex, itemIndex, item: page.items[itemIndex] })
            return {
              ...page,
              unread,
              items: itemIndex === -1 ? page.items : [...page.items.slice(0, itemIndex), ...page.items.slice(itemIndex + 1)],
            }
          }),
        })
      }
      if (wasUnread) adjustUnread(qc, -1)
      return { id, wasUnread, removed }
    },
    onError: (_err, _id, ctx) => {
      if (!ctx) return
      // Targeted rollback preserves newer SignalR notifications that arrived while in flight.
      qc.setQueriesData<InfiniteData<InboxPage>>({ queryKey: FEED_KEY }, (data) =>
        data
          ? {
              ...data,
              pages: data.pages.map((page) => ({
                ...page,
                unread: ctx.wasUnread ? page.unread + 1 : page.unread,
                items: page.items.map((i) => (i.id === ctx.id && ctx.wasUnread ? { ...i, read: false } : i)),
              })),
            }
          : data,
      )
      restoreRemoved(qc, ctx.removed, false)
      if (ctx.wasUnread) adjustUnread(qc, 1)
    },
    // Stacked repeats replace the row id (404), so always refetch once mutations settle.
    onSettled: () => endInboxMutation(qc),
    meta: { inlineNotFound: true },
  })
}

export function useMarkAllInboxRead() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'read-all'],
    mutationFn: () => apiPost<{ marked: number }>('/inbox/read-all'),
    onMutate: async () => {
      const feeds = await beginInboxMutation(qc)
      const unreadDelta = qc.getQueryData<{ count: number }>(INBOX_UNREAD_KEY)?.count ?? 0
      const markedIds = new Set<number>()
      const clearedUnreadFeeds: { key: readonly unknown[]; pages: InboxPage[] }[] = []
      for (const [key, data] of feeds) {
        if (!data) continue
        const unreadOnly = key[2] === true
        if (unreadOnly) clearedUnreadFeeds.push({ key, pages: data.pages })
        for (const page of data.pages) for (const item of page.items) if (!item.read) markedIds.add(item.id)
        qc.setQueryData<InfiniteData<InboxPage>>(key, {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            unread: 0,
            items: unreadOnly ? [] : page.items.map((i) => (i.read ? i : { ...i, read: true })),
            nextCursor: unreadOnly ? null : page.nextCursor,
          })),
        })
      }
      qc.setQueryData<{ count: number }>(INBOX_UNREAD_KEY, { count: 0 })
      return { markedIds, unreadDelta, clearedUnreadFeeds }
    },
    onError: (_err, _vars, ctx) => {
      if (!ctx) return
      qc.setQueriesData<InfiniteData<InboxPage>>({ queryKey: FEED_KEY }, (data) =>
        data
          ? {
              ...data,
              pages: data.pages.map((page) => ({
                ...page,
                unread: page.unread + ctx.unreadDelta,
                items: page.items.map((i) => (ctx.markedIds.has(i.id) ? { ...i, read: false } : i)),
              })),
            }
          : data,
      )
      for (const { key, pages } of ctx.clearedUnreadFeeds) {
        qc.setQueryData<InfiniteData<InboxPage>>(key, (curr) => {
          if (!curr) return curr
          const currentIds = new Set(curr.pages.flatMap((p) => p.items.map((i) => i.id)))
          return {
            ...curr,
            pages: pages.map((oldPage, idx) => {
              const live = curr.pages[idx]
              return {
                ...oldPage,
                unread: (live?.unread ?? 0) + oldPage.unread,
                items: [...(live?.items ?? []), ...oldPage.items.filter((i) => !currentIds.has(i.id))],
              }
            }),
          }
        })
      }
      if (ctx.unreadDelta > 0) adjustUnread(qc, ctx.unreadDelta, true)
    },
    onSettled: () => endInboxMutation(qc),
  })
}

export function useDismissInbox() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'dismiss'],
    mutationFn: (id: number) => apiDelete<void>(`/inbox/${id}`),
    onMutate: async (id) => {
      const feeds = await beginInboxMutation(qc)
      const wasUnread = isUnreadInFeeds(feeds, id)
      const removed: RemovedItem[] = []
      for (const [key, data] of feeds) {
        if (!data) continue
        qc.setQueryData<InfiniteData<InboxPage>>(key, {
          ...data,
          pages: data.pages.map((page, pageIndex) => {
            const itemIndex = page.items.findIndex((i) => i.id === id)
            if (itemIndex !== -1) removed.push({ key, pageIndex, itemIndex, item: page.items[itemIndex] })
            return {
              ...page,
              unread: wasUnread ? Math.max(0, page.unread - 1) : page.unread,
              items: itemIndex === -1 ? page.items : [...page.items.slice(0, itemIndex), ...page.items.slice(itemIndex + 1)],
            }
          }),
        })
      }
      if (wasUnread) adjustUnread(qc, -1)
      return { wasUnread, removed }
    },
    onError: (_err, _id, ctx) => {
      if (!ctx) return
      restoreRemoved(qc, ctx.removed, ctx.wasUnread)
      if (ctx.wasUnread) adjustUnread(qc, 1)
    },
    onSettled: () => endInboxMutation(qc),
    meta: { inlineNotFound: true },
  })
}

export const useClearInbox = () =>
  useApiMutation(() => apiDelete<{ deleted: number }>('/inbox'), { invalidate: INBOX_KEYS })

export const inboxPrefsQuery = {
  queryKey: ['inbox', 'prefs'],
  queryFn: () => api<InboxPrefs>('/inbox/prefs'),
  staleTime: 60_000,
} as const

export const useInboxPrefs = () => useQuery(inboxPrefsQuery)

export const useSaveInboxPrefs = () =>
  useSaveSettingsRecord<InboxPrefs>(['inbox', 'prefs'], '/inbox/prefs', undefined, {
    optimistic: true,
    merge: (current, patch) => ({ ...current, ...patch, types: { ...current.types, ...patch.types } }),
  })
