import type { QualityTierName, UpgradeQueueInfoDto } from './upgrades'

export interface MetadataLink {
  site: string
  url: string
  score?: number | string | null
  votes?: number | null
}

export interface LocalizedTitle { title: string; language: string | null }

export interface SeriesDto {
  id: number
  title: string
  displayTitle: string
  sortTitle: string
  originalTitle: string | null
  altTitles?: LocalizedTitle[]
  altTitleNames?: string[]
  status: string
  type: string | null
  overview: string | null
  year: number | null
  genres: string[]
  metadataTags: string[]
  contentRating: string | null
  tagIds: number[]
  monitored: boolean
  monitorNewItems: string
  rootFolderId: number
  folderName: string
  rootFolderPath: string | null
  coverUrl: string | null
  totalChapters: number | null
  totalVolumes: number | null
  authorStory: string | null
  authorArt: string | null
  publisher: string | null
  rating: number | null
  provisionalRating?: number | null
  provisionalAtChapter?: number | null
  ratingBreakdown?: Record<string, number> | null
  finished?: boolean
  ratingCheckpoint?: 'hooked' | 'caughtUp' | 'volumeEnd' | null
  mangaBakaId: number | null
  aniListId: number | null
  malId: number | null
  kitsuId: number | null
  links?: MetadataLink[]
  numberingClash: string | null
  added: string
  wantedChapterCount: number
  chapterFileCount: number
  removedChapterCount: number
  progressTotal?: number
  progressHave?: number
  progressReadable?: number | null
  progressRead?: number | null
  listedSpecials?: number
  progressSkipped?: number
  readFileCleanup: string
  readFileCleanupActive: boolean
  pageConversion: string
  knownChapterCount: number
  queuedCount: number
  downloadingCount: number
  hasAnime: boolean
  animeName: string | null
  animeStart: string | null
  animeEnd: string | null
  /** Null when untracked, distinct from 0 (tracked, nothing read). */
  readChapterCount: number | null
  sourceMatchPending: boolean
  importLinkPending: boolean
  incognito: string
  notificationMode: string
  readingStatus: 'PlanToRead' | 'Reading' | 'Completed' | 'OnHold' | 'Dropped'
  readingStatusAuto: boolean
  prepareAhead?: SeriesPrepareAhead | null
  archivedAt: string | null
  archivedByUserId: number | null
  archiveHintEligible?: boolean
  rateHintEligible?: boolean
  completeHintLeftOut?: number | null
  readTimeEstimate?: {
    seconds: number
    remainingChapters: number
    style: 'scrolling' | 'paged'
    sampleChapters: number
    seriesSpecific: boolean
  } | null
  sources?: string[]
  enabledSources?: string[]
  fileSources?: string[]
  lastReadAt?: string | null
  lastDownloadedAt?: string | null
  newChapterCount?: number
  coverAccent?: string | null
  latestChapterAt?: string | null
  communityRating?: number | null
  sizeOnDisk?: number | null
  nextCheckAt?: string | null
  warnings?: string[] | null
  upgradeProfileId: number | null
  lastUpgradeScan: {
    at: string
    probed: number
    queued: number
    checked: number | null
    skipped: Record<string, number>
  } | null
  pendingProposalId: number | null
  volumeHold?: VolumeHold | null
  lockedFields: MetadataField[]
}

export interface VolumeHold {
  reason: 'searching' | 'proposal' | 'downloading'
  through: number | null
  proposalId: number | null
  until: string | null
}

export type MetadataField =
  | 'title' | 'overview' | 'status' | 'totalChapters' | 'totalVolumes'
  | 'genres' | 'cover' | 'year' | 'authorStory' | 'authorArt'
  | 'publisher' | 'altTitles' | 'sortTitle' | 'type' | 'contentRating'

export interface TagDto {
  id: number
  label: string
  color: string
  seriesCount: number
}

