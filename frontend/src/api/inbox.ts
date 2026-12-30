import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { apiDelete, apiPost, invalidateKeys, useApiQuery } from './apiHelpers'
import { api } from './client'
import { useSaveSettingsRecord } from './settingsRecord'

/**
 * Mirrors `InboxEventType` on the server, in camelCase. Append only, the values are persisted as
 * preference keys, so renaming one drops everybody's stored setting for it.
 */
export type InboxEventType =
  | 'newChapterAvailable'
  | 'smartDownloadQueued'
  | 'chapterDownloaded'
  | 'downloadFailed'
  | 'achievementUnlocked'
  | 'levelUp'
  | 'requestSubmitted'
  | 'requestApproved'
  | 'requestRejected'
  | 'requestEdited'
  | 'healthIssue'
  | 'updateAvailable'
  | 'importFinished'
  | 'backupFinished'
  | 'sourceMatchFinished'
  | 'importListFinished'
  | 'followedCreatorRelease'
  | 'chapterUpgraded'
  | 'upgradeRestoreFailed'
  | 'torrentProposalPending'
  | 'volumeUpgraded'
  | 'accountSecurity'
  | 'seriesStatusChanged'
  | 'noteReply'
  | 'customSourceUpdated'
  | 'chapterDelisted'
  | 'newRelatedWork'
  | 'upscalingGpuFound'
  | 'discoverWeekly'
  | 'rewindReady'

export type InboxLevel = 'info' | 'warning' | 'error'

export interface InboxItem {
  id: number
  type: InboxEventType
  level: InboxLevel
  title: string
  body: string
  seriesId: number | null
  chapterId: number | null
  /** A path inside the app, e.g. `/series/42`. Null when there is nowhere to go. */
  url: string | null
  /**
   * The series' poster, when the notification names one that still exists and is visible to you.
   * Resolved server-side per request, so it is null for a deleted series rather than a broken image.
   */
  coverUrl: string | null
  createdAt: string
  read: boolean
  /** An unlocked achievement's icon key and tier (0 when ungraded), drawn as its badge. */
  badge?: { icon: string; tier: number } | null
  /** How many events this row stands for: repeats of an unread series notification fold into it. */
  repeatCount?: number
  /** The reader's own title of the series, when the row has one that still exists. */
  seriesTitle?: string | null
  /** The body without the series in front: "Chapter 13 is ready to read". Only with `seriesTitle`. */
  news?: string | null
  /** The chapter Read opens. Only while its file is there and this reader hasn't finished it. */
  readChapterId?: number | null
  /** What small news is folded by (`lib/inboxFeed`). */
  kind?: string | null
  /** What a status change went from and to: ongoing, completed, hiatus or cancelled. */
  from?: string | null
  to?: string | null
}

export interface InboxPage {
  items: InboxItem[]
  unread: number
  /** Pass back as `before` for the next page. Null once the feed is exhausted. */
  nextCursor: number | null
}

export interface InboxPrefs {
  types: Record<string, boolean>
  toasts: boolean
  /**
   * What a series left on "Default" means: "All" (every new chapter) or "Reading" (only series you
   * are partway through). Server-side names, matching `SeriesNotificationMode`.
   */
  seriesDefault: string
}

/**
 * What arrives over SignalR: the row, plus the recipient's new unread count.
 * <p>
 * The cover, the series' title, the news and the chapter are only there when one load answered them for
 * every recipient. Without them the toast says the title and the body.
 */
export interface InboxPush extends Omit<InboxItem, 'read' | 'kind' | 'from' | 'to'> {
  unread: number
  /** Names the stack a series notification folds into; null for one that never stacks. */
  stack?: string | null
}

/**
 * Grouping for the settings card and the page's filter chips. Purely presentational, the server
 * knows nothing about these buckets, and an event type missing from here simply isn't offered.
 * `accountSecurity` is left out on purpose: a sign-in alert stays on and has no filter chip.
 */
/**
 * `id` is the filter value and the React key; `label` is what a reader sees. They were one string
 * until translation made that impossible: a Swedish chip cannot also be the value compared against
 * the stored filter. Descriptors, not strings, for the reason given on the table below.
 */
