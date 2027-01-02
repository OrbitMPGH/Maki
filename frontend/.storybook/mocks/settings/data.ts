import type { GlobalScanlationGroups } from '../../../src/api/scanlationGroups'
import type { TorrentLifecycleSettings } from '../../../src/api/torrentLifecycle'
import type { TorrentProposalDto } from '../../../src/api/upgrades'
import type {
  BackupInfo,
  BackupRetentionSettings,
  ConnectionTestStatus,
  DiscoverSettings,
  DownloadClientKindInfo,
  DownloadClientSettings,
  DownloadSettings,
  DumpProgress,
  ImageCacheInfo,
  IndexerEntry,
  IndexerOptions,
  IndexerSettings,
  KavitaLibrary,
  LibrarySettings,
  MonitoringSettings,
  NameParsingSettings,
  NamingToken,
  OpdsSettings,
  ProgressSettings,
  ProgressSummary,
  ReadFileCleanupSettings,
  RecommendationIndexStatus,
  ScrobbleSettings,
  ScrobbleStatus,
  SourceInfo,
  SourceLanguageSettings,
  SourcePrioritySettings,
} from '../../../src/api/hooks'
import type {
  ApiKey,
  MintProof,
  AuthEvent,
  OidcSettings,
  SecuritySettings,
  UserSummary,
} from '../../../src/api/auth'
import type {
  ImportListsStatusDto,
  NotificationDto,
  NotificationProviderDescriptor,
  RootFolder,
  TagDto,
  UpdateSettingsDto,
  UpdateStatusDto,
  HostInfoDto,
} from '../../../src/api/types'
import type { InboxPrefs } from '../../../src/api/inbox'
import type { ReaderSettings } from '../../../src/api/reader'
import type { ReadingProfile } from '../../../src/api/readingProfiles'
import type { RecycleBin } from '../../../src/api/recycleBin'
import type { AutoTagCondition, AutoTagRule } from '../../../src/api/autoTagRules'
import type { RootFolderRule } from '../../../src/api/rootFolderRules'
import type { PageConversionStatus } from '../../../src/api/pageConversion'
import type {
  UpscaleCatalogEntry,
  UpscaleEngineState,
  UpscaleGpuRuntime,
  UpscaleMeasure,
  UpscaleMeasureStep,
  UpscaleModelEngine,
  UpscaleSetup,
  UpscalingState,
} from '../../../src/api/upscaling'
import type { SuwayomiConnection } from '../../../src/api/suwayomi'
import type {
  CustomRepository, CustomSourceEntry, CustomSourceTestReport, CustomSourceUpdatePreview, ProbeSearchResult, ProbeSiteResult,
} from '../../../src/api/customSources'
import type {
  FormatScoreDto,
  ProfileTierDto,
  QualityFormatDto,
  UpgradePreviewDto,
  UpgradeProfileDto,
  UpgradeProfileInput,
  UpgradeSettings,
} from '../../../src/api/upgrades'
import type { ReaderPrefs } from '../../../src/pages/reader/prefs'
import { adminMe, daysAgo, hoursAgo, minutesAgo, readerMe, daysAhead } from '../api'
import { catalogue } from '../shared'

const GB = 1024 ** 3
const MB = 1024 ** 2

export const readerPrefs: ReaderPrefs = {
  mode: 'paged',
  direction: 'rtl',
  fit: 'height',
  pageGap: 0,
  preload: 3,
  tapZones: true,
  showPageNumber: true,
  autoNextChapter: true,
  chapterBanner: true,
  background: '#0a0a0b',
  scale: 100,
  dim: 0,
  filter: 'none',
  keepAwake: true,
  splitWide: 'off',
  cropBorders: false,
  autoWebtoon: true,
  enhance: 'off',
  enhanceMethod: 'a4k-m',
  enhanceFallback: 'a4k-m',
  enhanceSkipTiers: ['volume'],
  enhanceProgress: 'line',
  notesBeside: true,
  enhanceWholeChapter: false,
  autoSkipRecap: false,
  progressRail: false,
  adaptiveScroll: true,
  tapLayout: 'sides',
  tapWidth: 33,
  tapInvert: false,
  hideCredits: false,
  maxWidth: 0,
}

export const readerSettings: ReaderSettings = {
  defaults: readerPrefs,
  pushToKavita: true,
  kavitaUserId: adminMe.id,
  pullFromKavita: true,
  kavitaLive: 'Connected',
}

export const readingProfiles: ReadingProfile[] = [
  { id: 1, name: 'Manga, right to left', prefs: readerPrefs, seriesTypes: ['manga'] },
  {
    id: 2,
    name: 'Webtoon scroll',
    prefs: { ...readerPrefs, mode: 'vertical', direction: 'ltr', fit: 'width', pageGap: 8, tapZones: false },
    seriesTypes: ['manhwa', 'manhua'],
  },
  {
    id: 3,
    name: 'Night reading',
    prefs: { ...readerPrefs, background: '#000000', dim: 25, filter: 'sepia' },
    seriesTypes: [],
  },
]

export const rootFolders: RootFolder[] = [
  { id: 1, path: '/library/manga', freeSpace: 842 * GB, totalSpace: 3_726 * GB, accessible: true },
  { id: 2, path: '/library/webtoons', freeSpace: 118 * GB, totalSpace: 931 * GB, accessible: true },
  { id: 3, path: 'Z:\\old-archive', freeSpace: null, totalSpace: null, accessible: false },
]

export const tags = [
  { id: 1, label: 'Favourites', color: 'grape', seriesCount: 7 },
  { id: 2, label: 'Weekend read', color: 'teal', seriesCount: 4 },
  { id: 3, label: 'Re-read', color: 'orange', seriesCount: 2 },
] satisfies TagDto[]

const weekendRead = [
  { field: 'type', value: 'manhwa' },
  { field: 'addedVia', value: 'importList' },
] satisfies AutoTagCondition[]

export const autoTagRules = [
  { id: 1, tagId: 2, enabled: true, conditions: weekendRead, groups: [weekendRead] },
  {
    id: 2,
    tagId: 3,
    enabled: false,
    conditions: [{ field: 'contentRating', value: 'suggestive' }],
    groups: [[{ field: 'contentRating', value: 'suggestive' }], [{ field: 'genre', value: 'Romance' }]],
  },
] satisfies AutoTagRule[]

export const rootFolderRules = [
  {
    id: 1,
    rootFolderId: 2,
    position: 0,
    enabled: true,
    groups: [[{ field: 'type', value: 'manhwa' }], [{ field: 'type', value: 'manhua' }]],
  },
  {
    id: 2,
    rootFolderId: 3,
    position: 1,
    enabled: false,
    groups: [[{ field: 'contentRating', value: 'pornographic' }]],
  },
] satisfies RootFolderRule[]

const sourceBase = {
  needsFlareSolverr: false,
  supportsLanguageFilter: false,
  enabled: true,
  provider: null,
  suwayomi: null,
} satisfies Partial<SourceInfo>

