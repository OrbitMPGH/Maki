import { http, HttpResponse } from 'msw'
import type {
  QueueEtaDto,
  QueueFailureGroupDto,
  QueueHistoryDto,
  QueueHistoryGroupsDto,
  QueueItemDto,
  QueuePauseDto,
  TorrentImportPlanDto,
} from '../../../src/api/types'
import type {
  QueueFinishedDto,
  QueueIdleDto,
  QueueSeriesDto,
  QueueSeriesPageDto,
} from '../../../src/api/queueSeries'
import type {
  CutoffUnmetPageDto,
  CutoffUnmetRowDto,
  QualitySnapshotDto,
  TorrentProposalDto,
  UpgradeHistoryPageDto,
  UpgradeHistoryRowDto,
  UpgradeSettings,
  UpgradesSummaryDto,
} from '../../../src/api/upgrades'
import { api, daysAgo, hoursAgo, minutesAgo } from '../api'
import { catalogue } from '../shared'
import { sources, title } from './common'

let nextId = 100
const item = (seriesId: number, over: Partial<QueueItemDto>): QueueItemDto => ({
  id: nextId++,
  chapterId: 5000 + nextId,
  seriesId,
  seriesTitle: title(seriesId),
  releaseTitle: null,
  chapterTitle: null,
  chapterVolume: null,
  chapterNumber: '1',
  sourceName: 'mangadex',
  status: 'Queued',
  pagesTotal: 0,
  pagesDone: 0,
  retryCount: 0,
  nextAttempt: null,
  errorKey: null,
  errorParams: null,
  errorMessage: null,
  queuedAt: minutesAgo(12),
  completedAt: null,
  origin: 'manual',
  upgrade: null,
  seriesCoverUrl: `/api/v1/mediacover/${seriesId}/cover.jpg`,
  priority: 'normal',
  // Series 6 lives on the second root folder, the one the disk hold fixture holds.
  rootFolderId: seriesId === 6 ? 2 : 1,
  ...over,
})

const snapshot = (over: Partial<QualitySnapshotDto>): QualitySnapshotDto => ({
  tier: 'aggregator',
  sourceName: 'mangadex',
  group: null,
  pageCount: 24,
  medianWidth: 969,
  medianHeight: 1400,
  imageFormat: 'jpg',
  sizeBytes: 18_400_000,
  score: 0,
  ...over,
})