export interface LibraryFilterSpec {
  query?: string | null
  status: string
  types?: string[] | null
  tagIds?: number[] | null
  tagMatch: string
  monitored: string
  completeness: string
  sort: string
  excludeTagIds?: number[] | null
  excludeGenres?: string[] | null
  untaggedOnly?: boolean
  sortDir?: string
  genres?: string[] | null
  genreMatch: string
  metadataTags?: string[] | null
  metadataTagMatch: string
  readMin: number
  readMax: number
  chapterMin?: number | null
  chapterMax?: number | null
  chapterMode: string
  contentRatings?: string[] | null
  sources?: string[] | null
  sourceMatch: string
  sourceState: string
  fileSources?: string[] | null
  fileSourceMatch: string
  qualityProfile?: string
  ratingState?: string
  ratingMin?: number
  ratingMax?: number
  communityRatingMin?: number
  communityRatingMax?: number
  readingStatuses: string[]
  yearMin?: number | null
  yearMax?: number | null
  credits?: string[] | null
  publishers?: string[] | null
  rootFolderIds?: number[] | null
  incognito?: string
  muted?: string
  anime?: string
  numberingClash?: string
  overrides?: string[] | null
  addedWithinDays?: number | null
  groupBy?: string
}

export interface SavedFilterDto {
  id: number
  name: string
  spec: LibraryFilterSpec
  sortOrder: number
  isDefault: boolean
}

export interface MetadataSearchResult {
  providerId: string
  title: string
  coverUrl: string | null
  year: number | null
  status: string
  description: string | null
  totalChapters: number | null
}

export interface RootFolder {
  id: number
  path: string
  freeSpace: number | null
  accessible: boolean
  minFreeBytes?: number | null
  defaultMinFreeBytes?: number
}

export interface ChapterFileQualityDto {
  fileId: number
  tier: 'unknown' | 'aggregator' | 'scanlator' | 'official' | 'volume'
  group: string | null
  pageCount: number | null
  medianWidth: number | null
  medianHeight: number | null
  imageFormat: string | null
  measured: boolean
  score: number | null
  cutoffMet: boolean | null
  trusted: boolean
}

export interface ChapterDto {
  id: number
  seriesId: number
  number: number | null
  numberRaw: string | null
  volume: number | null
  title: string | null
  isOneShot: boolean
  language: string
  releaseDate: string | null
  wanted: boolean
  hasFile: boolean
  fileRemovedAt: string | null
  fileAutoRemoved: boolean
  fileMissing: boolean
  fileDeleteDueAt: string | null
  delistedAt: string | null
  editedAt: string | null
  filePath: string | null
  fileSourceName: string | null
  fileReleaseName: string | null
  fileVolume: string | null
  fileQuality: ChapterFileQualityDto | null
}

export interface SeriesFileDto {
  relativePath: string
  fileName: string
  size: number
  sourceName: string | null
  onDisk: boolean
  status: string
  parsedLabel: string | null
  isVolume: boolean
  mappedChapters: string[]
  quality: ChapterFileQualityDto | null
}

export interface SeriesFilesSummaryDto { count: number; unlinkedOnDisk: number }

export interface SeriesScrobbleServiceDto {
  service: string
  label: string
  connected: boolean
  remoteId: string | null
  method: string | null
  url: string | null
  chapter: number
  volume: number
  status: string | null
  syncedAt: string | null
  error: string | null
  reviewReason: string | null
  reviewCandidates: { id: string; title: string; url: string }[]
}

export interface SeriesScrobbleDto {
  configured: boolean
  matched: boolean
  kavitaSeriesId: number | null
  services: SeriesScrobbleServiceDto[]
}

export type QueueOrigin =
  | 'unknown' | 'manual' | 'smartdownload' | 'monitorrefresh'
  | 'requestapproval' | 'healthrepair' | 'upgrade'

export interface QueueItemDto {
  id: number
  chapterId: number | null
  seriesId: number
  seriesTitle: string
  releaseTitle: string | null
  chapterTitle: string | null
  chapterVolume: number | null
  chapterNumber: string | null
  sourceName: string
  status: string
  pagesTotal: number
  pagesDone: number
  retryCount: number
  nextAttempt: string | null
  errorKey: string | null
  errorParams: Record<string, unknown> | null
  errorMessage: string | null
  queuedAt: string
  completedAt: string | null
  origin: QueueOrigin
  upgrade: UpgradeQueueInfoDto | null
  seriesCoverUrl: string | null
  priority?: QueuePriority
  rootFolderId?: number
}

export type QueuePriority = 'high' | 'normal' | 'low'

export interface QueueHistoryDto {
  items: QueueItemDto[]
  total: number
  page: number
  pageSize: number
}

export interface QueueHistoryEntryDto { items: QueueItemDto[] }

export interface QueueHistoryGroupsDto {
  entries: QueueHistoryEntryDto[]
  total: number
  itemTotal: number
  page: number
  pageSize: number
}

