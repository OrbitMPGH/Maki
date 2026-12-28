import { http, HttpResponse } from 'msw'
import type { HttpHandler } from 'msw'
import type { InboxEventType, InboxItem, InboxPage, InboxPrefs, InboxToRead, InboxToReadPage } from '../../../src/api/inbox'
import { api, cover, daysAgo, hoursAgo, minutesAgo } from '../api'
import { seriesById } from '../shared'

interface ItemInit {
  id: number
  type: InboxEventType
  title: string
  body: string
  at: string
  level?: InboxItem['level']
  seriesId?: number
  chapterId?: number
  url?: string | null
  read?: boolean
  repeatCount?: number
}

function item(init: ItemInit): InboxItem {
  return {
    id: init.id,
    type: init.type,
    level: init.level ?? 'info',
    title: init.title,
    body: init.body,
    seriesId: init.seriesId ?? null,
    chapterId: init.chapterId ?? null,
    url: init.url !== undefined ? init.url : init.seriesId ? `/series/${init.seriesId}` : null,
    coverUrl: init.seriesId ? cover(init.seriesId) : null,
    createdAt: init.at,
    read: init.read ?? false,
    repeatCount: init.repeatCount ?? 1,
  } satisfies InboxItem
}

const title = (id: number) => seriesById(id).title

/** One of most event kinds, newest first, spread over today, yesterday and older days. */
export const inboxItems: InboxItem[] = [
  item({ id: 120, type: 'newChapterAvailable', title: `New chapters: ${title(1)}`, body: 'Chapters 142 and 143 are available.', at: minutesAgo(5), seriesId: 1, chapterId: 4201 }),
  item({ id: 119, type: 'chapterDownloaded', title: `Downloaded: ${title(5)}`, body: '9 chapters are ready to read.', at: minutesAgo(42), seriesId: 5, repeatCount: 3 }),
  item({ id: 118, type: 'downloadFailed', level: 'error', title: `Download failed: ${title(3)}`, body: 'Chapter 89 failed after 5 attempts. The source answered 403.', at: hoursAgo(2), seriesId: 3, chapterId: 4090, url: '/activity' }),
  item({ id: 117, type: 'achievementUnlocked', title: 'Achievement unlocked: Night Owl', body: 'You read for an hour after midnight.', at: hoursAgo(3), url: '/stats' }),
  item({ id: 116, type: 'levelUp', title: 'You reached level 12', body: '350 XP to level 13.', at: hoursAgo(3), url: '/stats', read: true }),
  item({ id: 115, type: 'requestSubmitted', title: 'New request from Rin', body: `Rin asked for ${title(11)}.`, at: hoursAgo(5), seriesId: 11, url: '/requests', read: true }),
  item({ id: 114, type: 'healthIssue', level: 'warning', title: 'Library folder is almost full', body: '/library has 2.1 GB free. Downloads will pause below 1 GB.', at: hoursAgo(7), url: '/health' }),
  item({ id: 113, type: 'updateAvailable', title: 'Maki 0.33.0 is available', body: 'You are on 0.32.0.', at: hoursAgo(9), url: '/settings?tab=system', read: true }),
  item({ id: 112, type: 'smartDownloadQueued', title: `Smart Download: ${title(6)}`, body: '5 chapters were queued because you are close to the end.', at: hoursAgo(26), seriesId: 6, read: true }),
  item({ id: 111, type: 'followedCreatorRelease', title: 'New series from Aoi Mizuhara', body: 'A creator you follow has a new series on MangaBaka.', at: hoursAgo(28), url: '/discover' }),
  item({ id: 110, type: 'chapterUpgraded', title: `Chapter upgraded: ${title(9)}`, body: 'Chapter 18 was replaced by a higher quality release.', at: hoursAgo(31), seriesId: 9, read: true }),
  item({ id: 109, type: 'seriesStatusChanged', title: `${title(4)} is on hiatus`, body: 'The status changed from Ongoing to Hiatus.', at: daysAgo(2), seriesId: 4, read: true }),
  item({ id: 108, type: 'backupFinished', title: 'Backup taken', body: 'The database was backed up (84 MB).', at: daysAgo(3), url: '/settings?tab=system', read: true }),
  item({ id: 107, type: 'importFinished', title: 'Library import finished', body: '18 series imported, 2 need a manual match.', at: daysAgo(3), url: '/import', read: true }),
  item({ id: 106, type: 'sourceMatchFinished', title: `Sources linked: ${title(2)}`, body: 'Matched 2 sources.', at: daysAgo(4), seriesId: 2, read: true }),
  item({ id: 105, type: 'requestApproved', title: 'Your request was approved', body: `${title(8)} was added to the library.`, at: daysAgo(4), seriesId: 8, read: true }),
  item({ id: 104, type: 'volumeUpgraded', title: `Volume upgraded: ${title(10)}`, body: 'Volume 3 replaced 9 chapter files.', at: daysAgo(5), seriesId: 10, read: true }),
  item({ id: 103, type: 'upgradeRestoreFailed', level: 'error', title: `Upgrade restore failed: ${title(7)}`, body: 'Chapter 41 could not be put back and is in the trash folder.', at: daysAgo(6), seriesId: 7, read: true }),
  item({ id: 102, type: 'accountSecurity', level: 'warning', title: 'New sign-in', body: 'Your account signed in from a browser Maki has not seen before.', at: daysAgo(8), url: '/settings?tab=account&s=sign-in', read: true }),
  item({ id: 101, type: 'torrentProposalPending', level: 'warning', title: `Volume release proposed: ${title(12)}`, body: 'A torrent release could replace files in this series.', at: daysAgo(9), seriesId: 12, read: true }),
  item({ id: 100, type: 'importListFinished', title: 'Import list finished', body: 'AniList sync added 3 series and requested 1.', at: daysAgo(10), read: true }),
]