export const downloadingItem = item(1, {
  chapterNumber: '143',
  status: 'Downloading',
  pagesTotal: 22,
  pagesDone: 14,
  origin: 'monitorrefresh',
})
export const resolvingItem = item(9, { chapterNumber: '23', status: 'Resolving', sourceName: '?' })
export const packagingItem = item(11, {
  chapterNumber: '58',
  status: 'Packaging',
  sourceName: 'comick',
  pagesTotal: 30,
  pagesDone: 30,
})
export const queuedItems: QueueItemDto[] = [
  item(1, { chapterNumber: '144', origin: 'monitorrefresh' }),
  item(6, { chapterNumber: '205', sourceName: 'asura', origin: 'smartdownload' }),
  item(9, { chapterNumber: '24', sourceName: 'weebcentral', chapterVolume: 3 }),
]
export const rateLimitedItem = item(6, {
  chapterNumber: '206',
  sourceName: 'asura',
  status: 'RateLimited',
  nextAttempt: minutesAgo(-6),
  errorKey: 'error.download.rateLimited',
  errorParams: { source: 'Asura Scans' },
})
export const failedItems: QueueItemDto[] = [
  item(4, {
    chapterNumber: '31',
    status: 'Failed',
    retryCount: 3,
    nextAttempt: minutesAgo(-40),
    errorKey: 'error.download.noPages',
    pagesTotal: 18,
    pagesDone: 0,
  }),
  item(7, {
    chapterNumber: '12',
    sourceName: 'comick',
    status: 'Failed',
    retryCount: 1,
    errorKey: 'error.download.challengeNotSolved',
  }),
  item(5, {
    chapterNumber: null,
    chapterTitle: 'Epilogue: The Quiet Tide',
    status: 'Failed',
    errorMessage: 'HTTP 503 from upstream while fetching page 7',
  }),
]
export const awaitingImportItem = item(7, {
  chapterNumber: null,
  releaseTitle: 'Clockwork Tea House v01-v03 [Digital] [Maki Scans]',
  sourceName: 'torrent:Nyaa Mirror',
  status: 'AwaitingImport',
  origin: 'upgrade',
  queuedAt: hoursAgo(3),
})
/** A volume Maki took in place of chapters somebody asked for. */
export const volumeInPlaceItem = item(1, {
  chapterId: 0,
  chapterNumber: null,
  releaseTitle: 'Lanterns Over Kasumi v03 (2024) (Digital) (1r0n)',
  sourceName: 'madokami',
  status: 'Downloading',
  protocol: 'direct',
  pagesTotal: 100,
  pagesDone: 37,
  coveredChapterIds: [19, 20, 21, 22, 23].map((n) => 1000 + n * 10),
})
export const guardedItem = item(2, {
  chapterNumber: null,
  releaseTitle: 'The Ninth Kitchen v10 [Retail]',
  sourceName: 'torrent:Nyaa Mirror',
  status: 'AwaitingImport',
  origin: 'upgrade',
  errorKey: 'error.upgrades.volumeGuard',
  errorParams: { file: 'The Ninth Kitchen v10.cbz', reason: 'fewer_pages' },
})
export const upgradeItems: QueueItemDto[] = [
  item(10, {
    chapterNumber: '14',
    origin: 'upgrade',
    status: 'Downloading',
    pagesTotal: 20,
    pagesDone: 6,
    upgrade: {
      outcome: 'pending',
      reason: null,
      before: snapshot({ score: 0 }),
      predicted: snapshot({ tier: 'scanlator', sourceName: 'asura', medianWidth: 1400, score: 12 }),
      after: null,
      historyId: null,
      historyGroupId: null,
      reverted: false,
      trashAvailable: false,
      force: false,
    },
  }),
  item(12, {
    chapterNumber: '40',
    sourceName: 'comick',
    origin: 'upgrade',
    status: 'Completed',
    pagesTotal: 24,
    pagesDone: 24,
    upgrade: {
      outcome: 'rejected',
      reason: 'fewer_pages',
      before: snapshot({ score: 4 }),
      predicted: snapshot({ tier: 'official', score: 9 }),
      after: snapshot({ tier: 'official', pageCount: 19, score: 9 }),
      historyId: null,
      historyGroupId: null,
      reverted: false,
      trashAvailable: false,
      force: false,
    },
  }),
  item(8, {
    chapterNumber: '88',
    status: 'Queued',
    upgrade: {
      outcome: 'pending',
      reason: null,
      before: snapshot({ score: 2 }),
      predicted: null,
      after: null,
      historyId: null,
      historyGroupId: null,
      reverted: false,
      trashAvailable: false,
      force: true,
    },
  }),
]

export const queueItems: QueueItemDto[] = [
  downloadingItem,
  item(6, { chapterNumber: '204', sourceName: 'asura', status: 'Downloading', pagesTotal: 18, pagesDone: 5 }),
  resolvingItem,
  packagingItem,
  ...queuedItems,
  rateLimitedItem,
  awaitingImportItem,
  guardedItem,
  ...upgradeItems,
  ...failedItems,
]

export const queuePage = (items: QueueItemDto[], total = items.length): QueueHistoryDto => ({
  items,
  total,
  page: 1,
  pageSize: 200,
})

/** A long series title and a decimal chapter number, to see how the table wraps. */
export const longTitleItem = item(9, {
  seriesTitle: 'Grave Robber of the Seventh Hall: The Unabridged Account of the Lamp Keepers and Their Many Debts',
  chapterNumber: '22.5',
  chapterTitle: 'Extra',
  status: 'Queued',
})