export const INBOX_CATEGORIES: {
  id: string
  label: MessageDescriptor
  types: InboxEventType[]
  adminOnly?: boolean
  /** Hidden in single-user mode, where nobody else is there to file or answer one. */
  multiUserOnly?: boolean
}[] = [
  {
    id: 'library',
    label: msg`Library`,
    types: [
      'newChapterAvailable',
      'seriesStatusChanged',
      'sourceMatchFinished',
      'importListFinished',
      'chapterDelisted',
    ],
  },
  { id: 'discover', label: msg`Discover`, types: ['followedCreatorRelease', 'newRelatedWork', 'discoverWeekly'] },
  {
    id: 'downloads',
    label: msg`Downloads`,
    types: [
      'chapterDownloaded',
      'downloadFailed',
      'chapterUpgraded',
      'upgradeRestoreFailed',
      'torrentProposalPending',
      'volumeUpgraded',
    ],
  },
  { id: 'progress', label: msg`Progress`, types: ['achievementUnlocked', 'levelUp', 'rewindReady'] },
  {
    id: 'requests',
    label: msg`Requests`,
    types: ['requestSubmitted', 'requestApproved', 'requestRejected', 'requestEdited'],
    multiUserOnly: true,
  },
  {
    id: 'notes',
    label: msg`Notes`,
    types: ['noteReply'],
    multiUserOnly: true,
  },
  {
    id: 'system',
    label: msg`System`,
    types: ['healthIssue', 'updateAvailable', 'importFinished', 'backupFinished', 'customSourceUpdated', 'upscalingGpuFound'],
    adminOnly: true,
  },
]

export function visibleInboxCategories(isAdmin: boolean, singleUser: boolean) {
  return INBOX_CATEGORIES.filter((c) => (!c.adminOnly || isAdmin) && (!c.multiUserOnly || !singleUser))
}

/**
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render with `useLabel()`.
 */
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
  rewindReady: msg`A Rewind is ready`,
}

/**
 * Shown under the label on the settings card, same table shape as `INBOX_TYPE_LABELS` and for the
 * same reason: a rendered string here would be frozen in whichever language was active when the
 * module loaded. Only event types that need more than their label carry an entry.
 */
export const INBOX_TYPE_DESCRIPTIONS: Partial<Record<InboxEventType, MessageDescriptor>> = {
  followedCreatorRelease: msg`Follow someone from their creator page.`,
  newRelatedWork: msg`When the catalogue lists a new work related to a series you read.`,
  upgradeRestoreFailed: msg`The file is waiting in the trash folder.`,
  noteReply: msg`Someone replied in a thread you wrote or joined.`,
  chapterDelisted: msg`Every source that listed them has stopped, which can mean a source filed them here by mistake.`,
  upscalingGpuFound: msg`Once for each Intel GPU that server upscaling's setup did not use.`,
  discoverWeekly: msg`Once a week, when new picks arrive. Never names the titles.`,
  rewindReady: msg`On the first of the month, when you read enough in the last one. In January also for the year.`,
}

/** Only ever admin-visible, so the settings card hides these for everyone else. */
export const INBOX_ADMIN_ONLY: InboxEventType[] = [
  'requestSubmitted',
  'healthIssue',
  'updateAvailable',
  'importFinished',
  'backupFinished',
  'upgradeRestoreFailed',
  'upscalingGpuFound',
]

export function useInbox(filter?: { unreadOnly?: boolean; type?: InboxEventType | null }, enabled = true) {
  const unreadOnly = filter?.unreadOnly ?? false
  const type = filter?.type ?? null

  return useInfiniteQuery({
    queryKey: ['inbox', 'feed', unreadOnly, type],
    initialPageParam: null as number | null,
    queryFn: ({ pageParam }) => {
      const params = new URLSearchParams()
      if (pageParam != null) params.set('before', String(pageParam))
      if (unreadOnly) params.set('unreadOnly', 'true')
      if (type) params.set('type', type)
      const qs = params.toString()
      return api<InboxPage>(`/inbox${qs ? `?${qs}` : ''}`)
    },
    getNextPageParam: (last) => last.nextCursor,
    enabled,
    // Unread only narrows the same feed, so the last one stays up while the other loads.
    placeholderData: keepPreviousData,
  })
}