export const sources: SourceInfo[] = [
  {
    ...sourceBase,
    name: 'mangadex',
    seriesCount: 41,
    displayName: 'MangaDex',
    baseUrl: 'https://mangadex.example',
    supportsLanguageFilter: true,
    scanlationGroups: true,
    supportedLanguages: ['en', 'es', 'pt-br', 'fr', 'ja'],
    kind: 'aggregator',
    content: ['manga', 'manhwa', 'manhua'],
    rating: 'mature',
    defaultEnabled: true,
    defaultRank: 1,
    quality: { rating: 'good', bitsPerPixel: 1.42, basis: 'library', samples: 318, series: 41 },
  },
  {
    ...sourceBase,
    name: 'comick',
    seriesCount: 22,
    displayName: 'Comick',
    baseUrl: 'https://comick.example',
    supportsLanguageFilter: true,
    supportedLanguages: ['en', 'es', 'fr'],
    kind: 'aggregator',
    content: ['manga', 'manhwa', 'manhua', 'webtoon'],
    rating: 'mature',
    defaultEnabled: true,
    defaultRank: 2,
    quality: { rating: 'fair', bitsPerPixel: 0.96, basis: 'library', samples: 120, series: 22 },
  },
  {
    ...sourceBase,
    name: 'asurascans',
    seriesCount: 4,
    displayName: 'Asura Scans',
    baseUrl: 'https://asura.example',
    needsFlareSolverr: true,
    supportedLanguages: ['en'],
    kind: 'scanlator',
    content: ['manhwa', 'webtoon'],
    rating: 'general',
    defaultEnabled: true,
    defaultRank: 3,
    quality: { rating: 'high', bitsPerPixel: 2.1, basis: 'baseline', samples: 0, series: 0 },
  },
  {
    ...sourceBase,
    name: 'weebcentral',
    seriesCount: 0,
    displayName: 'Weeb Central',
    baseUrl: 'https://weebcentral.example',
    enabled: false,
    supportedLanguages: ['en'],
    kind: 'aggregator',
    content: ['manga'],
    rating: 'general',
    defaultEnabled: false,
    defaultRank: 4,
  },
  {
    ...sourceBase,
    name: 'mangaplus',
    seriesCount: 9,
    displayName: 'Shonen Plaza',
    baseUrl: 'https://plaza.example',
    supportedLanguages: ['en', 'es', 'pt-br', 'fr', 'de'],
    kind: 'official',
    content: ['manga'],
    rating: 'general',
    defaultEnabled: true,
    defaultRank: 0,
    quality: { rating: 'high', bitsPerPixel: 2.6, basis: 'library', samples: 64, series: 9 },
  },
  {
    ...sourceBase,
    name: 'suwayomi-1001',
    seriesCount: 6,
    displayName: 'Lantern Reader (EN)',
    baseUrl: 'http://suwayomi:4567',
    provider: 'suwayomi',
    supportedLanguages: ['en'],
    kind: 'aggregator',
    content: ['manga'],
    rating: 'general',
    suwayomi: {
      sourceId: '1001',
      siteName: 'Lantern Reader',
      lang: 'en',
      mixedLanguage: false,
      chapterLanguage: null,
      needsSetup: false,
      missing: false,
    },
  },
  {
    ...sourceBase,
    name: 'suwayomi-1002',
    displayName: 'Lantern Reader (ES)',
    baseUrl: 'http://suwayomi:4567',
    provider: 'suwayomi',
    enabled: false,
    supportedLanguages: ['es'],
    kind: 'aggregator',
    content: ['manga'],
    rating: 'general',
    suwayomi: {
      sourceId: '1002',
      siteName: 'Lantern Reader',
      lang: 'es',
      mixedLanguage: false,
      chapterLanguage: null,
      needsSetup: false,
      missing: false,
    },
  },
  {
    ...sourceBase,
    name: 'suwayomi-2001',
    displayName: 'Multi Archive',
    baseUrl: 'http://suwayomi:4567',
    provider: 'suwayomi',
    enabled: false,
    supportedLanguages: [],
    kind: 'scanlator',
    content: ['manga', 'manhwa'],
    rating: 'general',
    suwayomi: {
      sourceId: '2001',
      siteName: 'Multi Archive',
      lang: 'all',
      mixedLanguage: true,
      chapterLanguage: null,
      needsSetup: true,
      missing: false,
    },
  },
]

/** A custom source an admin defined, and one whose stored definition this build can't read. */
export const customSourceInfos: SourceInfo[] = [
  {
    ...sourceBase,
    name: 'custom-quietpen',
    displayName: 'Quiet Pen',
    baseUrl: 'https://quietpen.example',
    provider: 'custom',
    supportedLanguages: ['en'],
    kind: 'scanlator',
    content: ['manga'],
    rating: 'general',
    defaultEnabled: true,
    custom: {
      id: 'quietpen', hasSearch: false, invalid: false, problem: null,
      origin: { repository: 'https://sources.example/index.json', repositoryName: 'Quiet sources', version: 1, updateAvailable: true, latestVersion: 2 },
      detached: false,
      canRevert: false,
    },
  },
  {
    ...sourceBase,
    name: 'custom-later',
    displayName: 'Later Site',
    baseUrl: 'https://later.example',
    provider: 'custom',
    supportedLanguages: ['en'],
    kind: 'scanlator',
    defaultEnabled: true,
    custom: { id: 'later', hasSearch: false, invalid: true, problem: 'error.customSource.schemaUnsupported' },
  },
]

const quietPenDefinition = {
  schema: 1,
  id: 'quietpen',
  name: 'Quiet Pen',
  baseUrl: 'https://quietpen.example',
  series: { url: '/series/{seriesId}/' },
  chapters: { item: { css: 'ul.chapters a[href]' }, id: { attr: 'href', regex: '^/([^/]+)/$' }, url: '/{chapterId}/' },
  pages: { list: { css: 'div.reader img' } },
  sample: { seriesUrl: 'https://quietpen.example/series/blue/', chapterUrl: 'https://quietpen.example/blue-chapter-2/' },
}

export const customSourcesList: CustomSourceEntry[] = [
  { id: 'quietpen', sourceName: 'custom-quietpen', name: 'Quiet Pen', valid: true, problem: null, linkedSeries: 1, definition: quietPenDefinition },
  { id: 'later', sourceName: 'custom-later', name: 'Later Site', valid: false, problem: 'schema 9', linkedSeries: 0, definition: { schema: 9, id: 'later', name: 'Later Site' } },
]

/** What reading quietpen.example's sample pages in the wizard's first step answers with. */
export const customSourceProbe: ProbeSiteResult = {
  draft: { ...quietPenDefinition, sample: { ...quietPenDefinition.sample, query: 'Blue Hour' } },
  viaFlareSolverr: false,
  title: 'Blue Hour',
  seriesId: 'blue',
  engine: null,
  chapters: [
    {
      chapters: quietPenDefinition.chapters,
      count: 2,
      numbered: 2,
      fromSample: true,
      rows: [
        { id: 'blue-chapter-2', text: 'Ch. 2', number: 2, date: '2026-09-27T00:00:00Z', link: 'https://quietpen.example/blue-chapter-2/' },
        { id: 'blue-chapter-1', text: 'Ch. 1', number: 1, date: '2026-08-28T00:00:00Z', link: 'https://quietpen.example/blue-chapter-1/' },
      ],
    },
  ],
  pages: {
    pages: quietPenDefinition.pages,
    count: 40,
    preview: ['https://quietpen.example/img/p/1.webp', 'https://quietpen.example/img/p/40.webp'],
    image: { ok: true, format: 'webp', bytes: 289582, error: null },
  },
  chapterError: null,
  hostTaken: null,
}

export const customSourceSearchProbe: ProbeSearchResult = {
  search: { url: '/search/?q={query}', item: { css: 'a.card[href]' }, id: { attr: 'href', regex: '^/series/([^/]+)/?$' } },
  catalogue: null,
  results: 1,
  titles: ['Blue Hour'],
  tried: [{ url: 'https://quietpen.example/search/?q=Blue%20Hour', found: true, error: null }],
}

/** One repository with a definition in every state the panel draws. */
export const customRepositories: CustomRepository[] = [
  {
    url: 'https://sources.example/index.json',
    name: 'Quiet sources',
    autoUpdate: false,
    secure: true,
    lastCheckedUtc: '2026-10-27T08:00:00Z',
    lastError: null,
    definitions: [
      { id: 'quietpen', name: 'Quiet Pen', language: 'en', version: 2, state: 'updateAvailable', installedVersion: 1 },
      { id: 'lantern', name: 'Lantern Scans', language: 'es', version: 4, state: 'available', installedVersion: null },
      { id: 'marsh', name: 'Marsh Reader', language: 'en', version: 3, state: 'detached', installedVersion: 2 },
      { id: 'future', name: 'Future Site', language: 'fr', version: 1, state: 'needsNewerMaki', installedVersion: null },
    ],
  },
]

export const customSourceUpdatePreview: CustomSourceUpdatePreview = {
  id: 'quietpen',
  fromVersion: 1,
  toVersion: 2,
  current: { name: 'Quiet Pen' },
  next: { name: 'Quiet Pen Scans' },
  changedFields: ['name'],
}