const historyRow = (index: number): QueueItemDto => {
  const s = catalogue[index % catalogue.length]
  const cancelled = index % 9 === 4
  const failed = !cancelled && index % 11 === 7
  return item(s.id, {
    chapterNumber: String(s.chapters - (index % 4)),
    sourceName: sources[index % sources.length].name,
    status: cancelled ? 'Cancelled' : failed ? 'Failed' : 'Completed',
    errorKey: failed ? 'error.download.network' : null,
    pagesTotal: 20 + (index % 7),
    pagesDone: 20 + (index % 7),
    queuedAt: hoursAgo(2 + index * 3),
    completedAt: hoursAgo(1 + index * 3),
    origin: index % 5 === 0 ? 'smartdownload' : 'monitorrefresh',
  })
}
/** One series' burst: ten chapters in a few minutes, the last from a second source. */
export const historyBurst: QueueItemDto[] = Array.from({ length: 10 }, (_, i) => {
  // Not catalogue[0]: the first plain history row is that series, and would join the run.
  const s = catalogue[2]
  const number = s.chapters - i
  return item(s.id, {
    chapterNumber: String(number),
    chapterVolume: i >= 5 ? 3 : null,
    sourceName: sources[i === 0 ? 1 : 0].name,
    status: 'Completed',
    pagesTotal: 22,
    pagesDone: 22,
    queuedAt: minutesAgo(30 + i),
    completedAt: minutesAgo(10 + i),
    origin: 'monitorrefresh',
  })
})
export const historyItems: QueueItemDto[] = [
  ...historyBurst,
  ...Array.from({ length: 40 }, (_, i) => historyRow(i)),
]

/** Runs of the same series and status next to each other, the way the server folds them. */
const historyRuns = (items: QueueItemDto[]): QueueItemDto[][] => {
  const runs: QueueItemDto[][] = []
  for (const row of items) {
    const last = runs[runs.length - 1]
    if (last && last[0].seriesId === row.seriesId && last[0].status === row.status) last.push(row)
    else runs.push([row])
  }
  return runs
}

const filteredHistory = (request: Request): QueueItemDto[] => {
  const params = new URL(request.url).searchParams
  const status = params.get('status')
  const search = params.get('search')?.toLowerCase()
  return historyItems.filter(
    (row) =>
      (status === 'completed' ? row.status === 'Completed' : status === 'cancelled' ? row.status === 'Cancelled' : status === 'upgrades' ? row.upgrade !== null : true) &&
      (!search || row.seriesTitle.toLowerCase().includes(search)),
  )
}

export const noPause: QueuePauseDto = { all: null, sources: [] }
export const pausedAll: QueuePauseDto = { all: { until: null }, sources: [] }
export const pausedSources: QueuePauseDto = {
  all: null,
  sources: [
    { sourceName: 'weebcentral', until: minutesAgo(-90) },
    { sourceName: 'asura', until: null },
  ],
}

/** Series 9 paused on its own, and the second root folder short of space. */
export const pausedSeriesAndDisk: QueuePauseDto = {
  all: null,
  sources: [],
  series: [{ seriesId: 9, title: title(9), until: null }],
  diskHolds: [{ rootFolderId: 2, path: '/mnt/ssd/manga', freeBytes: 3.2 * 1024 ** 3, minFreeBytes: 5 * 1024 ** 3 }],
}

const RUNNING = ['FetchingPages', 'Downloading', 'Validating', 'Packaging', 'Importing']
const STOPPED = ['Failed', 'AwaitingImport']

