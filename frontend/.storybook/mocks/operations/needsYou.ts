import { http, HttpResponse } from 'msw'
import type { Permission } from '../../../src/api/auth'
import type { NeedsYouAction, NeedsYouEntry, NeedsYouExample, NeedsYouSummary } from '../../../src/api/needsYou'
import { api } from '../api'

/** Nothing is stuck. A story that shows the group answers these itself. */
export const needsYouHandlers = [
  http.get(api('/needs-you'), () => HttpResponse.json<NeedsYouEntry[]>([])),
  http.get(api('/needs-you/summary'), () => HttpResponse.json<NeedsYouSummary>({ count: 0, worst: null })),
]

/** Answers the list and the summary with these, as the server does: what waits by itself counts nowhere. */
export function needsYouWith(entries: NeedsYouEntry[] | (() => NeedsYouEntry[])) {
  const list = () => (typeof entries === 'function' ? entries() : entries)
  return [
    http.get(api('/needs-you'), ({ request }) => {
      const area = new URL(request.url).searchParams.get('area')
      const asked = list().filter((entry) => area === null || entry.area === area)
      return HttpResponse.json(area === 'activity' ? asked : asked.filter((entry) => !entry.retryAt))
    }),
    http.get(api('/needs-you/summary'), () => {
      const stuck = list().filter((entry) => !entry.retryAt)
      const health = stuck.filter((entry) => entry.area === 'health')
      return HttpResponse.json<NeedsYouSummary>({
        count: stuck.length,
        worst: stuck[0] ?? null,
        health: health.length,
        healthBlocked: health.some((entry) => entry.severity === 'blocked'),
      })
    }),
  ]
}

const series: NeedsYouExample[] = [
  { seriesId: 1, title: 'Lanterns Over Kasumi', coverUrl: '/api/v1/mediacover/1/cover.jpg' },
  { seriesId: 2, title: 'The Salt Archive', coverUrl: '/api/v1/mediacover/2/cover.jpg' },
  { seriesId: 3, title: 'Paper Moon Ferry', coverUrl: '/api/v1/mediacover/3/cover.jpg' },
]

const daysAgo = (days: number) => new Date(Date.now() - days * 86_400_000).toISOString()

const open = (path: string, permission: Permission = 'Admin'): NeedsYouAction => ({ code: 'open', args: { path }, permission })
const FOLDERS = open('/settings?tab=library&s=root-folders')
const QUEUE = open('/activity#queue', 'ManageDownloadQueue')

export const needsEntry = (entry: Partial<NeedsYouEntry> & Pick<NeedsYouEntry, 'id' | 'kind' | 'area' | 'actions'>): NeedsYouEntry => ({
  severity: 'attention',
  count: 1,
  since: null,
  examples: [],
  facts: {},
  detail: null,
  ...entry,
})

export const retryFailed = (reason: string, source: string | null): NeedsYouAction => ({
  code: 'queue.retryFailed',
  args: { reason, source },
  permission: 'ManageDownloadQueue',
})
export const removeFailed = (reason: string, source: string | null): NeedsYouAction => ({
  code: 'queue.removeFailed',
  args: { reason, source },
  permission: 'ManageDownloadQueue',
})

/** One failed cause, as the server groups them: by reason and source. */
export const failedCause = (
  cause: string,
  reason: string | null,
  source: string | null,
  actions: NeedsYouAction[],
  over: Partial<NeedsYouEntry> = {},
): NeedsYouEntry =>
  needsEntry({
    id: `download-failed:${reason ?? 'message'}:${source ?? 'any'}`,
    kind: 'download-failed',
    area: 'activity',
    count: 12,
    examples: series,
    actions,
    ...over,
    facts: { cause, reason, source, series: 3, seriesIds: series.map((s) => s.seriesId), releases: false, params: {}, ...over.facts },
  })

