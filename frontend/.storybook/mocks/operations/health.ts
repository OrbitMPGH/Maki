import { http, HttpResponse } from 'msw'
import type { ImageCacheInfo } from '../../../src/api/hooks'
import type {
  Analysis,
  DuplicateCopy,
  FileDetail,
  FileGroup,
  FileOperation,
  HealthArea,
  HealthAreas,
  HealthCheck,
  HideRequest,
  HealthFile,
  HealthFilesPage,
  HealthFixed,
  MissingSummary,
  UnlinkedSummary,
  HealthFinding,
  HealthOperation,
  HealthOptions,
  HealthOverview,
  HealthScan,
  OperationDetail,
  OperationGroup,
  RunningWork,
  ScheduledJob,
  SeriesFilesPage,
  SeriesFilesRow,
  SeriesMap,
  SeriesMapFile,
  SourceFailures,
} from '../../../src/api/health'
import type { NeedsYouEntry } from '../../../src/api/needsYou'
import { areaOf } from '../../../src/lib/healthAreas'
import { isOpenIssue } from '../../../src/lib/healthHide'
import { api, cover, daysAgo, daysAhead, hoursAgo, minutesAgo, NOW } from '../api'

const check = (id: string, category: string, status: string, message: string, over: Partial<HealthCheck> = {}): HealthCheck => ({
  id,
  category,
  status,
  message,
  checkedAt: minutesAgo(8),
  acknowledged: false,
  ...over,
})

export const passingChecks: HealthCheck[] = [
  check('storage:root:1', 'storage', 'healthy', '/library/manga has 842 GB free (71%)'),
  check('storage:root:2', 'storage', 'healthy', '/library/manhwa has 311 GB free (44%)'),
  check('storage:backup', 'storage', 'healthy', 'Last backup was 2 days ago'),
  check('connections:metadata', 'connections', 'healthy', 'The metadata provider answered in 180 ms'),
  check('connections:downloadclient', 'connections', 'healthy', 'The download client is reachable'),
  check('system:database', 'system', 'healthy', 'The database passed its integrity check'),
  check('job:upgrades', 'job', 'ok', 'Upgrade scan ran today at 03:00'),
  check('downloads:queue', 'downloads', 'healthy', 'Nothing is stuck in the download queue'),
  check('library:roots', 'library', 'healthy', 'Every root folder is readable'),
]

export const warningChecks: HealthCheck[] = [
  check('storage:root:2', 'storage', 'warning', '/library/manhwa has 38 GB free (9%), below the 10% warning level'),
  check('storage:backup', 'storage', 'warning', 'The last backup was 11 days ago', { url: '/settings?tab=system' }),
  check('job:metadata', 'job', 'warning', 'The metadata refresh job has not finished in 3 days', { acknowledged: true, hiddenFor: 'worse' }),
  check('connections:flaresolverr', 'connections', 'unavailable', 'FlareSolverr is not configured, 1 source needs it', {
    url: '/settings?tab=downloads',
  }),
]

export const errorChecks: HealthCheck[] = [
  check('storage:root:1', 'storage', 'error', '/library/manga is not readable. Check that its drive or share is mounted.'),
  check('system:database', 'system', 'error', 'The database reported a failed integrity check'),
  check('connections:downloadclient', 'connections', 'error', 'The download client refused the connection'),
  ...warningChecks.slice(0, 2),
]

export const groupedChecks: HealthCheck[] = [
  check('legacy:source:comick', 'downloads', 'warning', 'Comick is failing to refresh 4 series'),
  ...['Bluefin Boys', 'Snowfield Letters', 'The Ninth Kitchen', 'Clockwork Tea House'].map((name, i) =>
    check(`legacy:series:${i + 1}`, 'library', 'warning', `${name} is monitored but has no enabled sources`),
  ),
  check('legacy:mapping:1', 'library', 'warning', 'Lanterns Over Kasumi is failing to refresh from Comick'),
  check('legacy:mapping:2', 'library', 'warning', 'Neon Shrine Maiden is failing to refresh from Comick'),
  check('legacy:mapping:3', 'library', 'warning', 'Under the Willow Gate is failing to refresh from Comick'),
  check('storage:root:1', 'storage', 'healthy', '/library/manga has 842 GB free (71%)'),
]

/** A row of Needs you with the checks behind it, as the server sends them. */
const needsEntry = (id: string, kind: string, checkIds: string[], over: Record<string, unknown> = {}) => {
  const { facts, ...rest } = over
  const open = { code: 'open', permission: 'Admin', args: { path: '/settings?tab=library&s=root-folders' } }
  return {
    id,
    kind,
    area: 'health',
    severity: 'attention',
    count: 1,
    since: hoursAgo(30),
    examples: [],
    detail: null,
    action: open,
    actions: [open],
    ...rest,
    facts: { checkIds, ...(facts as object | undefined) },
  } as unknown as NeedsYouEntry
}

/** Three drives behind one row, a failing source, a file problem, and one check nobody can settle. */
export const needsChecks: HealthCheck[] = [
  check('root:1', 'storage', 'error', '/library/manga is missing or not writable'),
  check('legacy:root:1', 'library', 'error', 'Root folder is not reachable: /library/manga'),
  check('staging:1', 'storage', 'unavailable', 'The download folder could not be measured'),
  check('legacy:source:comick', 'library', 'warning', 'Comick is failing to refresh 3 series'),
  check('job:metadata', 'job', 'warning', 'The metadata refresh job failed'),
  check('system:database', 'system', 'healthy', 'The database passed its integrity check'),
]

export const needsEntries: NeedsYouEntry[] = [
  needsEntry('folder-offline:1', 'folder-offline', ['root:1', 'legacy:root:1', 'staging:1'], { severity: 'blocked', count: 58 }),
  needsEntry('source-failing:comick', 'source-failing', ['legacy:source:comick'], { count: 3, facts: { source: 'comick' } }),
  { ...needsEntry('file-problem:missing', 'file-problem', []), facts: { problem: 'missing' } },
]