export type QueueHistoryStatusFilter = 'all' | 'completed' | 'cancelled' | 'upgrades'

export interface QueueSummaryDto {
  active: number
  awaitingImport: number
  failed: number
  waiting?: number
  queued?: number
}

export interface QueueFailureGroupDto { reasonKey: string | null; sourceName: string; count: number }
export interface QueuePauseEntry { until: string | null }

export interface QueuePauseDto {
  all: QueuePauseEntry | null
  sources: { sourceName: string; until: string | null }[]
  series?: { seriesId: number; title: string; until: string | null }[]
  diskHolds?: QueueDiskHold[]
}

export interface QueueDiskHold {
  rootFolderId: number
  path: string
  freeBytes: number
  minFreeBytes: number
}

export interface QueueEtaDto {
  queueSeconds: number | null
  series: { seriesId: number; seconds: number | null; held: boolean }[]
  held: boolean
}

export interface QueuePauseRequest { source?: string; resumeAt?: string }
export interface QueueFailedAction { reason?: string; source?: string; blockReleases?: boolean }

export interface ImportPlanExistingDto {
  chapterFileId: number
  relativePath: string
  size: number
  chapters: string[]
}

export interface ImportPlanFileDto {
  fileName: string
  size: number
  label: string | null
  chapters: string[]
  newChapters: string[]
  replaces: ImportPlanExistingDto[]
  upgradeCount: number
  alreadyMetCount: number
}

export interface TorrentImportPlanDto {
  parsingFingerprint: string
  queueItemId: number
  seriesId: number
  seriesTitle: string
  releaseName: string
  files: ImportPlanFileDto[]
  error: string | null
  hasConflicts: boolean
  newChapterCount: number
  replacedFileCount: number
  isUpgrade: boolean
  suggestedSkips: string[]
  chapters: ImportPlanChapterDto[]
}

export interface ImportPlanChapterDto { label: string; number: number | null; hasFile: boolean }
export type ImportDecision = 'Replace' | 'SkipExisting' | 'Reject'

export interface ImportDecisionResultDto {
  imported: number
  linked: number
  skipped: number
  deleted: number
}

export interface SourceMappingDto {
  id: number
  seriesId: number
  sourceName: string
  sourceSeriesId: string
  url: string
  languageFilter: string | null
  priority: number
  enabled: boolean
  lastRefresh: string | null
  lastError: string | null
  chapterSnapshotAt: string | null
  origin: 'Unknown' | 'TitleSearch' | 'CrossId' | 'Manual'
}

export interface SourceNearMissDto {
  id: number
  sourceName: string
  sourceSeriesId: string
  title: string
  url: string
  coverUrl: string | null
  author: string | null
  language: string | null
  description: string | null
  score: number
}

export interface ComparePage {
  url: string
  width: number | null
  height: number | null
  bytes: number
}

export interface ComparePanelQualityDto {
  tier: QualityTierName
  score: number
  matchedFormats: string[]
  isUpgrade: boolean
  reason: string | null
  medianWidth: number | null
  pageCount: number | null
  currentTier: QualityTierName | null
  currentScore: number | null
  currentWidth: number | null
  resolutionPoints: number
  compressionPoints: number
  bitsPerPixel: number | null
  currentResolutionPoints: number | null
  currentCompressionPoints: number | null
  currentBitsPerPixel: number | null
  upscaledFromWidth: number | null
  currentUpscaledFromWidth: number | null
}

export interface ComparePanel {
  mappingId: number
  sourceName: string
  displayName: string
  status: 'listing' | 'fetching' | 'ready' | 'failed'
  error: string | null
  chapterLabel: string | null
  aligned: boolean
  pages: (ComparePage | null)[]
  pageCount: number | null
  quality: ComparePanelQualityDto | null
}

export interface CompareSnapshot {
  seriesId: number
  running: boolean
  mixedChapters: boolean
  pagesAligned: boolean
  chapterNumber: number | null
  commonChapters: number[]
  panels: ComparePanel[]
}

export interface ArchiveSeriesRequest { removeFiles: boolean; permanent?: boolean }
export interface ArchiveSeriesResponse { deleted: number; failed: number }
export interface BulkArchiveSeriesRequest extends ArchiveSeriesRequest { seriesIds: number[] }