/** One series' waiting row, for a queue made by hand. */
export const waitingSeries = (seriesId: number, over: Partial<QueueSeriesDto> = {}): QueueSeriesDto => ({
  seriesId,
  title: title(seriesId),
  coverUrl: `/api/v1/mediacover/${seriesId}/cover.jpg`,
  ranges: [{ from: 42, to: 129 }],
  moreRanges: 0,
  chapters: 88,
  chapterTitle: null,
  releases: 0,
  releaseTitle: null,
  volumes: [],
  inPlaceOf: 0,
  sources: [{ name: 'mangadex', count: 88 }],
  seconds: 2 * 3600,
  hold: null,
  paused: false,
  wait: null,
  next: false,
  running: false,
  movable: true,
  waiting: 88,
  removable: 88,
  failed: 0,
  review: 0,
  ...over,
})

/** The server's fold of rows into series, near enough for a story: every number is a range of its own. */
export function bySeries(items: QueueItemDto[], over: Partial<Omit<QueueSeriesPageDto, 'series'>> = {}): QueueSeriesPageDto {
  const active = items.filter((q) => q.status !== 'Completed' && q.status !== 'Cancelled')
  const running = active.filter((q) => RUNNING.includes(q.status))
  const ids = [...new Set(active.filter((q) => !running.includes(q)).map((q) => q.seriesId))]
  const series = ids.map((id) => {
    const rows = active.filter((q) => q.seriesId === id && !running.includes(q))
    const waits = rows.filter((q) => !STOPPED.includes(q.status))
    const told = waits.length > 0 ? waits : rows
    const chapters = told.filter((q) => q.releaseTitle === null)
    const releases = told.filter((q) => q.releaseTitle !== null)
    const numbers = chapters.flatMap((q) => (q.chapterNumber === null ? [] : [Number(q.chapterNumber)]))
    const sourceNames = [...new Set(told.map((q) => q.sourceName))]
    const late = waits.length === 1 && waits[0].status === 'RateLimited' ? waits[0] : null
    return waitingSeries(id, {
      title: rows[0].seriesTitle,
      ranges: numbers.map((n) => ({ from: n, to: n })),
      chapters: chapters.length,
      chapterTitle: chapters.length === 1 && numbers.length === 0 ? chapters[0].chapterTitle : null,
      releases: releases.length,
      releaseTitle: chapters.length === 0 && releases.length === 1 ? releases[0].releaseTitle : null,
      sources: sourceNames.map((name) => ({ name, count: told.filter((q) => q.sourceName === name).length })),
      seconds: waits.length > 0 ? 12 * 60 : null,
      wait: late && { kind: 'rateLimited', source: late.sourceName, until: late.nextAttempt },
      running: running.some((q) => q.seriesId === id),
      movable: waits.length > 0,
      waiting: waits.length,
      removable: rows.filter((q) => q.releaseTitle === null).length,
      failed: rows.filter((q) => q.status === 'Failed').length,
      review: rows.filter((q) => q.status === 'AwaitingImport').length,
    })
  })
  const rank = (row: QueueSeriesDto) => (row.waiting === 0 ? 2 : row.running ? 0 : 1)
  return {
    running,
    series: series.sort((x, y) => rank(x) - rank(y)),
    total: series.length,
    waiting: series.reduce((sum, row) => sum + row.waiting, 0),
    queueSeconds: 47 * 60,
    ...over,
  }
}

const waitingRows = (items: QueueItemDto[], seriesId: number) =>
  items.filter((q) => q.seriesId === seriesId && !RUNNING.includes(q.status) && q.status !== 'Completed' && q.status !== 'Cancelled')

/** The queue by series and what its rows open to, for these rows. */
export const queueOf = (items: QueueItemDto[], over?: Parameters<typeof bySeries>[1]) => [
  http.get(api('/queue/series'), () => HttpResponse.json(bySeries(items, over))),
  http.get(api('/queue/series/:seriesId/waiting'), ({ params }) => HttpResponse.json(waitingRows(items, Number(params.seriesId)))),
]