/**
 * Checks that can be hidden: the page, the Needs you group and the hide call answer from the same list.
 * `sent` collects what the page asked for.
 */
export function hidingHandlers(checks: HealthCheck[], entries: NeedsYouEntry[], sent: HideRequest[]) {
  let live = checks.map((c) => ({ ...c }))
  const idsOf = (entry: NeedsYouEntry) => (entry.facts.checkIds as string[] | undefined) ?? []
  const listed = () => entries.filter((e) => idsOf(e).length === 0 || idsOf(e).some((id) => live.some((c) => c.id === id && !c.acknowledged)))
  return [
    http.get(api('/health'), () => HttpResponse.json(overview({ checks: live }))),
    http.get(api('/needs-you'), () => HttpResponse.json(listed())),
    http.get(api('/health/areas'), () => HttpResponse.json(areasFrom(live, listed()))),
    http.post(api('/health/checks/hide'), async ({ request }) => {
      const body = (await request.json()) as HideRequest
      sent.push(body)
      live = live.map((c) =>
        body.ids.includes(c.id)
          ? {
              ...c,
              acknowledged: body.for !== null,
              hiddenFor: body.for,
              hiddenUntil: body.for === 'week' ? (body.until ?? daysAhead(7)) : null,
            }
          : c,
      )
      return HttpResponse.json({ updated: body.ids.length })
    }),
  ]
}

export const runningScan: HealthScan = { id: 7, status: 'running', completed: 1840, total: 6200, verify: false }
export const verifyScan: HealthScan = { id: 8, status: 'pending', completed: 0, total: 6200, verify: true }

export const overview = (over: Partial<HealthOverview> = {}): HealthOverview => ({
  checks: passingChecks,
  openFindings: 0,
  openFiles: 0,
  files: 6200,
  scans: [{ id: 6, status: 'completed', completed: 6200, total: 6200, verify: false }],
  scanNotes: [],
  lastFullScan: { finishedAt: hoursAgo(3), status: 'completed' },
  roots: [
    { id: 1, path: '/library/manga', offline: false, onHold: 0 },
    { id: 2, path: '/library/manhwa', offline: false, onHold: 0 },
  ],
  ...over,
})

/** The six areas as the server works them out from the same checks and entries. */
export const areasFrom = (checks: HealthCheck[], entries: NeedsYouEntry[] = [], over: Partial<HealthAreas> = {}): HealthAreas => {
  const open = checks.filter(isOpenIssue)
  const figures: Omit<HealthArea, 'state'>[] = [
    { id: 'library', figure: 'series', value: 214 },
    { id: 'files', figure: 'files', value: 6200 },
    { id: 'storage', figure: 'free', value: 311 * 1024 ** 3, name: '/library/manhwa' },
    { id: 'connections', figure: 'answered', value: 3, total: 3 },
    { id: 'downloads', figure: 'finished', value: 486 },
    { id: 'jobs', figure: 'ranJobs', value: 47 },
  ]
  return {
    checkedAt: minutesAgo(5),
    nextCheckAt: new Date(NOW.getTime() + 10 * 60_000).toISOString(),
    checking: false,
    areas: figures.map((figure): HealthArea => {
      const here = open.filter((c) => areaOf(c) === figure.id)
      const problem = figure.id === 'files' && entries.some((e) => e.kind === 'file-problem')
      if (problem) return { id: 'files', state: 'look', figure: 'openFiles', value: 12 }
      return { ...figure, state: here.some((c) => c.status === 'error') ? 'broken' : here.length > 0 ? 'look' : 'fine' }
    }),
    needs: entries.map((e) => e.id),
    openChecks: open.map((c) => c.id),
    ...over,
  }
}

export const fixedLately: HealthFixed[] = [
  { id: 41, message: 'C:\\ has room again', at: daysAgo(2) },
  { id: 38, message: 'Kitsu answers again', at: daysAgo(9) },
]

const finding = (id: number, fileId: number, kind: string, severity: string, message: string, state = 'open'): HealthFinding => ({
  id,
  fileId,
  version: `v${id}`,
  kind,
  severity,
  message,
  state,
})

const file = (id: number, relativePath: string, over: Partial<HealthFile> = {}): HealthFile => ({
  id,
  relativePath,
  version: `fv${id}`,
  rootFolderId: 1,
  seriesId: 1,
  chapterFileId: 3000 + id,
  size: 31_000_000,
  contentHash: `9f2c1ab07d${id}e44b8a6103c5d7e29f01a`,
  status: 'complete',
  analyzedAt: hoursAgo(6 + id),
  findings: [],
  ...over,
})

export const healthFiles: HealthFile[] = [
  file(1, 'Lanterns Over Kasumi/Lanterns Over Kasumi - Ch.57.cbz', {
    status: 'corrupt',
    findings: [finding(101, 1, 'corrupt', 'error', 'Page 12 failed its CRC check'), finding(102, 1, 'damagedImage', 'warning', 'Page 12 cannot be decoded')],
  }),
  file(2, 'Starlit Ferry/Starlit Ferry - Ch.4.cbz', {
    seriesId: undefined,
    chapterFileId: undefined,
    status: 'partial',
    findings: [finding(103, 2, 'unlinked', 'warning', 'This archive backs no chapter')],
  }),
  file(3, 'Clockwork Tea House/Clockwork Tea House - Ch.18.cbz', {
    seriesId: 7,
    chapterFileId: undefined,
    findings: [finding(104, 3, 'unlinked', 'warning', 'This archive backs no chapter'), finding(105, 3, 'duplicate', 'warning', 'Same chapter as another file')],
  }),
  file(4, 'The Ninth Kitchen/The Ninth Kitchen - Ch.61.cbz', {
    seriesId: 2,
    size: -1,
    status: 'failed',
    analyzedAt: undefined,
    findings: [finding(106, 4, 'missing', 'error', 'The file is no longer on disk')],
  }),
  file(5, 'Neon Shrine Maiden/Neon Shrine Maiden - Ch.12.cbz', {
    seriesId: 11,
    size: 0,
    findings: [finding(107, 5, 'empty', 'warning', 'The archive is empty', 'acknowledged')],
  }),
  file(6, 'Bluefin Boys/Bluefin Boys - Ch.1.cbz', { seriesId: 8, findings: [] }),
]