export interface BulkArchiveSeriesResult {
  seriesId: number
  ok: boolean
  notFound: boolean
  code: string | null
  error: string | null
  permanentDeleteAvailable: boolean
  deleted: number
  failed: number
}

export interface BulkArchiveSeriesResponse { results: BulkArchiveSeriesResult[] }
export interface RestoreSeriesRequest { redownloadRemoved: boolean }
export interface RestoreSeriesResponse { queued: number; queueError: string | null }
export interface ArchivePreview { freeableBytes: number; otherActiveReaders: number; redownloadableChapters: number }

export interface AddSeriesRequest {
  metadataProviderId: string
  rootFolderId: number
  monitored: boolean
  monitorNewItems?: string
  incognito?: string
  addedFrom?: string
  clientMutationId?: string
  upgradeProfileId?: number | null
}

export type NotificationType =
  | 'Discord' | 'Webhook' | 'Telegram' | 'Notifiarr' | 'Ntfy'
  | 'Gotify' | 'Pushover' | 'Apprise' | 'SlackWebhook'

export type NotificationConfig = Record<string, string>
export type NotificationFieldKind = 'Text' | 'Secret' | 'Url' | 'Number' | 'Boolean'

export interface NotificationFieldDescriptor {
  key: string
  kind: NotificationFieldKind
  required: boolean
  placeholder: string | null
  min?: number | null
  max?: number | null
}

export interface NotificationProviderDescriptor {
  type: NotificationType
  fields: NotificationFieldDescriptor[]
  supportsPoster: boolean
}

export interface NotificationEvents {
  chapterDownloaded: boolean
  downloadFailed: boolean
  newChapterAvailable: boolean
  importCompleted: boolean
  healthIssue: boolean
  updateAvailable: boolean
  seriesAdded: boolean
  seriesRemoved: boolean
  seriesArchived: boolean
  requestSubmitted: boolean
  requestResolved: boolean
  manualMatchNeeded: boolean
  seriesStatusChanged: boolean
}

export interface UpdateStatusDto {
  currentVersion: string
  isDevBuild: boolean
  isDocker: boolean
  updateAvailable: boolean
  latestVersion: string | null
  releaseUrl: string | null
  releaseNotes: string | null
  checkedAt: string | null
  runtime: HostRuntime
  updateReady: boolean
}

export type HostRuntime = 'docker' | 'desktop' | 'bare'

export interface HostInfoDto {
  runtime: HostRuntime
  supervised: boolean
  port: number
  bindAddress: string
  configuredBindAddress: string
  networkAccess: boolean
  configuredNetworkAccess: boolean
}

export interface UpdateSettingsDto { checkForUpdates: boolean }

export interface NotificationDto {
  id: number
  name: string
  type: NotificationType
  enabled: boolean
  config: NotificationConfig
  events: NotificationEvents
  tagIds: number[]
  lastAttemptAt: string | null
  lastSuccessAt: string | null
  lastError: string | null
  consecutiveFailures: number
}

export interface NotificationRequest {
  name: string
  type: NotificationType
  enabled: boolean
  config: NotificationConfig
  events: NotificationEvents
  tagIds: number[]
}

export type ImportListStatus = 'Reading' | 'PlanToRead' | 'Completed'

export interface ImportListTrackerPrefs {
  enabled: boolean
  statuses: ImportListStatus[]
  rootFolderId: number | null
  monitored: boolean
  monitorNewItems: string
  maxPerRun: number
}

export interface ImportListRunSummary {
  at: string
  added: number
  requested: number
  shortlisted: number
  skipped: number
  errors: number
  dumpUnavailable: boolean
  shortlistFull: boolean
}

export interface ImportListTrackerDto {
  service: string
  label: string
  connected: boolean
  prefs: ImportListTrackerPrefs
  lastRun: ImportListRunSummary | null
}

export type ImportListSkipReason = 'Unmatched' | 'Removed' | 'Ignored' | 'Added' | 'Shortlisted'

export interface ImportListSkipDto {
  id: number
  service: string
  remoteId: string
  title: string
  reason: ImportListSkipReason
  createdAt: string
}

export interface ImportListsStatusDto {
  enabled: boolean
  intervalMinutes: number
  trackers: ImportListTrackerDto[]
  skipped: ImportListSkipDto[]
}

export type ImportListRunResponse = { started: true }
export interface SeriesPrepareAhead { chapters: number | null; defaultChapters: number; days: number }