/** A series with something new to read, from the caller's unread notifications. */
export interface InboxToRead {
  seriesId: number
  title: string
  coverUrl: string | null
  /** The chapter that arrived, or the first unread one where several did. */
  chapterId: number
  label: string
  count: number
  /** The notifications that opening the chapter answers. */
  messageIds: number[]
}

/** Newest first. `total` counts the series past `items` too. */
export interface InboxToReadPage {
  items: InboxToRead[]
  total: number
}

const TO_READ_KEY = ['inbox', 'to-read']

export function useInboxToRead(enabled: boolean) {
  return useApiQuery<InboxToReadPage>(TO_READ_KEY, '/inbox/to-read', { enabled })
}

export const INBOX_UNREAD_KEY = ['inbox', 'unread']

/**
 * The header badge. Its own query rather than reading the feed's `unread`, so the bell has a number
 * before anyone opens it. The SignalR push patches this directly; the interval is the safety net for
 * a dropped connection.
 */
export function useInboxUnread() {
  return useApiQuery<{ count: number }>(INBOX_UNREAD_KEY, '/inbox/unread-count', { refetchInterval: 300_000 })
}

let activeInboxMutations = 0

export function useMarkInboxRead() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'read'],
    mutationFn: (id: number) => apiPost<void>(`/inbox/${id}/read`),
    onMutate: async (id) => {
      activeInboxMutations++
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['inbox', 'feed'] }),
        queryClient.cancelQueries({ queryKey: ['inbox', 'unread'] }),
      ])
      const feeds = queryClient.getQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] })
      let wasUnread = false
      for (const [, data] of feeds) {
        if (data?.pages.some((p) => p.items.some((item) => item.id === id && !item.read))) {
          wasUnread = true
          break
        }
      }
      const removedFromUnreadOnly: Array<{
        key: readonly unknown[]
        pageIndex: number
        itemIndex: number
        item: InboxItem
      }> = []
      for (const [key, data] of feeds) {
        if (!data) continue
        const unreadOnly = key[2] === true
        queryClient.setQueryData<InfiniteData<InboxPage>>(key, {
          ...data,
          pages: data.pages.map((page, pageIndex) => {
            if (unreadOnly) {
              const itemIndex = page.items.findIndex((item) => item.id === id)
              if (itemIndex !== -1) {
                removedFromUnreadOnly.push({ key, pageIndex, itemIndex, item: page.items[itemIndex] })
              }
              return {
                ...page,
                unread: wasUnread ? Math.max(0, page.unread - 1) : page.unread,
                items: itemIndex === -1 ? page.items : [...page.items.slice(0, itemIndex), ...page.items.slice(itemIndex + 1)],
              }
            }
            return {
              ...page,
              unread: wasUnread ? Math.max(0, page.unread - 1) : page.unread,
              items: page.items.map((item) => (item.id === id ? { ...item, read: true } : item)),
            }
          }),
        })
      }
      if (wasUnread) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], (curr) =>
          curr ? { count: Math.max(0, curr.count - 1) } : curr,
        )
      }
      return { id, wasUnread, removedFromUnreadOnly }
    },
    onError: (_err, _id, context) => {
      if (!context) return
      // Targeted rollback: preserve any newer SignalR notifications that arrived while in flight.
      queryClient.setQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] }, (data) => {
        if (!data) return data
        return {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            unread: context.wasUnread ? page.unread + 1 : page.unread,
            items: page.items.map((item) => (item.id === context.id && context.wasUnread ? { ...item, read: false } : item)),
          })),
        }
      })
      for (const { key, pageIndex, itemIndex, item } of context.removedFromUnreadOnly) {
        queryClient.setQueryData<InfiniteData<InboxPage>>(key, (curr) => {
          if (!curr || !curr.pages[pageIndex]) return curr
          if (curr.pages.some((p) => p.items.some((existing) => existing.id === item.id))) return curr
          const pages = curr.pages.map((page, idx) => {
            if (idx !== pageIndex) return page
            const items = [...page.items]
            items.splice(Math.min(itemIndex, items.length), 0, item)
            return { ...page, items }
          })
          return { ...curr, pages }
        })
      }
      if (context.wasUnread) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], (curr) =>
          curr ? { count: curr.count + 1 } : curr,
        )
      }
    },
    // A repeat replaces a stacked row under a new id, so a click can name one that is gone (404).
    // Refetching either way shows the replacement instead of a list that silently did nothing.
    onSettled: () => {
      activeInboxMutations = Math.max(0, activeInboxMutations - 1)
      if (activeInboxMutations === 0) invalidateInbox(queryClient)
    },
    meta: { inlineNotFound: true },
  })
}