export const customSourceTestReport: CustomSourceTestReport = {
  passed: true,
  steps: [
    { name: 'search', status: 'skipped', error: null, detail: null },
    { name: 'series', status: 'ok', error: null, detail: { title: 'Blue Hour' } },
    { name: 'chapters', status: 'ok', error: null, detail: { count: 2 } },
    { name: 'pages', status: 'ok', error: null, detail: { count: 40 } },
    { name: 'image', status: 'ok', error: null, detail: { bytes: 289582, format: 'webp' } },
  ],
}

export const sourcePriority: SourcePrioritySettings = {
  order: ['mangadex', 'comick', 'asurascans', 'mangaplus', 'weebcentral', 'suwayomi-1001', 'suwayomi-1002', 'suwayomi-2001'],
  disabled: ['weebcentral', 'suwayomi-1002', 'suwayomi-2001'],
}

export const sourceLanguages: SourceLanguageSettings = {
  order: ['en', 'es', 'pt-br', 'fr', 'ja', 'de'],
  disabled: ['fr', 'de'],
  available: ['en', 'es', 'pt-br', 'fr', 'ja', 'de'],
}

export const suwayomiConnection: SuwayomiConnection = {
  url: 'http://suwayomi:4567',
  authMode: 'basic',
  username: 'maki',
  passwordSet: true,
}

export const downloadSettings: DownloadSettings = {
  concurrentChapters: 2,
  retryEnabled: true,
  retryMaxAttempts: 5,
  smartDownloadChaptersLeft: 5,
  smartDownloadChapters: 10,
  itemTimeoutMinutes: 120,
  useHardlinks: true,
  bulkHoldThreshold: 5,
  strayChapterLimit: 20,
  sourceOrder: 'manual',
  scoutOnMatch: false,
  adaptiveRefresh: true,
  removeCompleted: 'never',
  removeData: true,
  volumeFirst: false,
  sourceDiscovery: true,
  volumeSubstitution: false,
}

export const readFileCleanup: ReadFileCleanupSettings = { enabled: false, days: 7, keepLast: true }

export const downloadClientKinds: DownloadClientKindInfo[] = [
  { kind: 'qbittorrent', name: 'qBittorrent', usesUsername: true, defaultUrl: 'http://localhost:8080' },
  { kind: 'transmission', name: 'Transmission', usesUsername: true, defaultUrl: 'http://localhost:9091/transmission' },
  { kind: 'deluge', name: 'Deluge', usesUsername: false, defaultUrl: 'http://localhost:8112' },
]

export const downloadClient: DownloadClientSettings = {
  kind: 'qbittorrent',
  url: 'http://192.168.1.20:8080',
  username: 'maki',
  password: 'hunter2-example',
  label: 'maki',
  pathMapFrom: '/downloads',
  pathMapTo: 'Z:\\downloads',
}

export const indexerProwlarr: IndexerSettings = {
  backend: 'prowlarr',
  url: 'http://192.168.1.20:9696',
  apiKey: 'prowlarr-example-key',
}

export const indexerJackett: IndexerSettings = { backend: 'jackett', url: null, apiKey: null }

export const indexerOptions: IndexerOptions = { indexerIds: 'nyaa,fakebay', categories: '3030' }

export const indexerList: IndexerEntry[] = [
  { id: 'nyaa', name: 'Nyaa Mirror', enabled: true, protocol: 'torrent', categories: [{ id: 3030, name: 'Books/Comics' }, { id: 3010, name: 'Books/Ebook' }] },
  { id: 'fakebay', name: 'Fakebay', enabled: true, protocol: 'torrent', categories: [{ id: 3030, name: 'Books/Comics' }] },
  { id: 'tokyoarchive', name: 'Tokyo Archive', enabled: false, protocol: 'torrent', categories: [{ id: 3030, name: 'Books/Comics' }] },
]

export const flaresolverr = { url: 'http://192.168.1.10:8191' }
export const madokami = { username: 'reader', password: 'hunter2' }

export const sourceProxy = { url: 'http://192.168.1.20:3128', sources: ['weebcentral'] }

/** The download client was never tested; everything else has a result. */
export const connectionTests: ConnectionTestStatus[] = [
  { key: 'flaresolverr', ok: false, message: 'FlareSolverr did not answer. Check the URL and that it is running.', testedAt: hoursAgo(5) },
  { key: 'indexer:prowlarr', ok: true, message: null, testedAt: daysAgo(2) },
  { key: 'kavita', ok: true, message: null, testedAt: minutesAgo(12) },
  { key: 'suwayomi', ok: true, message: null, testedAt: hoursAgo(1) },
]

export const kavitaConnection = {
  url: 'http://192.168.1.20:5000',
  apiKey: 'kavita-example-key',
  pathMapFrom: '/library',
  pathMapTo: '/manga',
  userId: adminMe.id as number | null,
}

export const kavitaLibraries: KavitaLibrary[] = [
  { id: 1, name: 'Manga' },
  { id: 2, name: 'Webtoons' },
  { id: 3, name: 'Light novels' },
]

export const upgradeSettings: UpgradeSettings = {
  enabled: true,
  defaultProfileId: 1,
  scanHour: 4,
  maxPerDay: 25,
  maxProbesPerRun: 50,
  quietPeriodDays: 7,
  trashRetentionDays: 14,
  scanIncognito: false,
  volumeSearch: true,
  torrentAutoGrabMaxBytes: 500 * MB,
  volumeMissingTolerance: 3,
  volumeSearchesPerRun: 10,
  proposalExpiryDays: 30,
  autoApprove: false,
  autoApproveMaxBytes: 12884901888,
  missingSearch: true,
  torrentMinSeeders: 1,
  unreadOnly: false,
}

export const qualityFormats: QualityFormatDto[] = [
  {
    id: 1,
    name: 'Official digital',
    conditions: [
      { type: 'sourceKindIs', value: 'official', required: true, negate: false },
      { type: 'minWidth', value: '1200', required: false, negate: false },
    ],
    version: 1,
    profileCount: 2,
  },
  {
    id: 2,
    name: 'Lossless scans',
    conditions: [
      { type: 'imageFormatIs', value: 'png', required: true, negate: false },
      { type: 'groupMatches', value: '^(Lumen|Hoshi)', required: false, negate: false },
    ],
    version: 3,
    profileCount: 1,
  },
  { id: 3, name: 'Tiny files', conditions: [{ type: 'minBytesPerPage', value: '80000', required: true, negate: true }], version: 1, profileCount: 0 },
]

const formatScores: FormatScoreDto[] = [
  { formatId: 1, score: 40 },
  { formatId: 2, score: 25 },
]

export const upgradeProfiles: UpgradeProfileDto[] = [
  {
    id: 1,
    name: 'Balanced',
    description: 'Prefers official releases but accepts good scanlations.',
    tiers: [
      { tier: 'volume', allowed: true, grouped: false },
      { tier: 'official', allowed: true, grouped: false },
      { tier: 'scanlator', allowed: true, grouped: true },
      { tier: 'aggregator', allowed: true, grouped: false },
      { tier: 'unknown', allowed: false, grouped: false },
    ],
    cutoff: 'official',
    upgradesEnabled: true,
    minScoreDelta: 10,
    maxTierScoreDrop: 30,
    upgradeUntilScore: 0,
    formatScores,
    resolutionWeight: 20,
    compressionWeight: 10,
    pageTolerancePercent: 5,
    allowReplacingUnknown: true,
    version: 2,
    seriesCount: 9,
  },
  {
    id: 2,
    name: 'Storage saver',
    description: null,
    tiers: [
      { tier: 'aggregator', allowed: true, grouped: false },
      { tier: 'scanlator', allowed: true, grouped: false },
      { tier: 'official', allowed: false, grouped: false },
      { tier: 'volume', allowed: false, grouped: false },
      { tier: 'unknown', allowed: true, grouped: false },
    ],
    cutoff: 'aggregator',
    upgradesEnabled: false,
    minScoreDelta: 0,
    maxTierScoreDrop: null,
    upgradeUntilScore: 0,
    formatScores: [],
    resolutionWeight: 0,
    compressionWeight: 0,
    pageTolerancePercent: 10,
    allowReplacingUnknown: false,
    version: 1,
    seriesCount: 0,
  },
]