const analysis = (status: string, verified: boolean, pages = 18, over: Partial<Analysis> = {}): Analysis => ({
  status,
  hash: verified ? 'ab12cd34' : undefined,
  verified,
  pages: Array.from({ length: pages }, (_, i) => ({ name: `${String(i + 1).padStart(3, '0')}.jpg`, width: 969, height: 1400 })),
  problems: [],
  ...over,
})

export const fileDetails: Record<number, FileDetail> = {
  1: {
    file: healthFiles[0],
    rootOffline: false,
    analysis: analysis('corrupt', true, 22, {
      problems: [{ kind: 'corrupt', severity: 'error', message: 'Page 12 failed its CRC check' }],
    }),
    findings: healthFiles[0].findings,
    chapters: [{ id: 5701, number: 57, title: 'The Lamp Keeper', wanted: true }],
    mappings: [
      { id: 1, sourceName: 'MangaDex', priority: 1 },
      { id: 2, sourceName: 'Comick', priority: 2 },
    ],
    match: null,
    copies: [],
    relinkTo: null,
    moved: null,
    recordSize: null,
    recordPages: null,
  },
  2: {
    file: healthFiles[1],
    rootOffline: false,
    analysis: analysis('partial', false, 20, {
      problems: [{ kind: 'incomplete', severity: 'info', message: 'Indexed only: page contents were not read.' }],
    }),
    findings: healthFiles[1].findings,
    chapters: [],
    mappings: [],
    match: {
      recognized: true,
      labelKind: 'chapter',
      number: 4,
      seriesId: 13,
      seriesTitle: 'Starlit Ferry',
      chapters: [{ id: 1304, number: 4, title: 'Low Tide', hasFile: false }],
      counterparts: [],
    },
    copies: [],
    relinkTo: null,
    moved: null,
    recordSize: null,
    recordPages: null,
  },
  3: {
    file: healthFiles[2],
    rootOffline: false,
    analysis: analysis('complete', true, 30),
    findings: healthFiles[2].findings,
    chapters: [],
    mappings: [{ id: 3, sourceName: 'Comick', priority: 1 }],
    match: {
      recognized: true,
      labelKind: 'chapter',
      number: 18,
      seriesId: 7,
      seriesTitle: 'Clockwork Tea House',
      chapters: [{ id: 718, number: 18, title: 'Steam and Silence', hasFile: true }],
      counterparts: [
        {
          chapterFileId: 3318,
          relativePath: 'Clockwork Tea House/Clockwork Tea House - Ch.18 [Comick].cbz',
          size: 28_400_000,
          sourceName: 'Comick',
          healthFileId: 9,
          version: 'fv9',
          status: 'complete',
          pages: 28,
          pixelHeight: 39_200,
          contentHash: '55aa0e12fbd34c81',
          chapterIds: [718],
        },
      ],
    },
    copies: [],
    relinkTo: null,
    moved: null,
    recordSize: null,
    recordPages: null,
  },
  4: {
    file: healthFiles[3],
    rootOffline: false,
    analysis: analysis('failed', false, 0),
    findings: healthFiles[3].findings,
    chapters: [
      { id: 6101, number: 61, title: 'The Ninth Course', wanted: true },
      { id: 6102, number: 62, wanted: false },
    ],
    mappings: [{ id: 4, sourceName: 'MangaDex', priority: 1 }],
    match: null,
    copies: [],
    relinkTo: null,
    moved: null,
    recordSize: null,
    recordPages: null,
  },
}

/** Volume 10 twice over: the copy chapters 77 to 85 read from, and a byte-identical spare beside it. */
const volumeHash = 'c0ffee5d1e7a20b49e8f3d6a71b2c4d5'
const volumeSize = 212_400_000
const keptVolume = file(7, 'Ashen Crown Regression/Ashen Crown Regression v10.cbz', {
  seriesId: 9,
  size: volumeSize,
  contentHash: volumeHash,
  findings: [finding(108, 7, 'duplicate', 'warning', 'Byte-identical archives exist in the library')],
})
const spareVolume = file(8, 'Ashen Crown Regression/Ashen Crown Regression - Volume 10 (Digital).cbz', {
  seriesId: undefined,
  chapterFileId: undefined,
  size: volumeSize,
  contentHash: volumeHash,
  findings: [
    finding(109, 8, 'duplicate', 'warning', 'Byte-identical archives exist in the library'),
    finding(110, 8, 'unlinked', 'warning', 'This archive backs no chapter'),
  ],
})
const volumeChapters = Array.from({ length: 9 }, (_, i) => ({ id: 7700 + i, number: 77 + i }))
const volumeCopies: DuplicateCopy[] = [
  { id: 7, version: 'fv7', relativePath: keptVolume.relativePath, size: volumeSize, kept: true, spare: false, missing: false, rootPath: '/library/manga', chapters: volumeChapters },
  { id: 8, version: 'fv8', relativePath: spareVolume.relativePath, size: volumeSize, kept: false, spare: true, missing: false, rootPath: '/library/manga', chapters: [] },
]

/** The copy that backs the chapters: delete the spare, or hand the chapters to it and delete this one. */
export const keptDuplicateDetail: FileDetail = {
  rootOffline: false,
  file: keptVolume,
  analysis: analysis('complete', true, 184),
  findings: keptVolume.findings,
  chapters: volumeChapters.map((c) => ({ ...c, wanted: true })),
  mappings: [{ id: 5, sourceName: 'MangaDex', priority: 1 }],
  match: null,
  copies: volumeCopies,
  relinkTo: { id: 8, relativePath: spareVolume.relativePath },
  moved: null,
  recordSize: volumeSize,
  recordPages: 184,
}

