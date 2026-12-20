import { http, HttpResponse, type HttpHandler } from 'msw'
import { api, delRoutes, getPutRoutes, getRoutes, okRoutes, postJson, postRoutes, putJson, putRoutes } from './api'
import * as d from './settings/data'
import { pageConversionHandlers } from './settings/pageConversion'
import { creditGroupsHandlers } from './settings/creditGroups'
import { browseFoldersHandler } from './settings/folders'
import { healthOptions } from './operations/health'
import type { DropFolderSettings, DropFolderStatus } from '@/api/dropFolder'
import type { LogFileInfo, LogPage, LogSettings } from '@/api/logs'

const success = { success: true }
const logSettings = { level: 'Information', httpRequests: 'Minimal', slowRequestMs: 1000, fileSizeMb: 20, retainedFiles: 7, accessLog: false, accessLogRunning: false, logDir: '/config/logs' } satisfies LogSettings
const logFiles = [
  { name: 'maki-20261130.log', size: 482_113, modified: '2026-11-30T09:12:00Z', main: true }, { name: 'maki-20261129.log', size: 1_904_220, modified: '2026-11-29T23:59:00Z', main: true },
] satisfies LogFileInfo[]
const logPage = {
  latestId: 4, total: 4, components: ['ChapterDownloadProcessor', 'Http', 'Startup'],
  entries: [
    { id: 1, time: '2026-11-30T09:10:01Z', level: 'INF', component: 'Startup', message: 'Maki 0.40.0 started' },
    { id: 2, time: '2026-11-30T09:10:05Z', level: 'DBG', component: 'Http', message: 'GET /api/v1/queue responded 200 in 4 ms' },
    { id: 3, time: '2026-11-30T09:11:12Z', level: 'WRN', component: 'Http', message: 'GET /api/v1/recommendations/discover responded 200 in 1147 ms' },
    { id: 4, time: '2026-11-30T09:12:00Z', level: 'ERR', component: 'ChapterDownloadProcessor', message: 'Chapter 112 failed after 3 attempts', exception: 'System.IO.IOException: There is not enough space on the disk.\n   at Maki.Core.Cbz.CbzWriter.AddPageAsync()' },
  ],
} satisfies LogPage
const postMerge = (path: string, base: Record<string, unknown>) => http.post(api(path), async ({ request }) => HttpResponse.json({ ...base, ...((await request.json()) as object) }))
const putMerge = (path: string, base: Record<string, unknown> = {}) =>
  http.put(api(path), async ({ request, params }) => HttpResponse.json({ ...base, id: Number(params.id), ...((await request.json()) as object) }))