const previewFiles = { volume: 118, official: 1204, scanlator: 861, aggregator: 790, unknown: 112 }

/** Counts by kind alone: what is over the line of the profile that was asked about is good enough. */
export function upgradePreviewOf(profile: UpgradeProfileInput, id: string | null): UpgradePreviewDto {
  let line = profile.tiers.findIndex((row) => row.tier === profile.cutoff)
  while (profile.tiers[line + 1]?.grouped) line++
  const good = profile.tiers.slice(0, line + 1)
  const target = good.filter((row) => row.allowed).at(-1)!.tier
  const short = profile.tiers.slice(line + 1).filter((row) => row.tier !== 'unknown' || profile.allowReplacingUnknown)
  const sum = (rows: ProfileTierDto[]) => rows.reduce((total, row) => total + previewFiles[row.tier], 0)
  const all = sum(profile.tiers)
  return {
    seriesCount: upgradeProfiles.find((p) => String(p.id) === id)?.seriesCount ?? 0,
    tiers: profile.tiers.map(({ tier }) => ({ tier, files: previewFiles[tier] })),
    goodEnough: sum(good),
    toGo: sum(short),
    keptUnknown: all - sum(good) - sum(short),
    trusted: 0,
    unmeasured: 0,
    examples: short.map(({ tier }, i) => ({
      seriesId: i + 1,
      seriesTitle: ['The Lantern Road', 'Paper Moons', 'A Quiet Harbour', 'Nine Lives', 'Saltwater'][i],
      coverUrl: null,
      chapterNumber: 4 + i * 9,
      chapterTitle: null,
      tier,
      target,
      score: 0,
    })),
  }
}

export const libraryDefaults: LibrarySettings = {
  writeComicInfo: true,
  folderNamingMode: 'rename',
  incognitoByRating: { safe: 'Off', suggestive: 'Off', erotica: 'ScrobbleOnly', pornographic: 'Full' },
  writeCoverToFolder: false,
  seriesFolderFormat: '{Series TitleYear}',
  chapterFormat: '{Series Title} - c{Chapter:000}',
  chapterTitleFormat: '',
  renameImportedFiles: true,
  newSeriesMonitorMode: 'Smart',
}

export const monitoring: MonitoringSettings = { unmonitorSpecials: false, defaultMode: 'Smart', skipChapterZero: false }
export const discoverSettings: DiscoverSettings = { maxContentRating: 'suggestive' }

export const nameParsing: NameParsingSettings = {
  languages: ['fr'],
  available: [
    { code: 'fr', volumeWords: ['Tome', 'T'], chapterWords: ['Chapitre', 'Ch'] },
    { code: 'es', volumeWords: ['Tomo'], chapterWords: ['Capitulo', 'Cap'] },
    { code: 'de', volumeWords: ['Band'], chapterWords: ['Kapitel', 'Kap'] },
  ],
}

export const namingTokens: NamingToken[] = [
  { token: '{Series Title}', category: 'Series', description: 'The series title.', example: 'Lanterns Over Kasumi', allowInDisplay: true, displayExample: 'Lanterns Over Kasumi' },
  { token: '{Series TitleYear}', category: 'Series', description: 'The series title followed by its start year.', example: 'Lanterns Over Kasumi (2021)', allowInDisplay: true, displayExample: 'Lanterns Over Kasumi (2021)' },
  { token: '{Series Author}', category: 'Series', description: 'The first listed author.', example: 'Aoi Mizuhara', allowInDisplay: true, displayExample: 'Aoi Mizuhara' },
  { token: '{Chapter}', category: 'Chapter', description: 'The chapter number. Add a format such as :000 to pad it.', example: '12', allowInDisplay: true, displayExample: '12' },
  { token: '{Volume}', category: 'Chapter', description: 'The volume number when known.', example: '3', allowInDisplay: true, displayExample: '3' },
  { token: '{Chapter Title}', category: 'Chapter', description: 'The chapter title when the source has one.', example: 'The Valley Forgets', allowInDisplay: true, displayExample: 'The Valley Forgets' },
  { token: '{Source}', category: 'Release', description: 'The source the chapter came from.', example: 'MangaDex', allowInDisplay: false, displayExample: null },
]

export const dumpProgressIdle: DumpProgress = {
  running: false,
  phase: 'idle',
  downloadedBytes: 0,
  totalBytes: null,
  indexProgress: null,
  bytesPerSecond: null,
  estimatedSecondsRemaining: null,
  startedAt: null,
  finishedAt: hoursAgo(9),
  lastInstalled: true,
  lastError: null,
}

export const dumpProgressDownloading: DumpProgress = {
  running: true,
  phase: 'downloading',
  downloadedBytes: 1_100 * MB,
  totalBytes: 1_800 * MB,
  indexProgress: null,
  bytesPerSecond: 14 * MB,
  estimatedSecondsRemaining: 50,
  startedAt: minutesAgo(2),
  finishedAt: null,
  lastInstalled: false,
  lastError: null,
}

export const recommendationIndex: RecommendationIndexStatus = {
  modelPresent: true,
  dumpPresent: true,
  vectorCount: 168_204,
  recommendableTotal: 171_930,
  running: false,
  phase: 'idle',
  embedded: 0,
  scanned: 0,
  startedAt: null,
  finishedAt: daysAgo(2),
  lastEmbedded: 168_204,
  lastError: null,
  estimatedSecondsRemaining: null,
  prebuiltEnabled: true,
  prebuiltInstalledAt: daysAgo(2),
  embeddingModel: 'base',
  useFullDump: false,
  modelSwitching: false,
  modelSwitchError: null,
}

const u = (id: number, userName: string, displayName: string | null, extra: Partial<UserSummary> = {}): UserSummary => ({
  ...readerMe,
  id,
  userName,
  displayName,
  oidcLinked: false,
  twoFactorEnabled: false,
  disabled: false,
  pendingSetup: false,
  createdAt: daysAgo(200 - id * 20),
  lastLoginAt: daysAgo(id),
  ...extra,
})

export const users: UserSummary[] = [
  { ...adminMe, disabled: false, pendingSetup: false, createdAt: daysAgo(400), lastLoginAt: hoursAgo(1), twoFactorEnabled: true },
  u(2, 'reader', 'Rin', { rootFolderIds: [1], allRootFolders: false }),
  u(3, 'noa', 'Noa', {
    permissions: 'AddSeries, DownloadChapters, UseTrackers, UseOpds',
    permissionNames: ['AddSeries', 'DownloadChapters', 'UseTrackers', 'UseOpds'],
    maxContentRating: 'erotica',
    allRootFolders: true,
    rootFolderIds: [],
    oidcLinked: true,
  }),
  u(4, 'guest', null, { disabled: true, lastLoginAt: null }),
  u(5, 'new-friend', 'Sora', { pendingSetup: true, lastLoginAt: null }),
]

export const authEvents: AuthEvent[] = [
  { timestamp: minutesAgo(12), type: 'LoginSucceeded', userId: 1, userName: 'maki', clientIp: '192.168.1.40', userAgent: 'Firefox/130', detail: null },
  { timestamp: hoursAgo(3), type: 'LoginFailed', userId: null, userName: 'admin', clientIp: '203.0.113.9', userAgent: 'curl/8.4', detail: 'Unknown user' },
  { timestamp: hoursAgo(5), type: 'LockedOut', userId: 3, userName: 'noa', clientIp: '198.51.100.22', userAgent: 'Chrome/128', detail: 'Too many attempts' },
  { timestamp: daysAgo(1), type: 'TwoFactorEnabled', userId: 1, userName: 'maki', clientIp: '192.168.1.40', userAgent: 'Firefox/130', detail: null },
]

export const securitySettings: SecuritySettings = {
  requireHttps: false,
  trustedProxies: '172.18.0.0/16',
  lockoutMaxAttempts: 5,
  lockoutMinutes: 15,
  sessionDays: 30,
}