/** News of a series as the server words it: the title, the news and the chapter to read apart. */
function news(
  id: number,
  seriesId: number,
  at: string,
  init: Pick<ItemInit, 'type' | 'title' | 'read' | 'repeatCount' | 'level'> &
    Pick<InboxItem, 'news' | 'readChapterId' | 'kind' | 'from' | 'to'>,
): InboxItem {
  const { news: line, readChapterId, kind, from, to, ...rest } = init
  return {
    ...item({ ...rest, id, seriesId, at, body: `${title(seriesId)}: ${line}` }),
    seriesTitle: title(seriesId),
    news: line,
    readChapterId: readChapterId ?? null,
    kind: kind ?? null,
    from: from ?? null,
    to: to ?? null,
  }
}

const downloaded = (id: number, seriesId: number, at: string, chapterId: number, line: string, read = false) =>
  news(id, seriesId, at, { type: 'chapterDownloaded', title: 'Chapter downloaded', news: line, readChapterId: chapterId, read })

export const statusChange = (id: number, seriesId: number, at: string, from: string, to: string, read = false) =>
  news(id, seriesId, at, { type: 'seriesStatusChanged', title: 'Series status changed', news: `Went from ${from} to ${to}`, kind: 'status', from, to, read })

/** Chapters to read, a run of status changes, one that stands alone, and rows without a series. */
export const newsItems: InboxItem[] = [
  downloaded(220, 1, minutesAgo(5), 4201, 'Chapter 142 is ready to read'),
  downloaded(219, 5, minutesAgo(42), 4310, '4 chapters ready to read'),
  news(218, 3, hoursAgo(1), { type: 'downloadFailed', title: 'Download failed', level: 'error', news: 'Chapter 89: The source answered 403.' }),
  item({ id: 217, type: 'achievementUnlocked', title: 'Achievement unlocked', body: 'Night Owl', at: hoursAgo(1), url: '/stats' }),
  statusChange(216, 2, daysAgo(1), 'ongoing', 'completed'),
  statusChange(215, 4, daysAgo(1), 'ongoing', 'hiatus', true),
  statusChange(214, 6, daysAgo(1), 'hiatus', 'cancelled', true),
  downloaded(213, 9, daysAgo(2), 4400, 'Chapter 18 is ready to read', true),
  statusChange(212, 7, daysAgo(2), 'hiatus', 'ongoing', true),
  item({ id: 211, type: 'backupFinished', title: 'Backup taken', body: 'The database was backed up (84 MB).', at: daysAgo(3), url: '/settings?tab=system', read: true }),
]

const ADMIN_ONLY: InboxEventType[] = ['requestSubmitted', 'healthIssue', 'updateAvailable', 'importFinished', 'backupFinished', 'upgradeRestoreFailed']

/** What a non-admin's feed holds: the same events minus the instance-level ones. */
export const readerInboxItems: InboxItem[] = inboxItems.filter((i) => !ADMIN_ONLY.includes(i.type))

