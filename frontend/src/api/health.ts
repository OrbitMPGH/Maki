import { useCallback } from 'react'
import { keepPreviousData, useQueryClient } from '@tanstack/react-query'
import { apiPost, useApiMutation, useApiQuery } from './apiHelpers'
import { api } from './client'
import { NEEDS_YOU_KEY } from './needsYou'
import { useSaveSettingsRecord } from './settingsRecord'

/** Status that changes on its own (background jobs), with no live event to refresh it. */
export const STATUS_STALE_MS = 15_000

export interface HealthCheck {
  id: string
  category: string
  status: string
  message: string
  url?: string
  checkedAt: string
  /** Hidden now. The two below say for how long. */
  acknowledged: boolean
  hiddenFor?: HideFor | null
  /** Only for a week: when it is over. */
  hiddenUntil?: string | null
}

/** Until it gets worse, for a week, or for good. */
export type HideFor = 'worse' | 'week' | 'good'

/** Null shows them again. `until` is the end of a week that is brought back, which never starts it anew. */
export interface HideRequest {
  ids: string[]
  for: HideFor | null
  until?: string
}

export interface HealthFinding {
  id: number
  fileId: number
  version: string
  kind: string
  severity: string
  message: string
  state: string
}

export interface HealthFile {
  id: number
  relativePath: string
  version: string
  rootFolderId: number
  seriesId?: number
  chapterFileId?: number
  size: number
  contentHash?: string
  status: string
  analyzedAt?: string
  findings: HealthFinding[]
  /** Only under the Duplicate filter: the row is the copy to keep, and this is the whole set. */
  copies?: DuplicateListCopy[]
  /** Only under the Unlinked filter: what this file needs, and for `outside` the folder it sits in. */
  detail?: { case: UnlinkedCase; folder?: string | null } | null
}

/** HealthMatchService.Cases: what an unlinked archive needs. */
export type UnlinkedCase = 'moved' | 'identical' | 'outside' | 'unrecognized' | 'noChapter' | 'rival' | 'import'

/**
 * How sure the match between a missing file and the file found at a new path is, strongest first.
 * Only `nameOnly` is held back from a bulk relink.
 */
export type MoveEvidence = 'identical' | 'samePages' | 'likely' | 'nameOnly'

export interface MoveRef {
  fileId: number
  version: string
  relativePath: string
  targetId: number
  targetVersion: string
  targetPath: string
  evidence: MoveEvidence
}

/** The Missing filter's answers: files found at a new path, and the rest grouped by folder. */
export interface MissingSummary {
  total: number
  /** Found by name alone; reviewed one at a time. */
  weak: number
  items: MoveRef[]
  /** The rows on this page that were found somewhere, keyed by file id. */
  rows: Record<string, { targetPath: string; evidence: MoveEvidence }>
  /** `items` is what one press takes, capped by the server; `count` is all of them. */
  gone: { folder: string; count: number; items: FileRef[] }[]
  /** Folders of an offline root: nobody can tell yet whether their files are gone. */
  onHold: { folder: string; count: number }[]
}

export interface UnlinkedSummary {
  counts: { case: UnlinkedCase; count: number }[]
  outside: { folder: string; count: number }[]
  importable: { total: number; items: FileRef[] }
}

/** One copy of a set of byte-identical archives. `kept` backs chapters (or is the oldest when none does); `spare` is everything else still on disk. */
export interface DuplicateListCopy {
  id: number
  version: string
  relativePath: string
  kept: boolean
  spare: boolean
  missing: boolean
  findings: HealthFinding[]
}

export interface DuplicateCopy {
  id: number
  version: string
  relativePath: string
  size: number
  kept: boolean
  spare: boolean
  missing: boolean
  rootPath?: string
  chapters: { id: number; title?: string; number?: number }[]
}

export interface FileRef {
  id: number
  version: string
  relativePath: string
}

export interface HealthFilesPage {
  items: HealthFile[]
  total: number
  /** Only under the Duplicate filter: every spare copy the filter covers, capped at one bulk delete. */
  spares?: { total: number; items: FileRef[] }
  /** Only under the Missing filter. */
  moves?: MissingSummary
  /** Only under the Unlinked filter. */
  cases?: UnlinkedSummary
}

export interface HealthScan {
  id: number
  status: string
  completed: number
  total: number
  verify: boolean
  error?: string
}