/** The spare itself, opened from its own row: unlinked too, but its only rival is its own twin. */
export const spareDuplicateDetail: FileDetail = {
  rootOffline: false,
  file: spareVolume,
  analysis: analysis('complete', true, 184),
  findings: spareVolume.findings,
  chapters: [],
  mappings: [],
  match: {
    recognized: true,
    labelKind: 'volume',
    number: 10,
    seriesId: 9,
    seriesTitle: 'Ashen Crown Regression',
    chapters: volumeChapters.map((c) => ({ ...c, hasFile: true })),
    counterparts: [
      {
        chapterFileId: 3007,
        relativePath: keptVolume.relativePath,
        size: volumeSize,
        sourceName: 'Nyaa',
        healthFileId: 7,
        version: 'fv7',
        status: 'complete',
        pages: 184,
        pixelHeight: 257_600,
        contentHash: volumeHash,
        chapterIds: volumeChapters.map((c) => c.id),
      },
    ],
  },
  copies: volumeCopies,
  relinkTo: null,
  moved: null,
  recordSize: null,
  recordPages: null,
}

/** What the Duplicate filter serves: one row per set, the kept copy leading, and the spares for the cleanup bar. */
export const duplicateFilesPage: HealthFilesPage = {
  items: [{ ...keptVolume, copies: volumeCopies.map(({ id, version, relativePath, kept, spare, missing }) => ({ id, version, relativePath, kept, spare, missing, findings: id === 7 ? keptVolume.findings : spareVolume.findings })) }],
  total: 1,
  spares: { total: 1, items: [{ id: 8, version: 'fv8', relativePath: spareVolume.relativePath }] },
}

/** The Ninth Kitchen's folder renamed outside Maki: chapter 61 is gone from its old path and sits at the new one. */
export const missingMovedDetail: FileDetail = {
  ...fileDetails[4],
  moved: {
    targetId: 12,
    targetVersion: 'fv12',
    targetPath: 'The Ninth Kitchen (2021)/The Ninth Kitchen - Ch.61.cbz',
    targetSize: 30_400_000,
    targetPages: 22,
    evidence: 'samePages',
  },
}

/** Only the name matches, so the relink asks for a look first. */
export const missingWeakDetail: FileDetail = {
  ...missingMovedDetail,
  moved: { ...missingMovedDetail.moved!, targetPath: 'Unsorted/The Ninth Kitchen - Ch.61.cbz', evidence: 'nameOnly' },
}

/** A damaged archive only indexed so far: "Get a new copy" reads it in full first. */
export const damagedIndexedDetail: FileDetail = {
  ...fileDetails[1],
  analysis: analysis('corrupt', false, 22, {
    problems: [{ kind: 'corrupt', severity: 'error', message: 'Archive structure or entry data is corrupt' }],
  }),
}

const resizedFile = file(10, 'Snowfield Letters/Snowfield Letters - Ch.9.cbz', {
  seriesId: 12,
  size: 18_204_310,
  findings: [finding(111, 10, 'sizeMismatch', 'warning', 'Stored size differs from the file on disk')],
})

/** A tagger rewrote ComicInfo.xml, so the record's size is a few hundred bytes off. */
export const sizeMismatchDetail: FileDetail = {
  rootOffline: false,
  file: resizedFile,
  analysis: analysis('complete', true, 24),
  findings: resizedFile.findings,
  chapters: [{ id: 1209, number: 9, title: 'Thaw', wanted: true }],
  mappings: [{ id: 6, sourceName: 'MangaDex', priority: 1 }],
  match: null,
  copies: [],
  relinkTo: null,
  moved: null,
  recordSize: 18_203_980,
  recordPages: 24,
}

const unreadableFile = file(11, 'Iron Petal Academy/Iron Petal Academy - Ch.3.cbz', {
  seriesId: 14,
  status: 'partial',
  findings: [finding(112, 11, 'unreadable', 'warning', 'File cannot be accessed')],
})

export const unreadableDetail: FileDetail = {
  rootOffline: false,
  file: unreadableFile,
  analysis: analysis('partial', false, 0),
  findings: unreadableFile.findings,
  chapters: [{ id: 1403, number: 3, wanted: true }],
  mappings: [{ id: 7, sourceName: 'MangaDex', priority: 1 }],
  match: null,
  copies: [],
  relinkTo: null,
  moved: null,
  recordSize: 21_000_000,
  recordPages: 20,
}

/** What the Missing filter serves: one file found again, and one folder gone entirely. */
const missingRows = [
  healthFiles[3],
  file(13, 'Lanterns Over Kasumi/Lanterns Over Kasumi - Ch.12.cbz', {
    size: -1,
    status: 'failed',
    findings: [finding(113, 13, 'missing', 'error', 'File is missing')],
  }),
  file(14, 'Lanterns Over Kasumi/Lanterns Over Kasumi - Ch.13.cbz', {
    size: -1,
    status: 'failed',
    findings: [finding(114, 14, 'missing', 'error', 'File is missing')],
  }),
]
const missingMoves: MissingSummary = {
  total: 1,
  weak: 0,
  items: [
    {
      fileId: 4,
      version: 'fv4',
      relativePath: healthFiles[3].relativePath,
      targetId: 12,
      targetVersion: 'fv12',
      targetPath: 'The Ninth Kitchen (2021)/The Ninth Kitchen - Ch.61.cbz',
      evidence: 'samePages',
    },
  ],
  rows: { '4': { targetPath: 'The Ninth Kitchen (2021)/The Ninth Kitchen - Ch.61.cbz', evidence: 'samePages' } },
  gone: [
    {
      folder: 'Lanterns Over Kasumi',
      count: 2,
      items: missingRows.slice(1).map(({ id, version, relativePath }) => ({ id, version, relativePath })),
    },
  ],
  onHold: [],
}
export const missingFilesPage: HealthFilesPage = { items: missingRows, total: missingRows.length, moves: missingMoves }