/** A long backlog for the "Load more" and "99+" cases. */
export const longInbox: InboxItem[] = Array.from({ length: 120 }, (_, n) => {
  const base = inboxItems[n % 8]
  return { ...base, id: 500 - n, createdAt: hoursAgo(n * 2 + 1), read: n > 6 }
})

export const inboxPrefs: InboxPrefs = {
  types: Object.fromEntries(
    [
      'newChapterAvailable',
      'smartDownloadQueued',
      'chapterDownloaded',
      'downloadFailed',
      'achievementUnlocked',
      'levelUp',
      'requestSubmitted',
      'requestApproved',
      'requestRejected',
      'requestEdited',
      'healthIssue',
      'updateAvailable',
      'importFinished',
      'backupFinished',
    ].map((k) => [k, true]),
  ),
  toasts: true,
  seriesDefault: 'All',
}

/** One series with something new to read. */
export const toRead = (seriesId: number, count: number, messageIds: number[] = []): InboxToRead => ({
  seriesId,
  title: title(seriesId),
  coverUrl: cover(seriesId),
  chapterId: 4000 + seriesId,
  label: `Ch.${140 + seriesId}`,
  count,
  messageIds,
})

/** As the server answers it from `items`: one entry a series, from what is unread and names a chapter. */
const toReadFrom = (items: InboxItem[]): InboxToReadPage => {
  const entries = items
    .filter((i) => !i.read && i.readChapterId != null && i.seriesId != null)
    .map((i) => ({ ...toRead(i.seriesId!, 1, [i.id]), chapterId: i.readChapterId! }))
  return { items: entries.slice(0, 5), total: entries.length }
}

/**
 * A working inbox over `items`: paging by `before`, `unreadOnly`, `type`, and the read, dismiss and
 * clear mutations actually change what the next GET returns. Call it once per story run (from
 * `beforeEach` with `msw.use`) so a play function's changes never leak into the next run.
 */
export function inboxHandlers(items: InboxItem[] = inboxItems, options: { pageSize?: number } = {}): HttpHandler[] {
  const pageSize = options.pageSize ?? 12
  let live = items.map((i) => ({ ...i }))
  const removed = new Map<number, InboxItem>()
  const unread = () => live.filter((i) => !i.read).length

  return [
    http.get(api('/inbox'), ({ request }) => {
      const params = new URL(request.url).searchParams
      const before = params.get('before')
      const type = params.get('type')
      let list = [...live].sort((a, b) => b.id - a.id)
      if (before) list = list.filter((i) => i.id < Number(before))
      if (params.get('unreadOnly') === 'true') list = list.filter((i) => !i.read)
      if (type) list = list.filter((i) => i.type === type)
      const page = list.slice(0, pageSize)
      const body: InboxPage = {
        items: page,
        unread: unread(),
        nextCursor: list.length > pageSize ? page[page.length - 1].id : null,
      }
      return HttpResponse.json(body)
    }),
    http.get(api('/inbox/unread-count'), () => HttpResponse.json({ count: unread() })),
    http.get(api('/inbox/to-read'), () => HttpResponse.json(toReadFrom(live))),
    http.get(api('/inbox/prefs'), () => HttpResponse.json(inboxPrefs)),
    http.post(api('/inbox/read-all'), () => {
      const marked = unread()
      live = live.map((i) => ({ ...i, read: true }))
      return HttpResponse.json({ marked })
    }),
    http.post(api('/inbox/:id/read'), ({ params }) => {
      live = live.map((i) => (i.id === Number(params.id) ? { ...i, read: true } : i))
      return new HttpResponse(null, { status: 204 })
    }),
    http.post(api('/inbox/:id/restore'), ({ params }) => {
      const item = removed.get(Number(params.id))
      if (!item) return new HttpResponse(null, { status: 404 })
      removed.delete(item.id)
      live = [...live, item]
      return new HttpResponse(null, { status: 204 })
    }),
    http.delete(api('/inbox/:id'), ({ params }) => {
      const item = live.find((i) => i.id === Number(params.id))
      if (item) removed.set(item.id, item)
      live = live.filter((i) => i.id !== Number(params.id))
      return new HttpResponse(null, { status: 204 })
    }),
    http.delete(api('/inbox'), () => {
      const deleted = live.length
      live = []
      return HttpResponse.json({ deleted })
    }),
  ]
}