export const oidcSettings: OidcSettings = {
  enabled: true,
  authority: 'https://sso.example.test/application/o/maki/',
  clientId: 'maki-client',
  clientSecret: '',
  scopes: 'openid profile email',
  displayName: 'Authentik',
  oidcOnly: false,
  autoProvision: true,
  usernameClaim: 'preferred_username',
  adminClaim: 'groups:maki-admins',
  permissionClaim: '',
  redirectPath: '/signin-oidc',
  breakGlassActive: false,
}

export const apiKeys: ApiKey[] = [
  { id: 1, name: 'Reading app', prefix: 'mk_a1b2', scope: 'Opds', createdAt: daysAgo(60), lastUsedAt: hoursAgo(2), revokedAt: null },
  { id: 2, name: 'Home automation', prefix: 'mk_c3d4', scope: 'Full', createdAt: daysAgo(20), lastUsedAt: null, revokedAt: null },
  { id: 3, name: 'Old laptop', prefix: 'mk_e5f6', scope: 'Full', createdAt: daysAgo(300), lastUsedAt: daysAgo(120), revokedAt: daysAgo(100) },
]

export const twoFactorOff = {
  enabled: false,
  hasAuthenticator: false,
  recoveryCodesLeft: 0,
  available: true,
  hasPassword: true,
  ssoDelegated: false,
}

export const twoFactorOn = { ...twoFactorOff, enabled: true, hasAuthenticator: true, recoveryCodesLeft: 8 }

export const mintByPassword: MintProof = { proof: 'Password', recentSignInSecondsLeft: 0, canSignInAgain: false }
export const mintSsoFresh: MintProof = { proof: 'RecentSignIn', recentSignInSecondsLeft: 420, canSignInAgain: true }
export const mintSsoStale: MintProof = { proof: 'RecentSignIn', recentSignInSecondsLeft: 0, canSignInAgain: true }

export const opdsOff: OpdsSettings = { enabled: false, trackProgress: true, hasToken: false, tokenPrefix: null, feedUrl: null, komga: false }
export const opdsOn: OpdsSettings = { enabled: true, trackProgress: true, hasToken: true, tokenPrefix: 'a91f3c', feedUrl: null, komga: false }

export const inboxPrefs: InboxPrefs = {
  types: {
    newChapterAvailable: true,
    smartDownloadQueued: true,
    chapterDownloaded: false,
    downloadFailed: true,
    achievementUnlocked: true,
    levelUp: true,
    requestSubmitted: true,
    requestApproved: true,
    requestRejected: true,
    requestEdited: true,
    healthIssue: true,
    updateAvailable: true,
    importFinished: true,
    backupFinished: false,
    sourceMatchFinished: true,
    importListFinished: true,
    followedCreatorRelease: true,
    chapterUpgraded: true,
    upgradeRestoreFailed: true,
    torrentProposalPending: true,
    volumeUpgraded: true,
    accountSecurity: true,
    seriesStatusChanged: true,
  },
  toasts: true,
  seriesDefault: 'All',
}

export const progressSettings: ProgressSettings = {
  enabled: true,
  showStreaks: true,
  showOnLeaderboard: true,
  timeZone: 'Europe/Stockholm',
}

export const progressSummary: ProgressSummary = {
  enabled: true,
  showStreaks: true,
  level: { level: 14, xp: 5230, intoLevel: 230, levelSpan: 600, nextLevelXp: 5600, progress: 0.38 },
  chaptersRead: 1284,
  readingSeconds: 612_000,
  seriesFinished: 23,
  daysRead: 141,
  currentStreak: 6,
  longestStreak: 31,
  earned: 12,
  total: 40,
  recent: [],
  goals: [
    { id: 1, period: 'Week', metric: 'Chapters', target: 40, progress: 27 },
    { id: 2, period: 'Month', metric: 'SeriesFinished', target: 2, progress: 2 },
  ],
}

export const scrobbleSettings: ScrobbleSettings = {
  aniListClientId: '48211',
  aniListClientSecret: null,
  malClientId: null,
  malClientSecret: null,
  mangaBakaToken: null,
  kitsuClientId: null,
  kitsuClientSecret: null,
  kitsuEmail: 'rin@example.test',
  kitsuPassword: null,
  mangaUpdatesUsername: null,
  mangaUpdatesPassword: null,
  kitsuPasswordSet: true,
  mangaUpdatesPasswordSet: false,
  mangaBakaTokenSet: false,
  aniListClientSecretSet: true,
  malClientSecretSet: false,
  intervalMinutes: 30,
  planToRead: false,
  libraryIds: '1',
  libraryNames: { 1: 'Manga' },
  isAdmin: true,
}

export const scrobbleStatus: ScrobbleStatus = {
  connections: [
    { service: 'kavita', label: 'Kavita', configured: false, connected: false, username: null, oAuth: false, syncReading: true, syncRatings: false, animeList: false, animeSignals: false },
    { service: 'anilist', label: 'AniList', configured: true, connected: true, username: 'rin_reads', oAuth: true, syncReading: true, syncRatings: true, animeList: true, animeSignals: false },
    { service: 'mal', label: 'MyAnimeList', configured: false, connected: false, username: null, oAuth: true, syncReading: false, syncRatings: false, animeList: true, animeSignals: false },
    { service: 'mangabaka', label: 'MangaBaka', configured: false, connected: false, username: null, oAuth: false, syncReading: false, syncRatings: false, animeList: false, animeSignals: false },
    { service: 'kitsu', label: 'Kitsu', configured: true, connected: true, username: 'rin@example.test', oAuth: false, syncReading: true, syncRatings: false, animeList: true, animeSignals: false },
    { service: 'mangaupdates', label: 'MangaUpdates', configured: false, connected: false, username: null, oAuth: false, syncReading: false, syncRatings: false, animeList: false, animeSignals: false },
  ],
  running: false,
  lastSyncAt: minutesAgo(18),
  nextSyncAt: daysAhead(0),
  intervalMinutes: 30,
  planToRead: false,
  recent: [],
  unmatched: [],
  log: [],
}

export const importListsSettings = { enabled: true, intervalMinutes: 60 }

export const importListsStatus: ImportListsStatusDto = {
  enabled: true,
  intervalMinutes: 60,
  trackers: [
    {
      service: 'anilist',
      label: 'AniList',
      connected: true,
      prefs: { enabled: true, statuses: ['Reading', 'PlanToRead'], rootFolderId: 1, monitored: true, monitorNewItems: 'Smart', maxPerRun: 25 },
      lastRun: { at: hoursAgo(2), added: 3, requested: 0, shortlisted: 2, skipped: 4, errors: 0, dumpUnavailable: false, shortlistFull: false },
    },
    {
      service: 'mal',
      label: 'MyAnimeList',
      connected: false,
      prefs: { enabled: false, statuses: ['Reading'], rootFolderId: null, monitored: true, monitorNewItems: 'All', maxPerRun: 25 },
      lastRun: null,
    },
  ],
  skipped: [
    { id: 1, service: 'anilist', remoteId: '5521', title: 'Cloudless Archipelago', reason: 'Unmatched', createdAt: hoursAgo(2) },
    { id: 2, service: 'anilist', remoteId: '5530', title: 'Weekend Alchemist', reason: 'Removed', createdAt: daysAgo(1) },
  ],
}

export const providers: NotificationProviderDescriptor[] = [
  { type: 'Discord', supportsPoster: true, fields: [{ key: 'webhookUrl', kind: 'Url', required: true, placeholder: 'https://discord.com/api/webhooks/...' }] },
  { type: 'Webhook', supportsPoster: false, fields: [{ key: 'url', kind: 'Url', required: true, placeholder: 'https://example.test/hook' }] },
  {
    type: 'Ntfy',
    supportsPoster: false,
    fields: [
      { key: 'serverUrl', kind: 'Url', required: true, placeholder: 'https://ntfy.example.test' },
      { key: 'topic', kind: 'Text', required: true, placeholder: null },
      { key: 'token', kind: 'Secret', required: false, placeholder: null },
      { key: 'priority', kind: 'Number', required: false, placeholder: null, min: 1, max: 5 },
    ],
  },
  {
    type: 'Telegram',
    supportsPoster: true,
    fields: [
      { key: 'botToken', kind: 'Secret', required: true, placeholder: null },
      { key: 'chatId', kind: 'Text', required: true, placeholder: null },
      { key: 'silent', kind: 'Boolean', required: false, placeholder: null },
    ],
  },
]