/** The same filter with a folder of more files than one press takes, and folders of an offline root. */
export const heldFilesPage: HealthFilesPage = {
  items: missingRows,
  total: missingRows.length,
  moves: {
    ...missingMoves,
    total: 0,
    items: [],
    rows: {},
    gone: [{ ...missingMoves.gone[0], count: 187 }],
    onHold: [
      { folder: 'Clockwork Tea House', count: 146 },
      { folder: 'Neon Shrine Maiden', count: 1 },
    ],
  },
}

/** What the Unlinked filter serves: every file sorted into what it needs. */
const unlinkedRows: HealthFile[] = [
  { ...healthFiles[1], detail: { case: 'import' } },
  { ...healthFiles[2], detail: { case: 'rival' } },
  file(15, 'Loose Scans/Loose Scans 001.cbz', {
    seriesId: undefined,
    chapterFileId: undefined,
    findings: [finding(115, 15, 'unlinked', 'warning', 'Archive is not linked to any chapter')],
    detail: { case: 'outside', folder: 'Loose Scans' },
  }),
]
const unlinkedCases: UnlinkedSummary = {
  counts: [
    { case: 'import', count: 1 },
    { case: 'rival', count: 1 },
    { case: 'outside', count: 1 },
  ],
  outside: [{ folder: 'Loose Scans', count: 1 }],
  importable: { total: 1, items: [{ id: 2, version: 'fv2', relativePath: healthFiles[1].relativePath }] },
}
export const unlinkedFilesPage = (only: string | null): HealthFilesPage => {
  const items = unlinkedRows.filter((f) => !only || f.detail?.case === only)
  return { items, total: items.length, cases: unlinkedCases }
}

export const unlinkedNoSeries: FileDetail = {
  ...fileDetails[2],
  match: { recognized: true, labelKind: 'volumes', number: 1, volumeEnd: 3, chapters: [], counterparts: [] },
}
export const unlinkedUnrecognized: FileDetail = {
  ...fileDetails[2],
  match: { recognized: false, labelKind: 'unrecognized', chapters: [], counterparts: [] },
}

const operation = (id: number, fileId: number, kind: string, status: string, over: Partial<HealthOperation> = {}): HealthOperation => {
  const target = healthFiles.find((f) => f.id === fileId)
  const seriesTitle = target?.seriesId ? target.relativePath.split('/')[0] : null
  return {
    id,
    fileId,
    kind,
    status,
    version: `ov${id}`,
    createdAt: hoursAgo(id * 2),
    relativePath: target?.relativePath ?? null,
    seriesId: target?.seriesId ?? null,
    seriesTitle,
    coverUrl: target?.seriesId ? cover(target.seriesId) : null,
    ...over,
  }
}

export const operations: HealthOperation[] = [
  operation(1, 1, 'repair', 'review'),
  operation(2, 4, 'delete', 'review'),
  operation(3, 3, 'repair', 'running'),
  operation(4, 5, 'delete', 'completed'),
  operation(5, 2, 'repair', 'failed', { error: 'No source had a candidate for chapter 4' }),
]

const failedDeletionSeries = ['Lanterns Over Kasumi', 'The Ninth Kitchen', 'Snowfield Letters', 'Ashen Crown Regression', 'Iron Petal Academy']

/** A bulk delete that the filesystem refused a hundred times, plus two replacements waiting for review. */
export const manyFailedDeletions: HealthOperation[] = [
  operation(102, 1, 'repair', 'review'),
  operation(101, 3, 'repair', 'review'),
  ...Array.from({ length: 100 }, (_, i) => {
    const title = failedDeletionSeries[i % failedDeletionSeries.length]
    const seriesId = (i % failedDeletionSeries.length) + 1
    return operation(100 - i, 200 + i, 'delete', 'failed', {
      error: 'File deletion failed; file links retained',
      relativePath: `${title}/${title} - Ch.${40 + i}.cbz`,
      seriesId,
      seriesTitle: title,
      coverUrl: cover(seriesId),
      createdAt: hoursAgo(3),
    })
  }),
]

/** What HealthController.Operations does: one group per kind, status and error, newest first, three rows each. */
export const groupOperations = (items: HealthOperation[]): { items: OperationGroup[]; total: number } => {
  const groups = new Map<string, HealthOperation[]>()
  for (const op of [...items].sort((a, b) => b.id - a.id)) {
    const key = `${op.kind}|${op.status}|${op.error ?? ''}`
    groups.set(key, [...(groups.get(key) ?? []), op])
  }
  const list = [...groups].map(([key, rows]) => ({
    key,
    kind: rows[0].kind,
    status: rows[0].status,
    error: rows[0].error ?? null,
    count: rows.length,
    rows: rows.slice(0, 3),
  }))
  return { items: list, total: list.length }
}

/** The rows behind one group key, as `/operations/group` serves them. */
export const groupRows = (items: HealthOperation[], key: string, take: number) => {
  const rows = items.filter((op) => `${op.kind}|${op.status}|${op.error ?? ''}` === key).sort((a, b) => b.id - a.id)
  return { items: rows.slice(0, take), total: rows.length }
}