export const finishedDownloads: QueueFinishedDto[] = [2, 3, 5, 8].map((seriesId, i) => ({
  seriesId,
  title: title(seriesId),
  coverUrl: `/api/v1/mediacover/${seriesId}/cover.jpg`,
  ranges: [{ from: 20 + i, to: 20 + i * 3 }],
  moreRanges: 0,
  chapters: 1 + i * 2,
  chapterTitle: null,
  releaseTitle: null,
  finishedAt: minutesAgo(4 + i * 50),
  // The last one has nothing left to read.
  readChapterId: i === 3 ? null : 900 + i,
}))

export const idleQueue: QueueIdleDto = { lastCheckAt: minutesAgo(16), nextCheckAt: minutesAgo(-14), missing: 0 }

export const queueEta: QueueEtaDto = {
  queueSeconds: 47 * 60,
  series: [
    { seriesId: 1, seconds: 12 * 60, held: false },
    { seriesId: 6, seconds: 47 * 60, held: false },
    { seriesId: 9, seconds: 31 * 60, held: false },
  ],
  held: false,
}

export const failureGroups: QueueFailureGroupDto[] = [
  { reasonKey: 'error.download.noPages', sourceName: 'mangadex', count: 4 },
  { reasonKey: 'error.download.challengeNotSolved', sourceName: 'comick', count: 2 },
  { reasonKey: null, sourceName: 'weebcentral', count: 1 },
  { reasonKey: 'error.upgrades.volumeGuard', sourceName: 'torrent', count: 1, releases: 1 },
]
export const singleFailureGroup: QueueFailureGroupDto[] = [
  { reasonKey: 'error.download.noPages', sourceName: 'mangadex', count: 3 },
]

const single = (n: number) => ({
  chapterFileId: 910 + n,
  relativePath: `Clockwork Tea House/Clockwork Tea House - Ch.${String(n).padStart(3, '0')}.cbz`,
  size: 11_000_000,
  chapters: [String(n)],
})

const range = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, i) => String(from + i))

/**
 * A 32-chapter series: chapters 1 to 4 share one file, 5 and 6 are missing, 7 to 11 are single
 * files, 12 to 15 share one file, 31 and 32 are missing. The download's two volumes cover 1 to 14,
 * so a Replace trashes six files and keeps the 12 to 15 file for its chapter 15.
 */
export const importPlan = (queueItemId: number, over: Partial<TorrentImportPlanDto> = {}): TorrentImportPlanDto => ({
  parsingFingerprint: 'fp-7c1a',
  queueItemId,
  seriesId: 7,
  seriesTitle: title(7),
  releaseName: 'Clockwork Tea House v01-v03 [Digital] [Maki Scans]',
  files: [
    {
      fileName: 'Clockwork Tea House v01.cbz',
      size: 182_000_000,
      label: 'Vol.1',
      chapters: range(1, 6),
      newChapters: ['5', '6'],
      replaces: [
        { chapterFileId: 901, relativePath: 'Clockwork Tea House/Ch.1-4.cbz', size: 61_000_000, chapters: range(1, 4) },
      ],
      upgradeCount: 4,
      alreadyMetCount: 0,
    },
    {
      fileName: 'Clockwork Tea House v02.cbz',
      size: 176_000_000,
      label: 'Vol.2',
      chapters: range(7, 14),
      newChapters: [],
      replaces: [
        ...[7, 8, 9, 10, 11].map(single),
        { chapterFileId: 902, relativePath: 'Clockwork Tea House/Ch.12-15.cbz', size: 48_000_000, chapters: range(12, 15) },
      ],
      upgradeCount: 0,
      alreadyMetCount: 8,
    },
    {
      fileName: 'Clockwork Tea House v03.pdf',
      size: 0,
      label: null,
      chapters: [],
      newChapters: [],
      replaces: [],
      upgradeCount: 0,
      alreadyMetCount: 0,
    },
  ],
  error: null,
  hasConflicts: true,
  newChapterCount: 2,
  replacedFileCount: 7,
  isUpgrade: false,
  suggestedSkips: [],
  chapters: range(1, 32).map((label) => ({
    label,
    number: Number(label),
    hasFile: !['5', '6', '31', '32'].includes(label),
  })),
  ...over,
})