/** Every cause a failed download is grouped under, once. */
export const failedCauses: NeedsYouEntry[] = [
  failedCause('challengeWanted', 'error.download.challengeNotSolved', 'comick', [
    open('/settings?tab=downloads&s=flaresolverr'),
    removeFailed('error.download.challengeNotSolved', 'comick'),
  ]),
  failedCause('challengeDown', 'error.download.challengeNotSolved', 'asura', [open('/settings?tab=downloads&s=flaresolverr')]),
  failedCause('challengeRefused', 'error.download.challengeNotSolved', 'mangadex', [
    retryFailed('error.download.challengeNotSolved', 'mangadex'),
    removeFailed('error.download.challengeNotSolved', 'mangadex'),
  ]),
  failedCause('proxy', 'error.download.proxy', 'mangadex', [
    open('/settings?tab=downloads&s=source-proxy'),
    retryFailed('error.download.proxy', 'mangadex'),
  ]),
  failedCause('cantWrite', 'error.download.disk', null, [FOLDERS, retryFailed('error.download.disk', null)], {
    facts: { folders: 1, path: '/data/manga' },
  }),
  failedCause('upgradeBlocked', 'error.download.upgradeMoveFailed', 'mangadex', [
    FOLDERS,
    retryFailed('error.download.upgradeMoveFailed', 'mangadex'),
  ]),
  failedCause('needsPurchase', 'error.download.sourceNeedsPurchase', 'asura', [
    removeFailed('error.download.sourceNeedsPurchase', 'asura'),
    retryFailed('error.download.sourceNeedsPurchase', 'asura'),
  ]),
  failedCause('earlyAccess', 'error.download.earlyAccess', 'asura', [
    retryFailed('error.download.earlyAccess', 'asura'),
    removeFailed('error.download.earlyAccess', 'asura'),
  ]),
  failedCause('notDelivered', 'error.download.noPages', 'mangadex', [retryFailed('error.download.noPages', 'mangadex')]),
  failedCause('noSource', 'error.download.notListed', 'weebcentral', [
    retryFailed('error.download.notListed', 'weebcentral'),
    removeFailed('error.download.notListed', 'weebcentral'),
  ]),
  failedCause('torrentStuck', 'error.download.torrentNoPeers', 'torrent', [QUEUE, removeFailed('error.download.torrentNoPeers', 'torrent')], {
    count: 2,
    facts: { releases: true, series: 2 },
  }),
  failedCause('clientProblem', 'error.download.torrentClientError', 'torrent', [open('/settings?tab=downloads&s=downloadclient')], {
    count: 1,
    facts: { releases: true, series: 1, client: 'qBittorrent', release: 'The Salt Archive v04' },
  }),
  failedCause('filesDiffer', 'error.download.importRejected', 'torrent', [
    open('/series/2', 'ManageDownloadQueue'),
    removeFailed('error.download.importRejected', 'torrent'),
  ], { count: 1, examples: [series[1]], facts: { releases: true, series: 1, release: 'The Salt Archive v05' } }),
  failedCause('releaseUnusable', 'error.torrentImport.noComicsEmpty', 'torrent', [
    open('/series/3', 'ManageDownloadQueue'),
    removeFailed('error.torrentImport.noComicsEmpty', 'torrent'),
  ], { count: 1, examples: [series[2]], facts: { releases: true, series: 1, release: 'Paper Moon Ferry v02' } }),
  failedCause('gone', 'error.download.chapterGone', 'mangadex', [removeFailed('error.download.chapterGone', 'mangadex')]),
  failedCause('repair', 'error.download.repairNeedsReview', 'mangadex', [open('/health?tab=repairs')], { count: 1 }),
  failedCause('unknown', null, 'weebcentral', [QUEUE], { count: 1, detail: 'HTTP 418 from the site', facts: { chapter: 12, series: 1 } }),
]

export const waitingCause = (source: string, minutes: number): NeedsYouEntry =>
  failedCause('waiting', 'error.download.rateLimited', source, [], {
    id: `download-failed:waiting:${source}`,
    severity: 'waiting',
    count: 6,
    retryAt: new Date(Date.now() + minutes * 60_000).toISOString(),
  })