let creditScanSettings = { enabled: false }
export function resetSettingsMockState() { creditScanSettings = { enabled: false } }
export const settingsHandlers: HttpHandler[] = [
  ...getPutRoutes({
    '/health/options': healthOptions, '/settings/security': d.securitySettings, '/settings/signin': { coverMosaic: false }, '/settings/loginnames': { visible: false },
    '/settings/oidc': d.oidcSettings, '/settings/discover': d.discoverSettings, '/inbox/prefs': d.inboxPrefs, '/push/prefs': d.pushPrefs, '/settings/reader': d.readerSettings,
    '/settings/rating-prompts': { enabled: true, volumes: false }, '/settings/reading-status': { autoHoldDays: null, autoDropDays: null }, '/progress/settings': d.progressSettings,
    '/settings/library': d.libraryDefaults, '/settings/watermarks': { enabled: false, files: 0, series: 0 }, '/settings/monitoring': d.monitoring, '/settings/download': d.downloadSettings,
    '/settings/readcleanup': d.readFileCleanup, '/settings/sources/priority': d.sourcePriority, '/settings/sources/languages': d.sourceLanguages, '/scanlationgroups': d.scanlationGroups,
    '/settings/flaresolverr': d.flaresolverr, '/settings/source-proxy': d.sourceProxy, '/settings/downloadclient': d.downloadClient, '/settings/downloadclient/lifecycle': d.torrentLifecycle,
    '/settings/indexer/options': d.indexerOptions, '/settings/upgrades': d.upgradeSettings, '/settings/kavita': d.kavitaConnection, '/settings/scrobble': d.scrobbleSettings,
    '/settings/importlists': d.importListsSettings, '/logs/settings': logSettings, '/settings/updates': d.updateSettings, '/settings/backup': d.backupSettings,
  }),
  ...getRoutes({
    '/account/2fa': d.twoFactorOff, '/account/mint-proof': d.mintByPassword, '/account/apikeys': d.apiKeys, '/users': d.users, '/users/auditlog': d.authEvents,
    '/settings/usermode': { singleUser: false, available: false }, '/push/public-key': { publicKey: 'BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U' },
    '/reader/used': { used: true, kavita: true }, '/readingprofiles': d.readingProfiles, '/progress/summary': d.progressSummary, '/settings/opds': d.opdsOn,
    '/reader/import/kavita': { running: false, finishedAt: '2026-10-18T20:00:00Z', result: { seriesMatched: 38, chaptersMarked: 912, seriesUnmatched: 3, seriesFailed: 0, failedTitles: [] }, error: null },
    '/rootfolder': d.rootFolders, '/settings/creditscan': () => creditScanSettings, '/settings/nameparsing': d.nameParsing, '/settings/naming/tokens': d.namingTokens,
    '/settings/recommendations': d.recommendationIndex, '/settings/metadata/dump-progress': d.dumpProgressIdle, '/pageconversion': d.pageConversionIdle, '/upscaling': d.upscalingOn,
    '/recyclebin': d.recycleBin, '/recyclebin/retention': { days: 14 }, '/search/sources': d.sources, '/custom-sources': [], '/custom-sources/repositories': d.customRepositories,
    '/custom-sources/:id/update': d.customSourceUpdatePreview, '/custom-sources/:id': d.customSourcesList[0].definition, '/settings/connection-tests': d.connectionTests,
    '/settings/downloadclient/kinds': d.downloadClientKinds, '/settings/indexer/indexers': d.indexerList, '/upgrade-profiles': d.upgradeProfiles, '/quality-formats': d.qualityFormats,
    '/settings/kavita/libraries': d.kavitaLibraries, '/settings/suwayomi': d.suwayomiConnection, '/scrobble/status': d.scrobbleStatus, '/importlists': d.importListsStatus,
    '/notifications': d.notificationConnections, '/notifications/providers': d.providers, '/tags': d.tags, '/tags/rules': d.autoTagRules, '/tags/rules/:id/preview': { count: 12 },
    '/rootfolder/rules': d.rootFolderRules, '/rootfolder/rules/test': { rootFolderId: 2, ruleId: 1 },
    '/dropfolder/settings': { enabled: false, path: null, intervalMinutes: 5, placement: 'copy' } satisfies DropFolderSettings,
    '/dropfolder': { enabled: false, path: null, lastRunAt: null, lastError: null, pending: [] } satisfies DropFolderStatus, '/system/status': { version: '0.32.0' },
    '/system/update': d.updateStatusCurrent, '/system/host': d.hostDocker, '/logs/files': logFiles, '/logs/files/:name': logPage, '/system/backups': d.backups,
    '/system/image-cache': d.imageCache,
  }),
  ...okRoutes('delete', [
    '/account/apikeys/:id', '/account/oidc', '/users/:id', '/users/:id/oidc', '/readingprofiles/:id', '/progress/goals/:id', '/rootfolder/:id', '/recyclebin/:id', '/custom-sources/:id',
    '/upgrade-profiles/:id', '/quality-formats/:id', '/importlists/skipped/:id', '/notifications/:id', '/tags/rules/:id', '/rootfolder/rules/:id', '/system/backups/:name', '/push/subscription',
  ]),
  ...okRoutes('post', [
    '/account/password', '/account/2fa/disable', '/account/sessions/revoke-all', '/auth/oidc/link', '/users/:id/2fa/reset', '/upgrades/proposals/:id/unblock', '/importlists/skipped/:id/ignore',
  ]),
  ...okRoutes('put', ['/recyclebin/retention', '/settings/suwayomi/sources/:id', '/importlists/prefs']),
  ...okRoutes('post', ['/system/restart', '/system/update/apply'], 202),
  ...['/settings/ui', '/settings/indexer', '/custom-sources/repositories/autoupdate', '/settings/kavita/user', '/scrobble/sofar'].map((p) => putJson(p)),
  ...putRoutes({ '/progress/goals': d.progressSummary.goals, '/rootfolder/rules/order': d.rootFolderRules, '/custom-sources/:id': { created: true, sourceName: 'custom-quietpen' } }),
  ...delRoutes({
    '/upscaling/models/:id': d.upscalingOn, '/upscaling/gpu-runtime': d.upscalingGpuRemoved, '/upscaling/setup/measure': d.upscalingOff,
    '/recyclebin': { deleted: 3, failed: 0 }, '/custom-sources/repositories': { detached: 2 },
  }),
  postJson('/importlists/run', { started: true }, 202),
  ...postRoutes({
    '/account/2fa/setup': { sharedKey: 'JBSW Y3DP EHPK 3PXP', authenticatorUri: 'otpauth://totp/Maki:maki?secret=JBSWY3DPEHPK3PXP&issuer=Maki' },
    '/account/2fa/enable': { recoveryCodes: ['a1b2-c3d4', 'e5f6-g7h8', 'i9j0-k1l2', 'm3n4-o5p6'] },
    '/account/2fa/recovery-codes': { recoveryCodes: ['q1w2-e3r4', 't5y6-u7i8'] },
    '/push/subscription': { subscribed: true }, '/push/test': { sent: 1, failed: 0 },
    '/settings/opds/token': { ...d.opdsOn, tokenPrefix: 'f07be2', feedUrl: '/api/v1/opds/f07be2c19a44d85e7a30' },
    '/reader/import/kavita': {}, '/series/rename': [],
    '/settings/recommendations/model': { model: 'base', switching: false, reason: 'Already using base.' },
    '/settings/recommendations/build': { started: true }, '/settings/metadata/refresh': { started: true, alreadyRunning: false },
    '/pageconversion/start': d.pageConversionRunning,
    '/pageconversion/pause': { ...d.pageConversionRunning, pass: { ...d.pageConversionRunning.pass, state: 'paused', currentFile: null } },
    '/upscaling/models/:id/download': d.upscalingOn, '/upscaling/cache/clear': { ...d.upscalingOn, cache: { bytes: 0, files: 0 } },
    '/upscaling/benchmark': { seconds: 5.5, engine: 'onnxruntime', device: 'CPU' },
    '/upscaling/calibrate': { ...d.upscalingOn, engine: { ...d.upscalingOn.engine, calibration: 'due' } },
    '/upscaling/gpu-runtime/install': d.upscalingGpuInstalling, '/upscaling/setup/rescan': d.upscalingOff, '/upscaling/setup/measure': d.upscalingOff,
    '/upscaling/setup/measure/skip': d.upscalingOff, '/upscaling/setup/apply': d.upscalingOn,
    '/recyclebin/:id/restore': { linked: true, chapters: 1 },
    '/custom-sources/repositories': d.customRepositories[0], '/custom-sources/repositories/refresh': d.customRepositories,
    '/custom-sources/repositories/install': { created: true, sourceName: 'custom-lantern' },
    '/custom-sources/:id/update': { created: false, sourceName: 'custom-quietpen' }, '/custom-sources/:id/revert': { created: false, sourceName: 'custom-quietpen' },
    '/custom-sources/test': d.customSourceTestReport, '/custom-sources/probe': d.customSourceProbe, '/custom-sources/probe/search': d.customSourceSearchProbe,
    '/settings/flaresolverr/test': success, '/settings/source-proxy/test': { success: true, status: 403, allowsPrivate: false, flareSolverr: true },
    '/settings/downloadclient/test': success, '/settings/downloadclient/lifecycle/import': { seedRatio: 2, seedMinutes: 4320, found: true },
    '/settings/indexer/test': success, '/upgrades/scan': { started: true }, '/settings/kavita/test': success,
    '/settings/suwayomi/test': { success: true, version: 'v2.1.1', buildType: 'Stable', sourceCount: 12 },
    '/settings/suwayomi/sources/refresh': { reachable: true, error: null, installed: 3 },
    '/scrobble/sync': { message: 'Sync started' }, '/scrobble/auth/:service/disconnect': { message: 'Disconnected' },
    '/notifications/test': success, '/tags/rules/:id/apply': { tagged: 12 }, '/settings/updates/check': d.updateStatusCurrent,
    '/system/backups': d.backups[0], '/system/backups/:name/restore': { message: 'Restoring, Maki will restart.' }, '/system/image-cache/rebuild': { started: true },
  }),
  postMerge('/users', { ...d.users[1], id: 9 }),
  putMerge('/users/:id', { ...d.users[1] }),
  postMerge('/readingprofiles', { id: 10 }),
  putMerge('/readingprofiles/:id'),
  postMerge('/upgrade-profiles', { id: 9, version: 1, seriesCount: 0 }),
  putMerge('/upgrade-profiles/:id', { version: 2, seriesCount: 0 }),
  postMerge('/quality-formats', { id: 9, version: 1, profileCount: 0 }),
  putMerge('/quality-formats/:id', { version: 2, profileCount: 0 }),
  postMerge('/notifications', { id: 9, lastAttemptAt: null, lastSuccessAt: null, lastError: null, consecutiveFailures: 0 }),
  putMerge('/notifications/:id', { lastAttemptAt: null, lastSuccessAt: null, lastError: null, consecutiveFailures: 0 }),
  postMerge('/tags/rules', { id: 9 }),
  putMerge('/tags/rules/:id'),
  postMerge('/rootfolder/rules', { id: 9, position: 2 }),
  putMerge('/rootfolder/rules/:id', { position: 0 }),
  browseFoldersHandler,
  ...creditGroupsHandlers(),
  ...pageConversionHandlers,
  http.post(api('/account/apikeys'), async ({ request }) => {
    const body = (await request.json()) as { name: string; scope?: 'Full' | 'Opds' }
    return HttpResponse.json({
      key: { id: 4, name: body.name, prefix: 'mk_9z8y', scope: body.scope ?? 'Full', createdAt: new Date().toISOString(), lastUsedAt: null, revokedAt: null },
      secret: 'mk_9z8y_example-secret-shown-once',
    })
  }),
  http.put(api('/settings/usermode'), async ({ request }) => { const { singleUser } = (await request.json()) as { singleUser: boolean }; return HttpResponse.json({ singleUser, available: true }) }),
  http.put(api('/settings/opds'), async ({ request }) => {
    const body = (await request.json()) as { enabled: boolean; trackProgress: boolean }
    return HttpResponse.json({ ...d.opdsOn, ...body, feedUrl: body.enabled ? '/api/v1/opds/a91f3c8e5d2b47f0b6c1' : null })
  }),
  http.post(api('/rootfolder'), async ({ request }) => {
    const { path } = (await request.json()) as { path: string }
    return HttpResponse.json({ id: 9, path, freeSpace: 500 * 1024 ** 3, accessible: true })
  }),
  http.put(api('/settings/creditscan'), async ({ request }) => { creditScanSettings = (await request.json()) as { enabled: boolean }; return HttpResponse.json(creditScanSettings) }),
  http.put(api('/settings/nameparsing'), async ({ request }) => { const { languages } = (await request.json()) as { languages: string[] }; return HttpResponse.json({ ...d.nameParsing, languages }) }),
  http.post(api('/settings/naming/preview'), async ({ request }) => {
    const body = (await request.json()) as { seriesFolderFormat: string; chapterFormat: string; chapterTitleFormat?: string }
    const bad = (s: string) => (s.includes('{') && !s.includes('}') ? ['The token is not closed.'] : [])
    const titleFormat = body.chapterTitleFormat?.trim() ?? ''
    const renderTitle = (titled: boolean) =>
      !titleFormat
        ? titled ? 'The Valley Forgets' : 'Ch.24'
        : titleFormat.replace('{Series Title}', 'Lanterns Over Kasumi').replace('{Chapter Number}', '24').replace('{Chapter Volume}', titled ? '3' : '').replace('{Chapter Title}', titled ? 'The Valley Forgets' : '')
    return HttpResponse.json({
      seriesFolder: body.seriesFolderFormat.replace('{Series TitleYear}', 'Lanterns Over Kasumi (2021)').replace('{Series Title}', 'Lanterns Over Kasumi'),
      chapterFile: body.chapterFormat.replace('{Series Title}', 'Lanterns Over Kasumi').replace('{Chapter:000}', '012'),
      seriesFolderErrors: bad(body.seriesFolderFormat), chapterErrors: bad(body.chapterFormat), chapterTitleTitled: renderTitle(true),
      chapterTitleUntitled: renderTitle(false), chapterTitleOneShot: 'The One-Shot', chapterTitleErrors: titleFormat ? bad(titleFormat) : [],
    })
  }),
  http.put(api('/pageconversion/settings'), async ({ request }) => HttpResponse.json({ ...d.pageConversionIdle, settings: await request.json() })),
  http.put(api('/pageconversion/parallel'), async ({ request }) => {
    const { limit } = (await request.json()) as { limit: number | null }
    return HttpResponse.json({ ...d.pageConversionIdle, parallel: { ...d.pageConversionIdle.parallel, limit } })
  }),
  http.put(api('/upscaling/settings'), async ({ request }) => HttpResponse.json({ ...d.upscalingOn, settings: await request.json() })),
  http.get(api('/upgrades/proposals'), ({ request }) => HttpResponse.json(new URL(request.url).searchParams.get('status') === 'dismissed' ? d.declinedReleases : [])),
  http.get(api('/settings/indexer'), ({ request }) => HttpResponse.json(new URL(request.url).searchParams.get('backend') === 'jackett' ? d.indexerJackett : d.indexerProwlarr)),
  http.put(api('/settings/suwayomi'), async ({ request }) => {
    const body = (await request.json()) as { url: string | null; authMode: string; username: string | null; password: string | null }
    return HttpResponse.json({ url: body.url, authMode: body.authMode, username: body.username, passwordSet: body.password !== null })
  }),
  http.put(api('/scrobble/preferences/:service'), async ({ request, params }) => HttpResponse.json({ service: params.service, ...((await request.json()) as object) })),
  http.put(api('/system/host/network'), async ({ request }) => {
    const { allowNetwork } = (await request.json()) as { allowNetwork: boolean }
    return HttpResponse.json({ ...d.hostDesktop, configuredBindAddress: allowNetwork ? '*' : 'localhost', configuredNetworkAccess: allowNetwork })
  }),
  http.get(api('/logs/live'), ({ request }) => {
    const after = Number(new URL(request.url).searchParams.get('after') ?? 0)
    const entries = logPage.entries.filter((e) => e.id > after)
    return HttpResponse.json({ ...logPage, entries, total: entries.length, runId: 'story' })
  }),
]
export const settingsMsw = (...overrides: HttpHandler[]): HttpHandler[] => [...overrides, ...settingsHandlers]