export const operationDetails: Record<number, OperationDetail> = {
  1: {
    operation: operations[0],
    file: healthFiles[0],
    chapters: [{ id: 5701, title: 'The Lamp Keeper', wanted: true }],
    candidates: [
      {
        chapterId: 5701,
        analysis: analysis('complete', true, 22),
      },
    ],
    requiresReset: true,
    retryable: false,
    relinkTo: null,
  },
  2: {
    operation: operations[1],
    file: healthFiles[3],
    chapters: [{ id: 6101, title: 'The Ninth Course', wanted: true }],
    candidates: [],
    requiresReset: false,
    retryable: false,
    relinkTo: null,
  },
  3: {
    operation: operations[2],
    file: healthFiles[2],
    chapters: [{ id: 718, title: 'Steam and Silence', wanted: false }],
    candidates: [],
    requiresReset: false,
    retryable: false,
    relinkTo: null,
  },
}
/** Deleting the copy that backs chapters, with an identical copy beside it to take them over. */
export const relinkDeleteDetail: OperationDetail = {
  operation: operation(6, 7, 'delete', 'review', { relativePath: keptVolume.relativePath, seriesId: 9, seriesTitle: 'Ashen Crown Regression' }),
  file: keptVolume,
  chapters: volumeChapters.map((c) => ({ ...c, wanted: true })),
  relinkTo: { id: 8, relativePath: spareVolume.relativePath },
  candidates: [],
  requiresReset: false,
  retryable: false,
}

export const historyEntries = [
  { id: 1, createdAt: minutesAgo(8), kind: 'scan', message: 'Index scan 6 finished: 6200 files, 3 new findings' },
  { id: 2, createdAt: hoursAgo(3), kind: 'transition', message: 'Disk space on /library/manhwa went from OK to Warning' },
  { id: 3, createdAt: hoursAgo(9), kind: 'repair', message: 'Replacement for Lanterns Over Kasumi - Ch.57.cbz is ready for review' },
  { id: 4, createdAt: daysAgo(1), kind: 'delete', message: 'Removed the record for Neon Shrine Maiden - Ch.12.cbz' },
  { id: 5, createdAt: daysAgo(2), kind: 'job', message: 'Upgrade scan ran and queued 3 chapters' },
]

export const healthOptions: HealthOptions = {
  warningPercent: 10,
  errorPercent: 3,
  warningGiB: 50,
  errorGiB: 10,
  backupDays: 7,
  timeZone: null,
  scanHour: 3,
  automaticScanning: true,
  scanWorkers: 0,
}

export const sourceFailures: SourceFailures = {
  series: [
    { id: 1, seriesId: 11, title: 'Neon Shrine Maiden', error: 'HTTP 403 while loading the chapter list', lastRefresh: hoursAgo(6) },
    { id: 2, seriesId: 12, title: 'Under the Willow Gate', error: 'The source answered with an error', lastRefresh: hoursAgo(9) },
    { id: 3, seriesId: 7, title: 'Clockwork Tea House', error: 'Could not reach the source' },
  ],
  refreshing: false,
  done: 0,
  total: 0,
}

export const imageCache: ImageCacheInfo = {
  status: {
    running: false,
    phase: 'idle',
    force: false,
    processed: 0,
    total: 0,
    downloaded: 0,
    failed: 0,
    skipped: 0,
    thumbnailsCleared: 0,
    startedAt: null,
    finishedAt: daysAgo(1),
    lastError: null,
  },
  usage: {
    coverFiles: 241,
    coverBytes: 98_000_000,
    thumbnailFiles: 5400,
    thumbnailBytes: 412_000_000,
    seriesTotal: 245,
    coversMissing: 4,
  },
}

/** A job mid-run, a page conversion and downloads, with the controls each gets. */
export const runningWork = {
  process: { cpuPercent: 46.5, memoryBytes: 1_180_000_000, cores: 8 },
  items: [
    { kind: 'job', label: 'Refresh metadata', startedAtUtc: minutesAgo(4), control: 'stop', stopId: '6393012' },
    { kind: 'prepareAhead', active: 1, waiting: 184 },
    {
      kind: 'pageConversion',
      startedAtUtc: minutesAgo(52),
      done: 312,
      waiting: 1840,
      detail: 'Lighthouse Keeper/Lighthouse Keeper v03.cbz',
      control: 'pause',
    },
    { kind: 'creditScan', active: 1, done: 48, waiting: 2210, detail: 'Lighthouse Keeper', control: 'pause' },
    { kind: 'watermarkScan', done: 1204, total: 5318, detail: 'Tower of the Pale Moon', phase: 'searching' },
    { kind: 'downloads', active: 2, waiting: 14, control: 'pause' },
  ],
} satisfies RunningWork

export const idleWork = { process: { cpuPercent: 0.4, memoryBytes: 240_000_000, cores: 8 }, items: [] } satisfies RunningWork

const job = (name: string, label: string, intervalSeconds: number | null, over: Partial<ScheduledJob> = {}): ScheduledJob => ({
  group: 'DEFAULT',
  name,
  label,
  intervalSeconds,
  lastRunUtc: intervalSeconds ? new Date(NOW.getTime() - intervalSeconds * 500).toISOString() : null,
  nextRunUtc: intervalSeconds ? new Date(NOW.getTime() + intervalSeconds * 500).toISOString() : null,
  running: false,
  paused: false,
  lastFailed: false,
  heavy: false,
  ...over,
})

export const scheduledJobs: ScheduledJob[] = [
  job('metadata-refresh', 'Refresh metadata', 86_400, { running: true, lastRunUtc: minutesAgo(4) }),
  job('health-check', 'Health checks', 900),
  job('refresh-monitored', 'Check monitored series for new chapters', 900),
  job('scheduled-backup', 'Scheduled backup', 3600, { lastFailed: true }),
  job('housekeeping', 'Housekeeping', 86_400),
  job('mangabaka-dump', 'Update the MangaBaka database', 21_600),
  job('completed-downloads', 'Import completed downloads', 15),
  job('scrobble', 'Scrobble sync', 60),
  job('embedding-index', 'Build the search index', null, { heavy: true }),
]

/** Page images are served per archive; the shared generated page stands in for them. */
const pageRedirect = (seed: string, n: string) => HttpResponse.redirect(`/mock/page/${encodeURIComponent(seed)}/${n}.svg`)