export const upgradeImportPlan = (queueItemId: number) =>
  importPlan(queueItemId, {
    isUpgrade: true,
    suggestedSkips: ['Clockwork Tea House v02.cbz'],
  })

const proposal: TorrentProposalDto = {
  id: 31,
  seriesId: 2,
  seriesTitle: title(2),
  title: 'The Ninth Kitchen v08-v10 [Digital] [Maki Scans]',
  indexer: 'Nyaa Mirror',
  sizeBytes: 612_000_000,
  span: { volumeStart: 8, volumeEnd: 10, chapters: [], wholeSeries: false },
  reasons: ['over_budget'],
  upgradeCount: 22,
  alreadyMetCount: 4,
  skippedCount: 0,
  missingCount: 0,
  unknownCount: 0,
  score: 14,
  tier: 'volume',
  status: 'pending',
  createdAtUtc: hoursAgo(20),
  resolvedAtUtc: null,
  queueItemId: null,
  seriesCoverUrl: '/api/v1/mediacover/2/cover.jpg',
}
export const proposals: TorrentProposalDto[] = [
  proposal,
  {
    ...proposal,
    id: 32,
    seriesId: 8,
    seriesTitle: title(8),
    seriesCoverUrl: '/api/v1/mediacover/8/cover.jpg',
    title: 'Bluefin Boys Complete Collection',
    span: { volumeStart: null, volumeEnd: null, chapters: [], wholeSeries: true },
    reasons: ['whole_series_pack'],
    sizeBytes: 4_300_000_000,
    upgradeCount: 0,
    missingCount: 210,
    tier: 'scanlator',
    createdAtUtc: daysAgo(2),
  },
]

export const upgradeSettings: UpgradeSettings = {
  enabled: true,
  defaultProfileId: 1,
  scanHour: 3,
  maxPerDay: 40,
  maxProbesPerRun: 200,
  quietPeriodDays: 7,
  trashRetentionDays: 14,
  scanIncognito: false,
  volumeSearch: true,
  torrentAutoGrabMaxBytes: 500_000_000,
  volumeMissingTolerance: 2,
  volumeSearchesPerRun: 10,
  proposalExpiryDays: 14,
  autoApprove: false,
  autoApproveMaxBytes: 12884901888,
  missingSearch: true,
  torrentMinSeeders: 1,
  unreadOnly: false,
}

export const upgradesSummary: UpgradesSummaryDto = {
  profilesConfigured: true,
  trashBytes: 1_480_000_000,
  trashFiles: 37,
  lastScanDate: '2026-10-19',
  scanRunning: false,
  pendingProposals: proposals.length,
  lastVolumeSearchDate: '2026-10-18',
}

const upgradeRow = (id: number, seriesId: number, chapter: number, over: Partial<UpgradeHistoryRowDto> = {}): UpgradeHistoryRowDto => ({
  id,
  seriesId,
  seriesTitle: title(seriesId),
  chapterId: 7000 + id,
  chapterNumber: chapter,
  chapterTitle: null,
  fileId: 8000 + id,
  fileName: `${title(seriesId)} - Ch.${chapter}.cbz`,
  before: snapshot({ score: 0 }),
  after: snapshot({ tier: 'scanlator', sourceName: 'asura', medianWidth: 1400, score: 11 }),
  profileName: 'Prefer sharp scans',
  trashBytes: 21_000_000,
  trashAvailable: true,
  createdAt: hoursAgo(5 + id),
  revertedAt: null,
  groupId: null,
  groupSize: 1,
  seriesCoverUrl: `/api/v1/mediacover/${seriesId}/cover.jpg`,
  ...over,
})
export const upgradeHistoryRows: UpgradeHistoryRowDto[] = [
  upgradeRow(1, 1, 130),
  upgradeRow(2, 6, 188, { revertedAt: hoursAgo(1), trashAvailable: false }),
  upgradeRow(3, 11, 41, { trashAvailable: false }),
  ...[4, 5, 6].map((id, i) =>
    upgradeRow(id, 2, 90 + i, { groupId: 'vol-9', groupSize: 3, fileName: 'The Ninth Kitchen v09.cbz', createdAt: daysAgo(1) }),
  ),
]
export const upgradeHistoryPage = (rows = upgradeHistoryRows): UpgradeHistoryPageDto => ({
  rows,
  total: rows.length,
  page: 1,
  pageSize: 25,
})