/** Every other kind, once. The worst first, as the server sorts them. */
export const otherKinds: NeedsYouEntry[] = [
  needsEntry({
    id: 'folder-offline:1',
    kind: 'folder-offline',
    area: 'health',
    severity: 'blocked',
    count: 58,
    since: daysAgo(2),
    examples: series,
    facts: { rootFolderId: 1, path: '/data/manga', reason: 'missing', checkIds: ['legacy:root:1', 'root:1'] },
    actions: [{ code: 'checks.refresh', args: {}, permission: 'Admin' }, FOLDERS],
  }),
  needsEntry({
    id: 'disk-full:2',
    kind: 'disk-full',
    area: 'activity',
    severity: 'blocked',
    count: 31,
    examples: series,
    facts: { rootFolderId: 2, path: '/data/webtoons', freeBytes: 3_300_000_000, minFreeBytes: 5_368_709_120 },
    actions: [FOLDERS],
  }),
  needsEntry({
    id: 'kavita-down',
    kind: 'kavita-down',
    area: 'scrobble',
    severity: 'blocked',
    since: daysAgo(1),
    facts: { check: 'Kavita', reason: 'health.check.connectionFailed', params: { service: 'Kavita' }, checkIds: ['Kavita'] },
    actions: [open('/settings?tab=integrations&s=kavita')],
  }),
  needsEntry({
    id: 'tracker-signed-out:anilist',
    kind: 'tracker-signed-out',
    area: 'scrobble',
    severity: 'blocked',
    facts: { tracker: 'anilist', name: 'AniList' },
    actions: [{ code: 'tracker.connect', args: { service: 'anilist' }, permission: 'UseTrackers' }],
  }),
  needsEntry({
    id: 'drop-folder-offline',
    kind: 'drop-folder-offline',
    area: 'import',
    severity: 'blocked',
    facts: { path: '/data/drop' },
    detail: 'Could not find a part of the path.',
    actions: [{ code: 'dropFolder.run', args: {}, permission: 'Admin' }, open('/settings?tab=library&s=drop-folder')],
  }),
  needsEntry({
    id: 'disk-low:disk:/',
    kind: 'disk-low',
    area: 'health',
    since: daysAgo(3),
    facts: { check: 'disk:/', reason: 'health.check.diskFree', params: { drive: '/', gib: 40.4, percent: 4.3 }, checkIds: ['disk:/'] },
    actions: [FOLDERS],
  }),
  needsEntry({
    id: 'connection-down:indexer',
    kind: 'connection-down',
    area: 'health',
    since: daysAgo(1),
    facts: { check: 'indexer', reason: 'health.check.connectionFailed', params: { service: 'Prowlarr' }, checkIds: ['indexer'] },
    actions: [open('/settings?tab=downloads&s=indexer')],
  }),
  needsEntry({
    id: 'check-failed:backup',
    kind: 'check-failed',
    area: 'health',
    since: daysAgo(9),
    facts: { check: 'backup', reason: 'health.check.noBackup', params: {}, checkIds: ['backup'] },
    actions: [open('/settings?tab=system&s=backup')],
  }),
  needsEntry({
    id: 'series-no-source',
    kind: 'series-no-source',
    area: 'health',
    count: 8,
    since: daysAgo(20),
    examples: series,
    facts: { checkIds: ['legacy:series:1', 'legacy:series:2'] },
    actions: [{ code: 'sources.autoMatch', args: { seriesIds: [1, 2, 3] }, permission: 'ManageSources' }],
  }),
  needsEntry({
    id: 'source-failing:mangadex',
    kind: 'source-failing',
    area: 'health',
    count: 14,
    since: daysAgo(2.2),
    examples: series,
    detail: 'HTTP 503 from the site',
    facts: { source: 'mangadex', checkIds: ['legacy:source:mangadex'] },
    actions: [{ code: 'checks.refreshSource', args: { source: 'mangadex' }, permission: 'Admin' }],
  }),
  needsEntry({
    id: 'file-problem:missing',
    kind: 'file-problem',
    area: 'health',
    count: 3552,
    since: daysAgo(40),
    examples: series,
    facts: { problem: 'missing' },
    actions: [open('/health?tab=files&kind=missing')],
  }),
  needsEntry({
    id: 'repair-review',
    kind: 'repair-review',
    area: 'health',
    since: daysAgo(4),
    examples: [series[0]],
    facts: { operationId: 31 },
    actions: [open('/health?tab=repairs')],
  }),
  needsEntry({
    id: 'repair-failed:repair:health.operation.error.downloadFailed',
    kind: 'repair-failed',
    area: 'health',
    since: daysAgo(4),
    examples: [series[1]],
    facts: { operation: 'repair', reason: 'health.operation.error.downloadFailed', params: {} },
    actions: [{ code: 'checks.retryOperation', args: { operationId: 32 }, permission: 'Admin' }],
  }),
  needsEntry({
    id: 'series-request',
    kind: 'series-request',
    area: 'requests',
    count: 2,
    since: daysAgo(6),
    examples: [
      { seriesId: null, title: 'Harbour of Glass', coverUrl: null },
      { seriesId: null, title: 'Nine Winters', coverUrl: null },
    ],
    actions: [open('/requests')],
  }),
  needsEntry({
    id: 'tracker-entry-gone:mangabaka',
    kind: 'tracker-entry-gone',
    area: 'scrobble',
    since: daysAgo(5),
    examples: [series[1]],
    facts: { tracker: 'mangabaka', name: 'MangaBaka' },
    actions: [open('/series/2', 'UseTrackers')],
  }),
  needsEntry({
    id: 'drop-folder-pending:unmatched',
    kind: 'drop-folder-pending',
    area: 'import',
    count: 3,
    since: daysAgo(1),
    facts: { reason: 'unmatched', files: ['Unheard Of 001.cbz', 'Unheard Of 002.cbz', 'Quiet Street 01.cbz'], problem: null },
    actions: [open('/import?mode=manual')],
  }),
  needsEntry({
    id: 'import-waiting',
    kind: 'import-waiting',
    area: 'activity',
    examples: [series[2]],
    facts: { release: 'Paper Moon Ferry v03 (Digital)', reason: 'error.upgrades.volumeGuard' },
    actions: [{ code: 'queue.reviewImport', args: { queueItemId: 7 }, permission: 'ManageDownloadQueue' }],
  }),
  needsEntry({
    id: 'downloads-paused:all',
    kind: 'downloads-paused',
    area: 'activity',
    count: 12,
    examples: series,
    facts: { scope: 'all' },
    actions: [{ code: 'queue.resume', args: {}, permission: 'ManageDownloadQueue' }],
  }),
  needsEntry({
    id: 'torrent-error',
    kind: 'torrent-error',
    area: 'activity',
    examples: [series[0]],
    facts: { release: 'Lanterns Over Kasumi v07', seriesIds: [series[0].seriesId] },
    detail: 'The tracker did not answer.',
    actions: [QUEUE],
  }),
  needsEntry({
    id: 'tracker-writes-failing:mangabaka',
    kind: 'tracker-writes-failing',
    area: 'scrobble',
    count: 2,
    examples: series.slice(0, 2),
    facts: { tracker: 'mangabaka', name: 'MangaBaka' },
    detail: 'MangaBaka answered 422',
    actions: [{ code: 'tracker.sync', args: {}, permission: 'UseTrackers' }],
  }),
  needsEntry({
    id: 'tracker-no-match:mangabaka',
    kind: 'tracker-no-match',
    area: 'scrobble',
    count: 1,
    examples: [{ seriesId: null, title: 'Nine Winters', coverUrl: null }],
    facts: { tracker: 'mangabaka', name: 'MangaBaka' },
    actions: [open('/scrobble', 'UseTrackers')],
  }),
]