const KIND_OF: Partial<Record<FileGroup, string>> = { damaged: 'corrupt' }
/** One series' map: every chapter fine but the ones named. Ids are `first` plus the place. */
const seriesMap = (id: number, title: string, first: number, chapters: number, trouble: Record<number, FileGroup>, offline = false): SeriesMap => ({
  id,
  title,
  coverUrl: cover(title),
  offline,
  files: Array.from({ length: chapters }, (_, i): SeriesMapFile => {
    const number = i + 1
    const group = trouble[number] ?? 'fine'
    return {
      id: first + number,
      version: `fv${first + number}`,
      relativePath: `${title}/${title} - Ch.${number}.cbz`,
      number,
      numberEnd: number,
      volume: null,
      volumeEnd: null,
      group,
      listed: group !== 'fine',
      linked: group !== 'unlinked',
      spare: false,
      importable: group === 'unlinked',
      kinds: group === 'fine' ? [] : [KIND_OF[group] ?? group],
      reviewed: false,
    }
  }),
})
const from = (first: number, last: number, group: FileGroup) =>
  Object.fromEntries(Array.from({ length: last - first + 1 }, (_, i) => [first + i, group]))

export const seriesMaps: SeriesMap[] = [
  seriesMap(1, 'Lanterns Over Kasumi', 1000, 98, { ...from(41, 48, 'missing'), 12: 'damaged', 55: 'damaged', 77: 'damaged' }),
  seriesMap(2, 'The Ninth Kitchen', 2000, 5, { 5: 'missing' }),
  seriesMap(9, 'Ashen Crown Regression', 9000, 654, { ...from(120, 126, 'duplicate'), 301: 'duplicate', 302: 'sizeMismatch', 303: 'unreadable' }),
  seriesMap(7, 'Clockwork Tea House', 7000, 64, from(36, 64, 'unlinked')),
  seriesMap(13, 'Starlit Ferry', 13000, 6, from(2, 6, 'missing'), true),
]

const ORDER: FileGroup[] = ['missing', 'damaged', 'duplicate', 'unlinked', 'unreadable', 'sizeMismatch', 'other']
export const seriesRow = ({ id, title, coverUrl, offline, files }: SeriesMap): SeriesFilesRow => {
  const count = (...groups: FileGroup[]) => files.filter((f) => groups.includes(f.group)).length
  const runs: SeriesFilesRow['runs'] = []
  for (const { group, number } of files) {
    const label = group === 'fine' ? null : String(number)
    const last = runs.at(-1)
    if (last?.group === group) Object.assign(last, { count: last.count + 1, last: label })
    else runs.push({ group, count: 1, first: label, last: label })
  }
  const actions: SeriesFilesRow['actions'] = [
    { kind: 'download' as const, count: count('missing', 'damaged') },
    { kind: 'compare' as const, count: count('duplicate'), fileId: files.find((f) => f.group === 'duplicate')?.id },
    { kind: 'import' as const, count: count('unlinked') },
    { kind: 'records' as const, count: count('sizeMismatch') },
    { kind: 'look' as const, count: count('unreadable'), fileId: files.find((f) => f.group === 'unreadable')?.id },
  ].filter((action) => action.count > 0)
  return {
    id,
    title,
    coverUrl,
    files: files.filter((f) => f.listed).length,
    total: files.length,
    groups: ORDER.map((group) => ({ group, count: count(group) })).filter((g) => g.count > 0),
    runs,
    offline,
    actions: offline ? [] : actions,
  }
}

export const seriesFilesPage = (maps: SeriesMap[], over: Partial<SeriesFilesPage> = {}): SeriesFilesPage => {
  const items = maps.map(seriesRow)
  const files = items.reduce((sum, row) => sum + row.files, 0) + (over.loose?.files ?? 0)
  return { total: items.length, files, before: 0, items, loose: null, kinds: [], ...over }
}

export const looseFiles: SeriesFilesPage['loose'] = {
  files: 28,
  folders: 6,
  names: ['Copper Moth', 'Sugar Days', 'Overgrown'],
  groups: [{ group: 'unlinked', count: 28 }],
}

const mappedDetail = (id: number): FileDetail | undefined => {
  const map = seriesMaps.find((m) => m.files.some((f) => f.id === id))
  const mapped = map?.files.find((f) => f.id === id)
  if (!map || !mapped) return undefined
  const like = mapped.group === 'missing' ? fileDetails[4] : mapped.group === 'duplicate' ? keptDuplicateDetail : fileDetails[1]
  const { relativePath, version, group } = mapped
  const number = mapped.number ?? undefined
  return {
    ...like,
    file: { ...like.file, id, seriesId: map.id, relativePath, version },
    chapters: [{ id, number, wanted: true }],
    findings: group === 'fine' ? [] : like.findings,
    rootOffline: map.offline,
  }
}