const cutoffRow = (seriesId: number, chapter: number, fileId: number): CutoffUnmetRowDto => ({
  seriesId,
  seriesTitle: title(seriesId),
  seriesCoverUrl: `/api/v1/mediacover/${seriesId}/cover.jpg`,
  chapterId: 6000 + fileId,
  chapterNumber: chapter,
  chapterTitle: null,
  fileId,
  fileName: `${title(seriesId)} - Ch.${chapter}.cbz`,
  quality: {
    fileId,
    tier: 'aggregator',
    group: null,
    pageCount: 22,
    medianWidth: 800,
    medianHeight: 1200,
    imageFormat: 'jpg',
    measured: true,
    score: 0,
    cutoffMet: false,
    trusted: false,
  },
  profileId: 1,
  profileName: 'Prefer sharp scans',
  cutoff: 'scanlator',
})
export const cutoffUnmetPage = (): CutoffUnmetPageDto => ({
  rows: [cutoffRow(1, 12, 1), cutoffRow(1, 13, 2), cutoffRow(6, 77, 3), cutoffRow(9, 4, 4), cutoffRow(11, 9, 5)],
  total: 5,
  page: 1,
  pageSize: 25,
})

const numberParam = (request: Request, name: string, fallback: number) =>
  Number(new URL(request.url).searchParams.get(name) ?? fallback)