const allEvents = {
  chapterDownloaded: true,
  downloadFailed: true,
  newChapterAvailable: true,
  importCompleted: false,
  healthIssue: true,
  updateAvailable: false,
  seriesAdded: false,
  seriesRemoved: false,
  seriesArchived: false,
  requestSubmitted: false,
  requestResolved: false,
  manualMatchNeeded: true,
  seriesStatusChanged: false,
}

export const notificationConnections: NotificationDto[] = [
  {
    id: 1,
    name: 'Reading room Discord',
    type: 'Discord',
    enabled: true,
    config: { webhookUrl: 'https://discord.com/api/webhooks/000/example' },
    events: allEvents,
    tagIds: [],
    lastAttemptAt: minutesAgo(30),
    lastSuccessAt: minutesAgo(30),
    lastError: null,
    consecutiveFailures: 0,
  },
  {
    id: 2,
    name: 'Phone alerts',
    type: 'Ntfy',
    enabled: true,
    config: { serverUrl: 'https://ntfy.example.test', topic: 'maki-alerts', priority: '3' },
    events: { ...allEvents, chapterDownloaded: false, seriesAdded: true },
    tagIds: [1],
    lastAttemptAt: hoursAgo(1),
    lastSuccessAt: daysAgo(2),
    lastError: 'status:404',
    consecutiveFailures: 4,
  },
  {
    id: 3,
    name: 'Home Assistant',
    type: 'Webhook',
    enabled: true,
    config: { url: 'http://homeassistant.local/api/webhook/maki' },
    events: allEvents,
    tagIds: [],
    lastAttemptAt: null,
    lastSuccessAt: null,
    lastError: null,
    consecutiveFailures: 0,
  },
  {
    id: 4,
    name: 'Retired channel',
    type: 'Webhook',
    enabled: false,
    config: { url: 'https://example.test/hooks/old' },
    events: allEvents,
    tagIds: [],
    lastAttemptAt: daysAgo(90),
    lastSuccessAt: daysAgo(90),
    lastError: null,
    consecutiveFailures: 0,
  },
]

export const backups: BackupInfo[] = [
  { name: 'maki-2026-10-19-0300.zip', sizeBytes: 48 * MB, manifest: { appVersion: '0.32.0', createdUtc: hoursAgo(9), lastMigration: '20261012_AddUpgradeProfiles', kind: 'scheduled' } },
  { name: 'maki-2026-10-12-0300.zip', sizeBytes: 44 * MB, manifest: { appVersion: '0.31.2', createdUtc: daysAgo(7), lastMigration: '20260930_AddRecycleBin', kind: 'scheduled' } },
  { name: 'maki-pre-update-0.32.0.zip', sizeBytes: 43 * MB, manifest: { appVersion: '0.31.2', createdUtc: daysAgo(8), lastMigration: null, kind: 'manual' } },
]

export const backupSettings: BackupRetentionSettings = { retention: 7, scheduled: true }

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
    finishedAt: daysAgo(3),
    lastError: null,
  },
  usage: { coverFiles: 96, coverBytes: 212 * MB, thumbnailFiles: 4120, thumbnailBytes: 640 * MB, seriesTotal: 98, coversMissing: 2 },
}

export const updateStatusCurrent: UpdateStatusDto = {
  currentVersion: '0.32.0',
  isDevBuild: false,
  isDocker: true,
  updateAvailable: false,
  latestVersion: '0.32.0',
  releaseUrl: null,
  releaseNotes: null,
  checkedAt: hoursAgo(6),
  runtime: 'docker',
  updateReady: false,
}

export const updateStatusAvailable: UpdateStatusDto = {
  ...updateStatusCurrent,
  updateAvailable: true,
  latestVersion: '0.33.0',
  releaseUrl: 'https://example.test/releases/0.33.0',
  releaseNotes: "# Release v0.33.0\n\n## What's new\n\n- Offline reading keeps your place\n- **Faster** library imports (#42)\n  - Large archives use half the memory\n\n## Fixes\n\n- The reader no longer jumps on rotate",
}

export const updateSettings: UpdateSettingsDto = { checkForUpdates: true }

export const hostDocker: HostInfoDto = {
  runtime: 'docker',
  supervised: true,
  port: 8990,
  bindAddress: '*',
  configuredBindAddress: '*',
  networkAccess: true,
  configuredNetworkAccess: true,
}

/** The Windows tray build on a fresh install: this computer only. */
export const hostDesktop: HostInfoDto = {
  ...hostDocker,
  runtime: 'desktop',
  bindAddress: 'localhost',
  configuredBindAddress: 'localhost',
  networkAccess: false,
  configuredNetworkAccess: false,
}

export const pageConversionIdle: PageConversionStatus = {
  settings: { format: 'webp', stop: 'balanced', pngLossless: true },
  pass: {
    state: 'idle',
    hold: null,
    currentFile: null,
    totals: {
      startedAtUtc: daysAgo(3),
      finishedAtUtc: daysAgo(2),
      converted: 412,
      unchanged: 1288,
      hardlinked: 37,
      failed: 2,
      savedBytes: 9.4 * GB,
    },
  },
  library: { convertedFiles: 412, savedBytes: 9.4 * GB, pendingFiles: 64, queuedFiles: 3, trashBytes: 21.7 * GB, trashFiles: 412, trashDays: 14, ruleCount: 2, overrideSeries: 1 },
  parallel: { limit: null, default: 4, max: 16 },
}

export const pageConversionRunning: PageConversionStatus = {
  settings: { format: 'avif', stop: 'high', pngLossless: false },
  pass: {
    state: 'running',
    hold: null,
    currentFile: 'Lanterns Over Kasumi (2021)/Lanterns Over Kasumi - c040.cbz',
    totals: { startedAtUtc: minutesAgo(40), finishedAtUtc: null, converted: 118, unchanged: 9, hardlinked: 0, failed: 0, savedBytes: 1.6 * GB },
  },
  library: { convertedFiles: 118, savedBytes: 1.6 * GB, pendingFiles: 1530, queuedFiles: 0, trashBytes: 6.1 * GB, trashFiles: 118, trashDays: 14, ruleCount: 0, overrideSeries: 0 },
  parallel: { limit: null, default: 4, max: 16 },
}

export const pageConversionOff: PageConversionStatus = {
  settings: { format: null, stop: 'high', pngLossless: false },
  pass: { state: 'idle', hold: null, currentFile: null, totals: null },
  library: { convertedFiles: 0, savedBytes: 0, pendingFiles: 1739, queuedFiles: 0, trashBytes: 0, trashFiles: 0, trashDays: 14, ruleCount: 0, overrideSeries: 0 },
  parallel: { limit: null, default: 4, max: 16 },
}

const upscaleCatalog = {
  maki2x: {
    id: 'maki-2x',
    bytes: 0.9 * MB,
    license: 'GPL-3.0',
    author: 'Maki',
    source: 'https://github.com/OrbitMPGH/Maki/tree/main/distribution/upscale-models/distill',
    status: 'ready',
    bundled: true,
  },
  maki2xPro: {
    id: 'maki-2x-pro',
    bytes: 4.4 * MB,
    license: 'GPL-3.0',
    author: 'Maki',
    source: 'https://github.com/OrbitMPGH/Maki/tree/main/distribution/upscale-models/distill',
    status: 'ready',
    bundled: true,
  },
  spanS: {
    id: 'span-s',
    bytes: 0.9 * MB,
    license: 'CC BY-NC 4.0',
    author: 'the-database (IllustrationJaNai V3)',
    source: 'https://github.com/the-database/MangaJaNai/releases/tag/3.0.0',
    status: 'ready',
  },
  realesrganAv3: {
    id: 'realesrgan-av3',
    bytes: 2.4 * MB,
    license: 'BSD-3-Clause',
    author: 'xinntao (Real-ESRGAN)',
    source: 'https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0',
    status: 'missing',
  },
} satisfies Record<string, UpscaleCatalogEntry>