export const healthHandlers = [
  http.get(api('/health/running'), () => HttpResponse.json(idleWork)),
  http.post(api('/health/running/jobs/:id/stop'), () => new HttpResponse(null, { status: 204 })),
  http.post(api('/health/running/bulk/:id/stop'), () => new HttpResponse(null, { status: 204 })),
  http.get(api('/health/scheduled'), () => HttpResponse.json(scheduledJobs)),
  http.post(api('/health/scheduled/:group/:name/run'), () => new HttpResponse(null, { status: 204 })),
  http.get(api('/health'), () => HttpResponse.json(overview())),
  http.get(api('/health/areas'), () => HttpResponse.json(areasFrom(passingChecks))),
  http.get(api('/health/fixed'), () => HttpResponse.json(fixedLately)),
  http.get(api('/health/files'), ({ request }) => {
    const params = new URL(request.url).searchParams
    const search = (params.get('search') ?? '').toLowerCase()
    const state = params.get('state')
    const kind = params.get('kind')
    if (kind === 'duplicate') return HttpResponse.json(duplicateFilesPage)
    if (kind === 'missing') return HttpResponse.json(missingFilesPage)
    if (kind === 'unlinked') return HttpResponse.json(unlinkedFilesPage(params.get('case')))
    const items = healthFiles.filter(
      (f) =>
        f.relativePath.toLowerCase().includes(search) &&
        (!kind || f.findings.some((x) => x.kind === kind)) &&
        (!state || f.findings.length === 0 || f.findings.some((x) => x.state === state)),
    )
    return HttpResponse.json({ items, total: items.length })
  }),
  http.get(api('/health/files/series'), ({ request }) => {
    const params = new URL(request.url).searchParams
    const search = (params.get('search') ?? '').toLowerCase()
    const kind = params.get('kind')
    const maps = seriesMaps.filter((m) => m.title.toLowerCase().includes(search) && (!kind || m.files.some((f) => f.kinds.includes(kind))))
    const loose = !search && (!kind || kind === 'unlinked') ? looseFiles : null
    return HttpResponse.json(
      seriesFilesPage(maps, {
        loose,
        kinds: [
          { kind: 'missing', count: 14 },
          { kind: 'unlinked', count: 57 },
        ],
      }),
    )
  }),
  http.get(api('/health/files/series/:id'), ({ params }) => HttpResponse.json(seriesMaps.find((m) => m.id === Number(params.id)) ?? seriesMaps[0])),
  http.post(api('/health/files/series/:id/repairs'), ({ params }) =>
    HttpResponse.json({
      requested: seriesMaps.find((m) => m.id === Number(params.id))?.files.filter((f) => f.group === 'missing' || f.group === 'damaged').length ?? 0,
      verifying: 0,
      failures: [],
    }),
  ),
  http.get(api('/health/files/:id/operation'), ({ params }) => {
    const id = Number(params.id)
    const series =
      seriesMaps.find((m) => m.files.some((f) => f.id === id)) ??
      seriesMaps.find((m) => healthFiles.find((f) => f.id === id)?.relativePath.startsWith(`${m.title}/`))
    return HttpResponse.json({
      operation: null,
      series: series && { id: series.id, title: series.title, coverUrl: series.coverUrl },
    } satisfies FileOperation)
  }),
  http.get(api('/health/files/:id'), ({ params }) =>
    HttpResponse.json(fileDetails[Number(params.id)] ?? mappedDetail(Number(params.id)) ?? fileDetails[1]),
  ),
  http.get(api('/health/files/:id/pages/:n'), ({ params }) => pageRedirect(`file-${params.id}`, String(params.n))),
  http.get(api('/health/operations'), () => HttpResponse.json(groupOperations(operations))),
  http.get(api('/health/operations/group'), ({ request }) => {
    const url = new URL(request.url)
    return HttpResponse.json(groupRows(operations, url.searchParams.get('key') ?? '', Number(url.searchParams.get('take') ?? 30)))
  }),
  http.get(api('/health/operations/:id'), ({ params }) =>
    HttpResponse.json(operationDetails[Number(params.id)] ?? operationDetails[1]),
  ),
  http.get(api('/health/operations/:id/candidates/:chapterId/pages/:n'), ({ params }) =>
    pageRedirect(`candidate-${params.chapterId}`, String(params.n)),
  ),
  http.get(api('/health/history'), () => HttpResponse.json({ items: historyEntries, total: historyEntries.length })),
  http.get(api('/health/options'), () => HttpResponse.json(healthOptions)),
  http.put(api('/health/options'), () => HttpResponse.json(operations[0])),
  http.get(api('/health/sources/:source'), () => HttpResponse.json(sourceFailures)),
  http.post(api('/health/sources/:source/refresh'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/refresh'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/scans'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/scans/:id/cancel'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/checks/hide'), () => HttpResponse.json({ updated: 1 })),
  http.post(api('/health/findings/review'), () => HttpResponse.json(operations[0])),
  http.put(api('/health/findings/:id'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/repairs'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/deletions/preview'), () => HttpResponse.json(operations[1])),
  http.post(api('/health/deletions'), () => HttpResponse.json(operations[3])),
  http.post(api('/health/moves'), () => HttpResponse.json({ relinked: 1 })),
  http.post(api('/health/moves/bulk'), async ({ request }) => {
    const body = (await request.json()) as { items: unknown[] }
    return HttpResponse.json({ relinked: body.items.length, failures: [] })
  }),
  http.post(api('/health/repairs/auto'), () => HttpResponse.json({ state: 'requested', operation: operations[0] })),
  http.post(api('/health/repairs/bulk'), async ({ request }) => {
    const body = (await request.json()) as { files: unknown[] }
    return HttpResponse.json({ requested: body.files.length, verifying: 0, failures: [] })
  }),
  http.post(api('/health/records/refresh'), async ({ request }) => {
    const body = (await request.json()) as { fileIds: unknown[] }
    return HttpResponse.json({ updated: body.fileIds.length })
  }),
  http.post(api('/health/imports'), async ({ request }) => {
    const body = (await request.json()) as { fileIds: unknown[] }
    return HttpResponse.json({ files: body.fileIds.length, series: 1, linked: body.fileIds.length, unrecognized: 0, orphans: 0 })
  }),
  http.post(api('/health/deletions/bulk'), async ({ request }) => {
    const body = (await request.json()) as { files: { fileId: number }[] }
    return HttpResponse.json({
      deleted: Math.max(0, body.files.length - 1),
      failures: [{ id: body.files[0]?.fileId ?? 1, relativePath: healthFiles[0].relativePath, message: 'The file is open in another process' }],
    })
  }),
  http.post(api('/health/operations/:id/apply'), () => HttpResponse.json(operations[0])),
  http.post(api('/health/operations/:id/cancel'), () => HttpResponse.json(operations[0])),
  http.get(api('/system/image-cache'), () => HttpResponse.json(imageCache)),
  http.post(api('/system/image-cache/rebuild'), () => HttpResponse.json({ started: true })),
]