export function useMarkAllInboxRead() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'read-all'],
    mutationFn: () => apiPost<{ marked: number }>('/inbox/read-all'),
    onMutate: async () => {
      activeInboxMutations++
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['inbox', 'feed'] }),
        queryClient.cancelQueries({ queryKey: ['inbox', 'unread'] }),
      ])
      const feeds = queryClient.getQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] })
      const unreadDelta = queryClient.getQueryData<{ count: number }>(['inbox', 'unread'])?.count ?? 0
      const markedIds = new Set<number>()
      const clearedUnreadFeeds: Array<{ key: readonly unknown[]; pages: InboxPage[] }> = []
      for (const [key, data] of feeds) {
        if (!data) continue
        const unreadOnly = key[2] === true
        if (unreadOnly) {
          clearedUnreadFeeds.push({ key, pages: data.pages })
        }
        for (const page of data.pages) {
          for (const item of page.items) {
            if (!item.read) markedIds.add(item.id)
          }
        }
        queryClient.setQueryData<InfiniteData<InboxPage>>(key, {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            unread: 0,
            items: unreadOnly ? [] : page.items.map((item) => (item.read ? item : { ...item, read: true })),
            nextCursor: unreadOnly ? null : page.nextCursor,
          })),
        })
      }
      queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], { count: 0 })
      return { markedIds, unreadDelta, clearedUnreadFeeds }
    },
    onError: (_err, _vars, context) => {
      if (!context) return
      // Targeted rollback: flip only the items we marked and preserve any newer SignalR arrivals.
      queryClient.setQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] }, (data) => {
        if (!data) return data
        return {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            unread: page.unread + context.unreadDelta,
            items: page.items.map((item) => (context.markedIds.has(item.id) ? { ...item, read: false } : item)),
          })),
        }
      })
      for (const { key, pages } of context.clearedUnreadFeeds) {
        queryClient.setQueryData<InfiniteData<InboxPage>>(key, (curr) => {
          if (!curr) return curr
          const currentIds = new Set(curr.pages.flatMap((p) => p.items.map((i) => i.id)))
          const restored = pages.map((oldPage, idx) => {
            const livePage = curr.pages[idx]
            const existing = livePage?.items ?? []
            const missing = oldPage.items.filter((i) => !currentIds.has(i.id))
            return {
              ...oldPage,
              unread: (livePage?.unread ?? 0) + oldPage.unread,
              items: [...existing, ...missing],
            }
          })
          return { ...curr, pages: restored }
        })
      }
      if (context.unreadDelta > 0) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], (curr) => ({
          count: (curr?.count ?? 0) + context.unreadDelta,
        }))
      }
    },
    onSettled: () => {
      activeInboxMutations = Math.max(0, activeInboxMutations - 1)
      if (activeInboxMutations === 0) invalidateInbox(queryClient)
    },
  })
}