const setupNone = {
  state: 'none',
  device: null,
  engine: null,
  seconds: null,
  ratio: null,
  openVinoFailed: false,
  pending: false,
  gpuName: null,
  defaultModel: null,
  measure: null,
} satisfies UpscaleSetup

/** Setup ran on the CPU: OpenVINO measured 1.4 times as fast as ONNX Runtime. */
export const setupDoneCpu = {
  ...setupNone,
  state: 'done',
  device: 'cpu',
  engine: 'openvino',
  seconds: 1.2,
  ratio: 1.4,
  defaultModel: 'maki-2x',
} satisfies UpscaleSetup

/** On from before the wizard: setup never ran. */
export const setupNotRun = { ...setupNone, state: 'notRun', defaultModel: 'maki-2x' } satisfies UpscaleSetup

export const upscalingOff = {
  settings: { enabled: false, models: [], threads: 2, cacheMb: 1024, maxThreads: 8, jpegXl: true, jpegXlAvailable: true },
  catalog: [
    upscaleCatalog.maki2x,
    upscaleCatalog.maki2xPro,
    upscaleCatalog.spanS,
    { ...upscaleCatalog.realesrganAv3, bytes: null },
  ].map((m) => ({
    ...m,
    status: 'bundled' in m && m.bundled ? 'ready' : 'missing',
  })),
  cache: { bytes: 0, files: 0 },
  queue: { pending: 0, working: 0 },
  setup: setupNone,
} satisfies UpscalingState

/** A CPU-only x64 server after calibration: OpenVINO won for Maki 2x, SPAN-S stays on ONNX Runtime. */
const cpuEngine = {
  openVino: true,
  forced: null,
  gpus: [],
  gpuRuntime: null,
  models: [
    {
      model: 'maki-2x',
      engine: 'openvino-cpu',
      device: 'CPU',
      streams: 2,
      pinned: false,
      measured: { ort: 210.4, 'ovcpu|s2|nopin': 236.8 },
    },
    { model: 'span-s', engine: 'onnxruntime', device: 'CPU', streams: null, pinned: null, measured: null },
  ],
  calibration: 'idle',
  platform: 'linux',
} satisfies UpscaleEngineState

export const upscalingOn = {
  settings: {
    enabled: true,
    models: ['maki-2x', 'span-s', 'realesrgan-av3'],
    threads: 2,
    cacheMb: 1024,
    maxThreads: 8,
    jpegXl: true,
    jpegXlAvailable: true,
    device: 'cpu',
    cpuEngine: 'auto',
  },
  catalog: [
    upscaleCatalog.maki2x,
    upscaleCatalog.maki2xPro,
    upscaleCatalog.spanS,
    { ...upscaleCatalog.realesrganAv3, status: 'downloading' },
  ],
  cache: { bytes: 312 * MB, files: 280 },
  queue: { pending: 3, working: 1 },
  engine: cpuEngine,
  setup: setupDoneCpu,
} satisfies UpscalingState

const ARC = 'Intel(R) Arc(TM) A310 LP Graphics (dGPU)'
const UHD = 'Intel(R) UHD Graphics 770 (iGPU)'
const onGpu = (model: string) =>
  ({ model, engine: 'openvino-gpu', device: ARC, streams: null, pinned: null, measured: null }) satisfies UpscaleModelEngine
const runtimeInstalled = {
  state: 'installed',
  percent: null,
  version: '26.44.40734.8-igc2.43.9',
  source: 'download',
  bytes: 429_194_781,
  problem: null,
} satisfies UpscaleGpuRuntime

/** An Arc A310 and the CPU's integrated graphics, on Automatic from before the wizard: every model runs on the Arc. */
export const upscalingGpu = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, device: 'auto' },
  setup: setupNotRun,
  engine: {
    ...cpuEngine,
    gpus: [
      { kind: 'discrete', name: ARC, problem: null },
      { kind: 'integrated', name: UHD, problem: null },
    ],
    gpuRuntime: runtimeInstalled,
    models: [onGpu('maki-2x'), onGpu('span-s')],
  },
} satisfies UpscalingState

/** A card found but not named yet, while Intel's runtime downloads. */
export const upscalingGpuInstalling = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, device: 'auto' },
  setup: setupNotRun,
  engine: {
    ...cpuEngine,
    gpus: [{ kind: 'discrete', name: null, problem: null }],
    gpuRuntime: { state: 'installing', percent: 42, version: null, source: null, bytes: null, problem: null },
  },
} satisfies UpscalingState

export const upscalingGpuRuntimeFailed = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, device: 'auto' },
  setup: setupNotRun,
  engine: {
    ...cpuEngine,
    gpus: [{ kind: 'discrete', name: null, problem: null }],
    gpuRuntime: { state: 'failed', percent: null, version: null, source: null, bytes: null, problem: 'downloadFailed' },
  },
} satisfies UpscalingState

/** The render node is there but the container's user cannot open it. */
export const upscalingGpuNoAccess = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, device: 'auto' },
  setup: setupNotRun,
  engine: {
    ...cpuEngine,
    gpus: [{ kind: 'discrete', name: null, problem: 'noAccess' }],
    gpuRuntime: { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null },
  },
} satisfies UpscalingState

/** Runs on is CPU and a downloaded runtime is still on disk. */
export const upscalingGpuOnCpu = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, device: 'cpu' },
  engine: {
    ...cpuEngine,
    gpus: [{ kind: 'discrete', name: ARC, problem: null }],
    gpuRuntime: runtimeInstalled,
  },
} satisfies UpscalingState

export const upscalingGpuRemoved = {
  ...upscalingGpuOnCpu,
  engine: {
    ...upscalingGpuOnCpu.engine,
    gpuRuntime: { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null },
  },
} satisfies UpscalingState

export const upscalingCalibrating = {
  ...upscalingOn,
  engine: {
    ...cpuEngine,
    calibration: 'running',
    models: cpuEngine.models.map((m) => ({ ...m, engine: 'onnxruntime', streams: null, pinned: null, measured: null })),
  },
} satisfies UpscalingState

/** MAKI_UPSCALE_ENGINE=openvino. */
export const upscalingForced = {
  ...upscalingOn,
  engine: { ...cpuEngine, forced: 'openvino' },
} satisfies UpscalingState

/** An arm64 server: no OpenVINO, so neither engine control is drawn. */
export const upscalingNoOpenVino = {
  ...upscalingOn,
  setup: { ...setupDoneCpu, engine: 'onnxruntime', ratio: null, seconds: 3.8 },
  engine: {
    ...cpuEngine,
    openVino: false,
    models: cpuEngine.models.map((m) => ({ ...m, engine: 'onnxruntime', streams: null, pinned: null, measured: null })),
  },
} satisfies UpscalingState

export const upscalingFailed = {
  ...upscalingOn,
  catalog: [
    upscaleCatalog.maki2x,
    upscaleCatalog.maki2xPro,
    upscaleCatalog.spanS,
    {
      ...upscaleCatalog.realesrganAv3,
      status: 'failed',
      error: 'The download did not match its checksum and was removed.',
    },
  ],
} satisfies UpscalingState

export const upscalingNoJpegXl = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, jpegXlAvailable: false },
} satisfies UpscalingState

export const upscalingPrepare = {
  ...upscalingOn,
  settings: { ...upscalingOn.settings, prepare: { enabled: true, days: 14, series: 8, chapters: 1, mb: 4096 } },
  cache: { bytes: 1124 * MB, files: 912 },
  prepared: { chapters: 9, pages: 412, waiting: 38, bytes: 812 * MB },
} satisfies UpscalingState

