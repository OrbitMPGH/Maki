import { useInfiniteQuery, useMutation, useQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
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
 * No `coverUrl`, the push only drives the badge and the toast, neither of which shows one, and the
 * feed is refetched anyway. Resolving a poster on the raise path would mean a query per recipient.
 */
export interface InboxPush extends Omit<InboxItem, 'read' | 'coverUrl'> {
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
  { id: 'discover', label: msg`Discover`, types: ['followedCreatorRelease', 'newRelatedWork'] },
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
  { id: 'progress', label: msg`Progress`, types: ['achievementUnlocked', 'levelUp'] },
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
  })
}

/**
 * The header badge. Its own query rather than reading the feed's `unread`, so the bell has a number
 * before anyone opens it. The SignalR push patches this directly; the interval is the safety net for
 * a dropped connection.
 */
export function useInboxUnread() {
  return useQuery({
    queryKey: ['inbox', 'unread'],
    queryFn: () => api<{ count: number }>('/inbox/unread-count'),
    refetchInterval: 300_000,
  })
}

export function useMarkInboxRead() {
  const queryClient = useQueryClient()
  const othersPending = () => queryClient.isMutating({ mutationKey: ['inbox', 'mutate'] }) > 1
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'read'],
    mutationFn: (id: number) => api<void>(`/inbox/${id}/read`, { method: 'POST' }),
    onMutate: async (id) => {
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['inbox', 'feed'] }),
        queryClient.cancelQueries({ queryKey: ['inbox', 'unread'] }),
      ])
      const previousFeeds = queryClient.getQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] })
      const previousUnread = queryClient.getQueryData<{ count: number }>(['inbox', 'unread'])
      let wasUnread = false
      for (const [, data] of previousFeeds) {
        if (data?.pages.some((p) => p.items.some((item) => item.id === id && !item.read))) {
          wasUnread = true
          break
        }
      }
      queryClient.setQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] }, (data) => {
        if (!data) return data
        return {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            unread: wasUnread ? Math.max(0, page.unread - 1) : page.unread,
            items: page.items.map((item) => (item.id === id ? { ...item, read: true } : item)),
          })),
        }
      })
      if (wasUnread && previousUnread) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], {
          count: Math.max(0, previousUnread.count - 1),
        })
      }
      return { previousFeeds, previousUnread }
    },
    onError: (_err, _id, context) => {
      if (othersPending()) return
      context?.previousFeeds.forEach(([key, data]) => queryClient.setQueryData(key, data))
      if (context?.previousUnread !== undefined) {
        queryClient.setQueryData(['inbox', 'unread'], context.previousUnread)
      }
    },
    // A repeat replaces a stacked row under a new id, so a click can name one that is gone (404).
    // Refetching either way shows the replacement instead of a list that silently did nothing.
    onSettled: () => {
      if (!othersPending()) invalidateInbox(queryClient)
    },
    meta: { inlineNotFound: true },
  })
}

export function useMarkAllInboxRead() {
  const queryClient = useQueryClient()
  const othersPending = () => queryClient.isMutating({ mutationKey: ['inbox', 'mutate'] }) > 1
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'read-all'],
    mutationFn: () => api<{ marked: number }>('/inbox/read-all', { method: 'POST' }),
    onMutate: async () => {
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['inbox', 'feed'] }),
        queryClient.cancelQueries({ queryKey: ['inbox', 'unread'] }),
      ])
      const previousFeeds = queryClient.getQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] })
      const previousUnread = queryClient.getQueryData<{ count: number }>(['inbox', 'unread'])
      for (const [key, data] of previousFeeds) {
        if (!data) continue
        const unreadOnly = key[2] === true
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
      return { previousFeeds, previousUnread }
    },
    onError: (_err, _vars, context) => {
      if (othersPending()) return
      context?.previousFeeds.forEach(([key, data]) => queryClient.setQueryData(key, data))
      if (context?.previousUnread !== undefined) {
        queryClient.setQueryData(['inbox', 'unread'], context.previousUnread)
      }
    },
    onSettled: () => {
      if (!othersPending()) invalidateInbox(queryClient)
    },
  })
}

export function useDismissInbox() {
  const queryClient = useQueryClient()
  const othersPending = () => queryClient.isMutating({ mutationKey: ['inbox', 'mutate'] }) > 1
  return useMutation({
    mutationKey: ['inbox', 'mutate', 'dismiss'],
    mutationFn: (id: number) => api<void>(`/inbox/${id}`, { method: 'DELETE' }),
    onMutate: async (id) => {
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['inbox', 'feed'] }),
        queryClient.cancelQueries({ queryKey: ['inbox', 'unread'] }),
      ])
      const previousFeeds = queryClient.getQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] })
      const previousUnread = queryClient.getQueryData<{ count: number }>(['inbox', 'unread'])
      let wasUnread = false
      for (const [, data] of previousFeeds) {
        if (data?.pages.some((p) => p.items.some((item) => item.id === id && !item.read))) {
          wasUnread = true
          break
        }
      }
      queryClient.setQueriesData<InfiniteData<InboxPage>>({ queryKey: ['inbox', 'feed'] }, (data) => {
        if (!data) return data
        return {
          ...data,
          pages: data.pages.map((page) => ({
            ...page,
            unread: wasUnread ? Math.max(0, page.unread - 1) : page.unread,
            items: page.items.filter((item) => item.id !== id),
          })),
        }
      })
      if (wasUnread && previousUnread) {
        queryClient.setQueryData<{ count: number }>(['inbox', 'unread'], {
          count: Math.max(0, previousUnread.count - 1),
        })
      }
      return { previousFeeds, previousUnread }
    },
    onError: (_err, _id, context) => {
      if (othersPending()) return
      context?.previousFeeds.forEach(([key, data]) => queryClient.setQueryData(key, data))
      if (context?.previousUnread !== undefined) {
        queryClient.setQueryData(['inbox', 'unread'], context.previousUnread)
      }
    },
    onSettled: () => {
      if (!othersPending()) invalidateInbox(queryClient)
    },
    meta: { inlineNotFound: true },
  })
}

export function useClearInbox() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => api<{ deleted: number }>('/inbox', { method: 'DELETE' }),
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

export function useSaveInboxPrefs() {
  return useSaveSettingsRecord<InboxPrefs>(['inbox', 'prefs'], '/inbox/prefs', undefined, {
    optimistic: true,
    merge: (current, patch) => ({ ...current, ...patch, types: { ...current.types, ...patch.types } }),
  })
}

function invalidateInbox(queryClient: ReturnType<typeof useQueryClient>) {
  void queryClient.invalidateQueries({ queryKey: ['inbox', 'feed'] })
  void queryClient.invalidateQueries({ queryKey: ['inbox', 'unread'] })
}