export const queueHandlers = [
  http.get(api('/queue'), ({ request }) => {
    const seriesId = new URL(request.url).searchParams.get('seriesId')
    const items = seriesId ? queueItems.filter((q) => q.seriesId === Number(seriesId)) : queueItems
    return HttpResponse.json(queuePage(items))
  }),
  http.get(api('/queue/series/:seriesId/chapters'), ({ params }) =>
    HttpResponse.json(
      queueItems
        .filter((q) => q.seriesId === Number(params.seriesId) && q.chapterId !== null)
        .map((q) => ({ id: q.id, chapterId: q.chapterId, status: q.status })),
    ),
  ),
  http.get(api('/queue/history'), ({ request }) => {
    const page = numberParam(request, 'page', 1)
    const pageSize = numberParam(request, 'pageSize', 25)
    const rows = filteredHistory(request)
    return HttpResponse.json({
      items: rows.slice((page - 1) * pageSize, page * pageSize),
      total: rows.length,
      page,
      pageSize,
    } satisfies QueueHistoryDto)
  }),
  http.get(api('/queue/history/grouped'), ({ request }) => {
    const page = numberParam(request, 'page', 1)
    const pageSize = numberParam(request, 'pageSize', 25)
    const rows = filteredHistory(request)
    const runs = historyRuns(rows)
    return HttpResponse.json({
      entries: runs.slice((page - 1) * pageSize, page * pageSize).map((items) => ({ items })),
      total: runs.length,
      itemTotal: rows.length,
      page,
      pageSize,
    } satisfies QueueHistoryGroupsDto)
  }),
  http.get(api('/queue/pause'), () => HttpResponse.json(noPause)),
  http.put(api('/queue/pause'), async ({ request }) => {
    const body = (await request.json()) as { source?: string; resumeAt?: string }
    const until = body.resumeAt ?? null
    return HttpResponse.json(
      body.source ? { all: null, sources: [{ sourceName: body.source, until }] } : { all: { until }, sources: [] },
    )
  }),
  http.delete(api('/queue/pause'), () => HttpResponse.json(noPause)),
  http.put(api('/queue/pause/series'), async ({ request }) => {
    const body = (await request.json()) as { seriesId: number }
    return HttpResponse.json({
      ...noPause,
      series: [{ seriesId: body.seriesId, title: title(body.seriesId), until: null }],
      diskHolds: [],
    } satisfies QueuePauseDto)
  }),
  http.delete(api('/queue/pause/series/:id'), () => HttpResponse.json(noPause)),
  ...queueOf(queueItems),
  http.post(api('/queue/series/:id/next'), () => HttpResponse.json({ moved: 2, undo: 'a1', resumed: false })),
  http.post(api('/queue/series/:id/next/:undo/undo'), () => HttpResponse.json({ restored: 2, paused: false })),
  http.post(api('/queue/series/:id/move'), () => new HttpResponse(null, { status: 204 })),
  http.delete(api('/queue/series/:id'), () => HttpResponse.json({ removed: 2, undo: 'b1' })),
  http.post(api('/queue/series/:id/restore/:undo'), () => HttpResponse.json({ restored: 2, skipped: 0 })),
  http.get(api('/queue/finished'), () => HttpResponse.json(finishedDownloads)),
  http.get(api('/queue/idle'), () => HttpResponse.json(idleQueue)),
  http.get(api('/queue/eta'), () => HttpResponse.json(queueEta)),
  http.get(api('/queue/failed'), () => HttpResponse.json(failureGroups)),
  http.post(api('/queue/retry-failed'), () => HttpResponse.json({ affected: 6 })),
  http.post(api('/queue/remove-failed'), () => HttpResponse.json({ affected: 6 })),
  http.put(api('/queue/reorder'), () => new HttpResponse(null, { status: 204 })),
  http.delete(api('/queue'), () => HttpResponse.json({ cleared: queueItems.length })),
  http.get(api('/queue/:id/import-plan'), ({ params }) => {
    const id = Number(params.id)
    if (id === guardedItem.id) return HttpResponse.json(upgradeImportPlan(id))
    return HttpResponse.json(importPlan(id))
  }),
  http.post(api('/queue/:id/import'), () => HttpResponse.json({ imported: 3, linked: 20, skipped: 0, deleted: 3 })),
  http.post(api('/queue/:id/retry'), () => new HttpResponse(null, { status: 204 })),
  http.delete(api('/queue/:id'), () => new HttpResponse(null, { status: 204 })),
  http.post(api('/queue/:id/restore'), () => new HttpResponse(null, { status: 204 })),
  http.get(api('/search/sources'), () => HttpResponse.json(sources)),
  http.get(api('/upgrades/summary'), () => HttpResponse.json(upgradesSummary)),
  http.get(api('/settings/upgrades'), () => HttpResponse.json(upgradeSettings)),
  http.get(api('/upgrades/proposals'), () => HttpResponse.json(proposals)),
  http.get(api('/upgrades/history'), () => HttpResponse.json(upgradeHistoryPage())),
  http.get(api('/upgrades/cutoff-unmet'), () => HttpResponse.json(cutoffUnmetPage())),
  http.post(api('/upgrades/scan'), () => HttpResponse.json({ started: true })),
  http.post(api('/upgrades/volume-search'), () => HttpResponse.json({ started: true })),
  http.post(api('/upgrades/history/:id/revert'), () => HttpResponse.json(upgradeHistoryRows[0])),
  http.post(api('/upgrades/history/group/:id/revert'), () => HttpResponse.json({})),
  http.post(api('/upgrades/proposals/:id/:action'), () => HttpResponse.json({ queueItemId: 999 })),
]