/** One piece of background work in progress (`GET health/running`). `label` is set only for a scheduled job. */
export interface RunningItem {
  kind:
    | 'job'
    | 'enhance'
    | 'prepareAhead'
    | 'pageConversion'
    | 'creditScan'
    | 'watermarkScan'
    | 'downloads'
    | 'bulk'
    | 'sourceMatch'
  label?: string | null
  startedAtUtc?: string | null
  active?: number | null
  done?: number | null
  total?: number | null
  waiting?: number | null
  detail?: string | null
  /** What the page may offer: stop (with `stopId`), pause or resume. Null for work nobody should cut short. */
  control?: 'stop' | 'pause' | 'resume' | null
  stopId?: string | null
  /** The step a multi-step worker is on: the watermark scan searches a series' files, or holds for readers. */
  phase?: 'searching' | 'holding' | null
}

/** A Quartz job (`GET health/scheduled`). `intervalSeconds` is null for a job that only runs when started. */
export interface ScheduledJob {
  group: string
  name: string
  label: string
  nextRunUtc: string | null
  lastRunUtc: string | null
  intervalSeconds: number | null
  running: boolean
  paused: boolean
  /** The job's health row says its last run failed. */
  lastFailed: boolean
  /** Asks before starting by hand: it keeps the processor busy for an hour or more. */
  heavy: boolean
}

export interface RunningWork {
  process: { cpuPercent: number; memoryBytes: number; cores: number }
  items: RunningItem[]
}

export interface HealthOverview {
  checks: HealthCheck[]
  openFindings: number
  /** The files those are in, as many as the Files tab lists. */
  openFiles: number
  files: number
  scans: HealthScan[]
  /** What the last scans could not look at, one worded sentence each. */
  scanNotes: string[]
  /** The same from a scan made before reasons were stored as codes: English, without a sentence around it. */
  scanNoteStored?: string | null
  /** The last finished scan of the whole library. */
  lastFullScan: { finishedAt: string; status: string } | null
  /** `onHold` counts the open missing files of an offline root; it is 0 for one that is online. */
  roots: { id: number; path: string; offline: boolean; onHold: number }[]
}

export type HealthAreaId = 'library' | 'files' | 'storage' | 'connections' | 'downloads' | 'jobs'

/** `hold` is Files while its folder is offline, `unchecked` an area nothing has looked at yet. */
export type HealthAreaState = 'fine' | 'look' | 'broken' | 'hold' | 'unchecked'

/** `figure` says what `value` counts. `total` is for "3 of 4", `name` the drive free space is measured on. */
export interface HealthArea {
  id: HealthAreaId
  state: HealthAreaState
  figure:
    | 'noSource'
    | 'series'
    | 'openFiles'
    | 'onHold'
    | 'copies'
    | 'files'
    | 'free'
    | 'unknown'
    | 'answered'
    | 'failed'
    | 'finished'
    | 'failedJobs'
    | 'ranJobs'
  value?: number | null
  total?: number | null
  name?: string | null
}

/** `GET health/areas`. `needs` and `openChecks` are the ids the states were worked out from. */
export interface HealthAreas {
  /** Null before the first check. */
  checkedAt: string | null
  nextCheckAt: string | null
  checking: boolean
  areas: HealthArea[]
  needs: string[]
  openChecks: string[]
}

/** A problem that went away (`GET health/fixed`). */
export interface HealthFixed {
  id: number
  message: string
  at: string
}

/**
 * What an empty Files list means. `clean` is good news: the open findings of the whole library were
 * asked for, and there are none. `filtered` is any search, root or case on top of that. A scan that
 * reached no file, because its folder was offline, says as little as no scan.
 */
export function emptyFilesVerdict(
  overview: Pick<HealthOverview, 'files' | 'lastFullScan'> | undefined,
  state: string | null,
  filtered: boolean,
): 'neverScanned' | 'clean' | 'noMatch' {
  if (overview && overview.files === 0 && overview.lastFullScan?.status !== 'completed') return 'neverScanned'
  return overview && state === 'open' && !filtered ? 'clean' : 'noMatch'
}

export interface Analysis {
  status: string
  hash?: string
  verified: boolean
  pages: { name: string; width: number; height: number }[]
  problems: { kind: string; severity: string; message: string }[]
}

export interface MatchChapter {
  id: number
  number?: number
  title?: string
  hasFile: boolean
}

/** `healthFileId` is null when the rival file has never been scanned, which is the one case where the two archives cannot be compared page by page. */
export interface MatchCounterpart {
  chapterFileId: number
  relativePath: string
  size: number
  sourceName: string
  healthFileId?: number
  version?: string
  status?: string
  pages: number
  pixelHeight: number
  contentHash?: string
  chapterIds: number[]
}