export function useDismissInbox() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'dismiss'],
    mutationFn: (id: number) => apiDelete<void>(`/inbox/${id}`),
    onMutate: async (id) => {
      activeInboxMutations++
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['inbox', 'feed'] }),
        queryClient.cancelQueries({ queryKey: ['inbox', 'unread'] }),
      ])
      const feeds = queryClient.getQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] })
      let wasUnread = false
      const removedFrom: Array<{
        key: readonly unknown[]
        pageIndex: number
        itemIndex: number
        item: InboxItem
      }> = []
      for (const [, data] of feeds) {
        if (data?.pages.some((p) => p.items.some((item) => item.id === id && !item.read))) {
          wasUnread = true
          break
        }
      }
      for (const [key, data] of feeds) {
        if (!data) continue
        queryClient.setQueryData<InfiniteData<InboxPage>>(key, {
          ...data,
          pages: data.pages.map((page, pageIndex) => {
            const itemIndex = page.items.findIndex((item) => item.id === id)
            if (itemIndex !== -1) {
              removedFrom.push({ key, pageIndex, itemIndex, item: page.items[itemIndex] })
            }
            return {
              ...page,
              unread: wasUnread ? Math.max(0, page.unread - 1) : page.unread,
              items: itemIndex === -1 ? page.items : [...page.items.slice(0, itemIndex), ...page.items.slice(itemIndex + 1)],
            }
          }),
        })
      }
      if (wasUnread) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], (curr) =>
          curr ? { count: Math.max(0, curr.count - 1) } : curr,
        )
      }
      return { wasUnread, removedFrom }
    },
    onError: (_err, _id, context) => {
      if (!context) return
      // Targeted rollback: re-insert only the failed item without overwriting concurrent updates.
      for (const { key, pageIndex, itemIndex, item } of context.removedFrom) {
        queryClient.setQueryData<InfiniteData<InboxPage>>(key, (curr) => {
          if (!curr || !curr.pages[pageIndex]) return curr
          if (curr.pages.some((p) => p.items.some((existing) => existing.id === item.id))) return curr
          const pages = curr.pages.map((page, idx) => {
            const nextUnread = context.wasUnread ? page.unread + 1 : page.unread
            if (idx !== pageIndex) return { ...page, unread: nextUnread }
            const items = [...page.items]
            items.splice(Math.min(itemIndex, items.length), 0, item)
            return { ...page, unread: nextUnread, items }
          })
          return { ...curr, pages }
        })
      }
      if (context.wasUnread) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], (curr) =>
          curr ? { count: curr.count + 1 } : curr,
        )
      }
    },
    onSettled: () => {
      activeInboxMutations = Math.max(0, activeInboxMutations - 1)
      if (activeInboxMutations === 0) invalidateInbox(queryClient)
    },
    meta: { inlineNotFound: true },
  })
}

/** Undo for `useDismissInbox`. The server keeps a dismissed notification for a day. */
export function useRestoreInbox() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => apiPost<void>(`/inbox/${id}/restore`),
    onMutate: () => {
      activeInboxMutations++
    },
    // The Undo shows its own failure.
    meta: { silent: true },
    onSettled: () => {
      activeInboxMutations = Math.max(0, activeInboxMutations - 1)
      if (activeInboxMutations === 0) invalidateInbox(queryClient)
    },
  })
}

export function useClearInbox() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => apiDelete<{ deleted: number }>('/inbox'),
    onSuccess: () => invalidateInbox(queryClient),
  })
}

export const inboxPrefsQuery = {
  queryKey: ['inbox', 'prefs'],
  queryFn: () => api<InboxPrefs>('/inbox/prefs'),
  staleTime: 60_000,
} as const

/**
 * Always comes back merged, so every event type this build knows has an entry even for a user who
 * has never opened the settings card.
 */
export function useInboxPrefs() {
  return useQuery(inboxPrefsQuery)
}

export function useSaveInboxPrefs({ silent = false }: { silent?: boolean } = {}) {
  return useSaveSettingsRecord<InboxPrefs>(['inbox', 'prefs'], '/inbox/prefs', undefined, {
    optimistic: true,
    merge: (current, patch) => ({ ...current, ...patch, types: { ...current.types, ...patch.types } }),
    meta: { silent },
  })
}

/** Everything the inbox's rows are drawn from; its settings are not. */
export function invalidateInbox(queryClient: ReturnType<typeof useQueryClient>) {
  invalidateKeys(queryClient, [['inbox', 'feed'], ['inbox', 'unread'], TO_READ_KEY])
}
