import type { RatingImportState, ScrobbleConnection, ScrobbleLogRow, ScrobbleStatus, ScrobbleSyncRow, ScrobbleUnmatchedItem } from '../../../src/api/hooks'
import { daysAgo, hoursAgo, minutesAgo } from '../api'
import { seriesById } from '../shared'

const conn = (c: Partial<ScrobbleConnection> & Pick<ScrobbleConnection, 'service' | 'label'>): ScrobbleConnection => ({
  configured: true, connected: true, username: null, oAuth: true, syncReading: true, syncRatings: true, animeList: false, animeSignals: true, ...c,
})

export const connectedConnections: ScrobbleConnection[] = [
  conn({ service: 'anilist', label: 'AniList', username: 'maki_reads', animeList: true }),
  conn({ service: 'mal', label: 'MyAnimeList', username: 'makireads', animeList: true, syncRatings: false }),
  conn({ service: 'kitsu', label: 'Kitsu', oAuth: false, username: 'maki@example.com', animeList: true, animeSignals: false }),
  conn({ service: 'mangabaka', label: 'MangaBaka', oAuth: false, username: 'maki' }),
  conn({ service: 'mangaupdates', label: 'MangaUpdates', oAuth: false, username: 'makireads', syncRatings: false }),
  conn({ service: 'kavita', label: 'Kavita', oAuth: false, username: 'maki' }),
]

export const mixedConnections: ScrobbleConnection[] = [
  connectedConnections[0],
  conn({ service: 'mal', label: 'MyAnimeList', connected: false, animeList: true }),
  conn({ service: 'kitsu', label: 'Kitsu', connected: false, oAuth: false, animeList: true }),
  conn({ service: 'mangabaka', label: 'MangaBaka', configured: false, connected: false, oAuth: false }),
  connectedConnections[4],
  conn({ service: 'kavita', label: 'Kavita', configured: false, connected: false, oAuth: false }),
]

export const disconnectedConnections: ScrobbleConnection[] = connectedConnections.map((c) =>
  conn({ service: c.service, label: c.label, configured: false, connected: false, oAuth: c.oAuth, animeList: c.animeList }),
)

const title = (id: number) => seriesById(id).title
const linked = (id: number) => ({ seriesId: id, coverUrl: `/api/v1/mediacover/${id}/cover.jpg` })
const sync = (id: number, service: string, chapter: number, volume: number, status: string | null, at: string, error: string | null = null): ScrobbleSyncRow => ({
  title: title(id), service, chapter, volume, status, at, error, ...linked(id),
})

export const recentSyncs: ScrobbleSyncRow[] = [
  ...['anilist', 'mal'].map((s) => sync(1, s, 131, 14, 'reading', minutesAgo(12))),
  sync(1, 'kitsu', 0, 0, null, minutesAgo(12), 'Kitsu answered 429: slow down.'),
  ...['mangabaka', 'mangaupdates'].map((s) => sync(1, s, 131, 14, 'reading', minutesAgo(12))),
  ...['anilist', 'mal', 'kitsu', 'mangabaka', 'mangaupdates'].map((s) => sync(5, s, 34, 0, 'completed', hoursAgo(5))),
  ...['anilist', 'mangaupdates'].map((s) => sync(3, s, 40, 0, 'reading', hoursAgo(20))),
  sync(3, 'mal', 38, 0, 'reading', daysAgo(1)),
  sync(7, 'mal', 12, 0, 'plan_to_read', daysAgo(2)),
  ...['anilist', 'mangaupdates'].map((s) => sync(2, s, 96, 11, 'completed', daysAgo(3))),
]

export const unmatched: ScrobbleUnmatchedItem[] = [
  {
    kavitaSeriesId: 41, service: 'anilist', title: title(4), reason: 'Two close matches and no exact title.', ...linked(4),
    candidates: [
      { id: '118201', title: 'Paper Moon Detective', url: 'https://anilist.co/manga/118201' },
      { id: '118944', title: 'Paper Moon Detective: Side Stories', url: 'https://anilist.co/manga/118944' },
    ],
  },
  { kavitaSeriesId: 57, service: 'mal', title: title(12), reason: 'No result for this title.', candidates: [], seriesId: null, coverUrl: null },
]

export const activityLog: ScrobbleLogRow[] = [
  { timestamp: minutesAgo(12), level: 'info', service: 'anilist', title: title(1), message: 'Progress set to chapter 131.' },
  { timestamp: minutesAgo(12), level: 'info', service: 'mangaupdates', title: title(1), message: 'Progress set to chapter 131.' },
  { timestamp: minutesAgo(12), level: 'error', service: 'kitsu', title: title(1), message: 'HTTP 429 from Kitsu.' },
  { timestamp: minutesAgo(13), level: 'info', service: '', title: '', message: 'Sync started.' },
  { timestamp: hoursAgo(5), level: 'warning', service: 'mal', title: title(12), message: 'No match found, queued for review.' },
  { timestamp: hoursAgo(5), level: 'info', service: 'mangabaka', title: title(5), message: 'Marked completed.' },
  { timestamp: hoursAgo(5), level: 'info', service: 'mangabaka', title: title(5), message: 'Marked completed.' },
]

export const scrobbleStatus: ScrobbleStatus = {
  connections: connectedConnections, running: false, lastSyncAt: minutesAgo(12), nextSyncAt: minutesAgo(-18),
  intervalMinutes: 30, planToRead: true, recent: recentSyncs, unmatched, log: activityLog,
}
export const scrobbleStatusQuiet: ScrobbleStatus = { ...scrobbleStatus, recent: [], unmatched: [], log: [], lastSyncAt: null }
export const scrobbleStatusDisconnected: ScrobbleStatus = { ...scrobbleStatusQuiet, connections: disconnectedConnections, nextSyncAt: null }
export const scrobbleStatusBackedOff: ScrobbleStatus = {
  ...scrobbleStatus,
  connections: connectedConnections.map((c) => (c.service === 'kitsu' ? { ...c, connected: false, backOffUntil: hoursAgo(-3) } : c)),
  recent: recentSyncs.map((r) => (r.service === 'kitsu' && r.error ? { ...r, error: 'Kitsu is rate limiting or blocking requests, so syncing to it is paused.' } : r)),
}
export const scrobbleStatusMixed: ScrobbleStatus = { ...scrobbleStatus, connections: mixedConnections }

export const importItems: RatingImportState['items'] = [
  [1, null, 9], [2, 7, 8], [5, 9, 10], [6, null, 6], [10, 8, 9], [12, 6, 5],
].map(([seriesId, localRating, remoteScore]) => ({ seriesId: seriesId as number, title: title(seriesId as number), localRating, remoteScore: remoteScore as number }))

export const importReady: RatingImportState = { running: false, computedAt: minutesAgo(1), error: null, items: importItems }
export const importRunning: RatingImportState = { running: true, computedAt: null, error: null, items: [] }
export const importEmpty: RatingImportState = { running: false, computedAt: minutesAgo(1), error: null, items: [] }
export const importFailed: RatingImportState = { running: false, computedAt: minutesAgo(1), error: 'AniList refused the saved token. Reconnect and try again.', items: [] }