/**
 * What an unlinked archive would have linked to. Null on files that already back a chapter.
 * `labelKind` is a discriminator rather than rendered text: the page needs both a title-case badge
 * and a lower-case mid-sentence form, and lowercasing a translation is wrong for a language that
 * capitalizes the noun regardless of position. `number` is the chapter number or the volume's start.
 */
export interface UnlinkedMatch {
  recognized: boolean
  labelKind: 'chapter' | 'volume' | 'volumes' | 'unrecognized'
  number?: number
  volumeEnd?: number
  seriesId?: number
  seriesTitle?: string
  chapters: MatchChapter[]
  counterparts: MatchCounterpart[]
}

export interface FileDetail {
  file: HealthFile
  analysis: Analysis
  findings: HealthFinding[]
  chapters: { id: number; title?: string; number?: number; wanted: boolean }[]
  mappings: { id: number; sourceName: string; priority: number }[]
  match: UnlinkedMatch | null
  /** The library folder the file is in is offline, so nothing can be said or done about it. */
  rootOffline: boolean
  /** For a missing file: where it most likely went. */
  moved: {
    targetId: number
    targetVersion: string
    targetPath: string
    targetSize: number
    targetPages: number
    evidence: MoveEvidence
  } | null
  /** The chapter file record's own size and page count, for comparing with what is on disk. */
  recordSize: number | null
  recordPages: number | null
  /** Every byte-identical copy, this file included; empty when there is no other copy. */
  copies: DuplicateCopy[]
  /** Where this file's chapters move if it is deleted: an identical copy in the same series folder. */
  relinkTo: { id: number; relativePath: string } | null
}

export interface HealthOperation {
  id: number
  fileId: number
  kind: string
  status: string
  version: string
  error?: string
  createdAt: string
  finishedAt?: string | null
  /** What the operation acts on; the list endpoint fills these, the detail endpoint leaves them null. */
  relativePath?: string | null
  seriesId?: number | null
  seriesTitle?: string | null
  coverUrl?: string | null
}

/** One kind of operation that ended one way: the total, and the newest few rows. */
export interface OperationGroup {
  /** Opaque; pass to `/operations/group` to load the rest of the rows. */
  key: string
  kind: string
  status: string
  error?: string | null
  count: number
  rows: HealthOperation[]
}

export interface OperationDetail {
  operation: HealthOperation
  file: HealthFile
  chapters: { id: number; title?: string; number?: number; wanted: boolean }[]
  /** A deletion whose chapters move to this identical copy instead of losing their file. */
  relinkTo: { id: number; relativePath: string } | null
  candidates: { chapterId: number; analysis: Analysis }[]
  requiresReset: boolean
  /** Failed, and the file is still the version it failed on, so the same request can run again. */
  retryable: boolean
}

/** The series behind a grouped source warning, and how far a refresh of them has got. */
export interface SourceFailures {
  series: { id: number; seriesId: number; title: string; error: string; lastRefresh?: string }[]
  refreshing: boolean
  done: number
  total: number
}

export interface HealthOptions {
  warningPercent: number
  errorPercent: number
  warningGiB: number
  errorGiB: number
  backupDays: number
  timeZone: string | null
  scanHour: number
  automaticScanning: boolean
  scanWorkers: number
}

/** How often a query refetches: a fixed number of ms, false for never, or decided from the latest data. */
type HealthPoll<T> = number | false | ((data: T | undefined) => number | false)

/**
 * No polling unless a caller asks: lists and detail views refetch when something invalidates them.
 * `keepPrevious` keeps a filtered or paged list on screen while the next one loads.
 */
export function useHealthData<T>(path = '', enabled = true, poll: HealthPoll<T> = false, keepPrevious = false) {
  return useApiQuery<T>(['health-workspace', path], `/health${path}`, {
    enabled,
    placeholderData: keepPrevious ? keepPreviousData : undefined,
    staleTime: STATUS_STALE_MS,
    refetchInterval: typeof poll === 'function' ? (query) => poll(query.state.data as T | undefined) : poll,
    refetchIntervalInBackground: false,
  })
}

/** HealthFilesBySeries.Groups: what is wrong with a file. One with several findings is in its worst group. */
export type FileGroup = 'fine' | 'missing' | 'damaged' | 'duplicate' | 'unlinked' | 'unreadable' | 'sizeMismatch' | 'other'

/**
 * What the button of a series does. `fileId` is the file `compare` and `look` open. `sources` stands in the place
 * of `download` for a series no enabled source is linked to.
 */