export const recycleBin: RecycleBin = {
  retentionDays: 14,
  totalBytes: 312 * MB,
  entries: [
    {
      id: 1,
      seriesId: 1,
      seriesTitle: catalogue[0].title,
      seriesExists: true,
      fileName: 'Lanterns Over Kasumi - c131.cbz',
      relativePath: 'Lanterns Over Kasumi (2021)/Lanterns Over Kasumi - c131.cbz',
      size: 38 * MB,
      reason: 'deleteFile',
      deletedAt: daysAgo(2),
      deletedBy: 'Maki',
      expiresAt: daysAhead(12),
      missing: false,
      chapters: [{ number: 131, volume: 14, language: 'en' }],
    },
    {
      id: 2,
      seriesId: 99,
      seriesTitle: 'Cloudless Archipelago',
      seriesExists: false,
      fileName: 'Cloudless Archipelago (whole series).cbz',
      relativePath: 'Cloudless Archipelago (2020)',
      size: 274 * MB,
      reason: 'seriesDelete',
      deletedAt: daysAgo(10),
      deletedBy: 'Rin',
      expiresAt: daysAhead(4),
      missing: false,
      chapters: [
        { number: 1, volume: 1, language: 'en' },
        { number: 2, volume: 1, language: 'en' },
      ],
    },
    {
      id: 3,
      seriesId: 3,
      seriesTitle: catalogue[2].title,
      seriesExists: true,
      fileName: 'Iron Petal Academy - c12.cbz',
      relativePath: 'Iron Petal Academy (2022)/Iron Petal Academy - c12.cbz',
      size: 0,
      reason: 'removeChapter',
      deletedAt: daysAgo(5),
      deletedBy: null,
      expiresAt: daysAhead(9),
      missing: true,
      chapters: [{ number: 12, volume: null, language: 'en' }],
    },
  ],
}

export const pushPrefs = {
  types: ['newChapterAvailable', 'downloadFailed', 'requestApproved'],
}

export const scanlationGroups = {
  preferred: ['Tidewater Scans'],
  blocked: [],
  seen: [
    { name: 'Tidewater Scans', chapters: 412 },
    { name: 'Night Owl TL', chapters: 188 },
  ],
} satisfies GlobalScanlationGroups
export const torrentLifecycle: TorrentLifecycleSettings = { stallHours: 1, seedRatio: 2, seedMinutes: 4320 }

const declinedRelease = (id: number, seriesId: number, seriesTitle: string, title: string, resolvedAtUtc: string): TorrentProposalDto => ({
  id,
  seriesId,
  seriesTitle,
  title,
  indexer: 'Nyaa',
  sizeBytes: 0,
  span: { volumeStart: null, volumeEnd: null, chapters: [], wholeSeries: false },
  reasons: [],
  upgradeCount: 0,
  alreadyMetCount: 0,
  skippedCount: 0,
  missingCount: 0,
  unknownCount: 0,
  score: 0,
  tier: 'volume',
  status: 'dismissed',
  createdAtUtc: resolvedAtUtc,
  resolvedAtUtc,
  queueItemId: null,
  seriesCoverUrl: null,
})

export const declinedReleases: TorrentProposalDto[] = [
  declinedRelease(41, 1, 'Lanterns Over Kasumi', 'Lanterns Over Kasumi v01-10 (2023) (Digital) (Paperlamp)', '2026-11-10T08:12:00Z'),
  declinedRelease(42, 2, 'The Ninth Kitchen', 'The Ninth Kitchen v14 (2024) (Digital) (Saltcellar)', '2026-11-08T21:40:00Z'),
]

// ---- Upscaling setup ----

const runtimeNeeded = { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null } satisfies UpscaleGpuRuntime

/** Setup ran on the Arc: Maki 2x takes 0.31 s for the sample page. */
export const setupDoneGpu = {
  ...setupDoneCpu,
  device: 'gpu:discrete',
  engine: null,
  seconds: 0.31,
  ratio: null,
  gpuName: ARC,
  defaultModel: 'maki-2x-pro',
} satisfies UpscaleSetup


export const upscalingSetupGpu = {
  ...upscalingGpu,
  settings: { ...upscalingGpu.settings, device: 'gpu:discrete' },
  setup: setupDoneGpu,
} satisfies UpscalingState
export const upscalingSetupNotRun = {
  ...upscalingOn,
  engine: { ...cpuEngine, models: cpuEngine.models.map((m) => ({ ...m, engine: 'onnxruntime', streams: null, pinned: null, measured: null })) },
  setup: setupNotRun,
} satisfies UpscalingState

const offEngine = (gpus: UpscaleEngineState['gpus'], extra: Partial<UpscaleEngineState> = {}) =>
  ({ ...cpuEngine, gpus, gpuRuntime: gpus.length > 0 ? runtimeNeeded : null, models: [], ...extra }) satisfies UpscaleEngineState

/** Setup's device step with an Arc and integrated graphics, neither named yet. */
export const setupGpuAvailable = {
  ...upscalingOff,
  engine: offEngine([
    { kind: 'discrete', name: null, problem: null },
    { kind: 'integrated', name: null, problem: null },
  ]),
} satisfies UpscalingState

export const setupIntegratedOnly = {
  ...upscalingOff,
  engine: offEngine([{ kind: 'integrated', name: null, problem: null }]),
} satisfies UpscalingState

export const setupGpuNoAccess = {
  ...upscalingOff,
  engine: offEngine([{ kind: 'discrete', name: null, problem: 'noAccess' }]),
} satisfies UpscalingState

export const setupNoGpu = { ...upscalingOff, engine: offEngine([]) } satisfies UpscalingState

export const setupArm = { ...upscalingOff, engine: offEngine([], { openVino: false, platform: 'arm' }) } satisfies UpscalingState

const step = (id: UpscaleMeasureStep['id'], state: UpscaleMeasureStep['state'], extra: Partial<UpscaleMeasureStep> = {}) =>
  ({ id, state, percent: null, seconds: null, bytes: null, detail: null, ...extra }) satisfies UpscaleMeasureStep

/** A measure run; stories answer with the id the wizard started it under. */
const withMeasure = (base: UpscalingState, measure: Omit<UpscaleMeasure, 'id'>) =>
  ({ ...base, setup: { ...base.setup!, measure: { ...measure, id: 'mock-run' } } }) satisfies UpscalingState

export const setupCpuMeasuring = withMeasure(setupNoGpu, {
  device: 'cpu',
  state: 'running',
  steps: [step('ort', 'done', { seconds: 1.7 }), step('openvino', 'run', { percent: 46 }), step('pinned', 'wait')],
  failedStep: null,
  problem: null,
  result: null,
})

export const setupCpuPaused = withMeasure(setupNoGpu, {
  device: 'cpu',
  state: 'paused',
  steps: [step('ort', 'done', { seconds: 1.7 }), step('openvino', 'pause', { percent: 46 }), step('pinned', 'wait')],
  failedStep: null,
  problem: null,
  result: null,
})

export const setupCpuMeasured = withMeasure(setupNoGpu, {
  device: 'cpu',
  state: 'done',
  steps: [step('ort', 'done', { seconds: 1.7 }), step('openvino', 'done', { seconds: 1.2 }), step('pinned', 'done', { seconds: 1.3 })],
  failedStep: null,
  problem: null,
  result: { device: 'cpu', engine: 'openvino', seconds: 1.2, ratio: 1.4, openVinoFailed: false, pending: false, gpuName: null },
})

export const setupGpuMeasuring = withMeasure(setupGpuAvailable, {
  device: 'gpu:discrete',
  state: 'running',
  steps: [step('runtime', 'run', { percent: 62, detail: 'download' }), step('test', 'wait'), step('compare', 'wait'), step('time', 'wait')],
  failedStep: null,
  problem: null,
  result: null,
})

export const setupGpuFailed = withMeasure(setupGpuAvailable, {
  device: 'gpu:discrete',
  state: 'failed',
  steps: [
    step('runtime', 'done', { detail: 'installed', bytes: 429_194_781 }),
    step('test', 'fail'),
    step('compare', 'wait'),
    step('time', 'wait'),
  ],
  failedStep: 'test',
  problem: 'crashed',
  result: null,
})

export const setupGpuMeasured = withMeasure(setupGpuAvailable, {
  device: 'gpu:discrete',
  state: 'done',
  steps: [
    step('runtime', 'done', { detail: 'installed', bytes: 429_194_781 }),
    step('test', 'done'),
    step('compare', 'done'),
    step('time', 'done', { seconds: 0.31 }),
  ],
  failedStep: null,
  problem: null,
  result: { device: 'gpu:discrete', engine: null, seconds: 0.31, ratio: null, openVinoFailed: false, pending: false, gpuName: ARC },
})