export interface SeriesFilesAction {
  kind: 'download' | 'sources' | 'compare' | 'import' | 'records' | 'look'
  count: number
  fileId?: number | null
}

/** Neighbours in reading order that are in one state. `first` and `last` are chapter numbers, null for fine files and volumes. */
export interface FileRun {
  group: FileGroup
  count: number
  first?: string | null
  last?: string | null
}

export interface SeriesFilesRow {
  id: number
  title: string
  coverUrl?: string | null
  /** Files the filter covers, of `total` files the series has. */
  files: number
  total: number
  groups: { group: FileGroup; count: number }[]
  runs: FileRun[]
  offline: boolean
  /** The first is the button, the rest go in the menu. */
  actions: SeriesFilesAction[]
}

export interface SeriesFilesPage {
  /** Series over all pages. */
  total: number
  /** Files over all rows, those without a series too. */
  files: number
  /** Files of the series on the pages before this one. */
  before: number
  items: SeriesFilesRow[]
  /** Files outside every series folder. */
  loose?: { files: number; folders: number; names: string[]; groups: { group: FileGroup; count: number }[] } | null
  /** Files per finding under the search, folder and state. Empty while no state is chosen. */
  kinds: { kind: string; count: number }[]
}

export interface SeriesMapFile {
  id: number
  version: string
  relativePath: string
  number?: number | null
  numberEnd?: number | null
  volume?: number | null
  volumeEnd?: number | null
  group: FileGroup
  /** The filter covers it. The map shows the others too. */
  listed: boolean
  linked: boolean
  spare: boolean
  importable: boolean
  kinds: string[]
  reviewed: boolean
}

export interface SeriesMap {
  id: number
  title: string
  coverUrl?: string | null
  offline: boolean
  files: SeriesMapFile[]
}

/** The replacement or deletion under way for one file, and its series, by its record or its folder. */
export interface FileOperation {
  operation: { id: number; kind: string; status: string; done: number; total: number } | null
  series?: { id: number; title: string; coverUrl?: string | null } | null
}

/** What `useHealthData` asks for, for a caller that asks for several or in the middle of an action. */
export const healthQuery = <T,>(path: string) => ({
  queryKey: ['health-workspace', path],
  queryFn: () => api<T>(`/health${path}`),
  staleTime: STATUS_STALE_MS,
})

/** For a caller that needs an answer of the workspace in the middle of an action. Fresh ones come from the cache. */
export function useHealthFetch() {
  const queryClient = useQueryClient()
  return useCallback(<T>(path: string) => queryClient.fetchQuery(healthQuery<T>(path)), [queryClient])
}

/** `silent` for a caller that says itself why it failed, next to what was pressed. */
export function useHealthAction({ silent = true }: { silent?: boolean } = {}) {
  return useApiMutation(
    ({ path, body = {}, method = 'POST' }: { path: string; body?: unknown; method?: string }) =>
      api<HealthOperation>(`/health${path}`, { method, body: JSON.stringify(body) }),
    {
      meta: { silent },
      // A deleted, unlinked or imported file changes the chapter counts Library and Home show.
      invalidates: ['health-workspace', 'needs-you', 'series', 'chapters', 'series-files', 'home'],
    },
  )
}

/** Takes checks out of the counts, the header's badge and Needs you, or shows them again. One request per way of hiding. */
export function useHideChecks({ silent = false }: { silent?: boolean } = {}) {
  return useApiMutation(
    (requests: HideRequest[]) =>
      Promise.all(requests.map((request) => apiPost<{ updated: number }>('/health/checks/hide', request))),
    { meta: { silent }, invalidates: ['health-workspace', 'needs-you'] },
  )
}

const OPTIONS_KEY = ['health-workspace', '/options']

/**
 * Takes only what changed. The card says why a save failed, so no toast does. `optimistic` for the
 * row that saves at once, not for the card's Save.
 */
export function useSaveHealthOptions({ optimistic = false }: { optimistic?: boolean } = {}) {
  const queryClient = useQueryClient()
  return useSaveSettingsRecord<HealthOptions>(
    OPTIONS_KEY,
    '/health/options',
    () => {
      void queryClient.invalidateQueries({ queryKey: NEEDS_YOU_KEY })
      // The options themselves hold what was just saved; refetching them could undo a later change.
      void queryClient.invalidateQueries({
        queryKey: ['health-workspace'],
        predicate: (query) => query.queryKey[1] !== OPTIONS_KEY[1],
      })
    },
    { optimistic, meta: { silent: true } },
  )
}
