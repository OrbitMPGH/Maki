import { keepPreviousData } from '@tanstack/react-query'
import { api } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export const STATUS_STALE_MS = 15_000

export interface HealthCheck {
  id: string; category: string; status: string; message: string; url?: string; checkedAt: string; acknowledged: boolean
}

export interface HealthFinding {
  id: number; fileId: number; version: string; kind: string; severity: string; message: string; state: string
}

export interface FileRef { id: number; version: string; relativePath: string }

export type UnlinkedCase = 'moved' | 'identical' | 'outside' | 'unrecognized' | 'noChapter' | 'rival' | 'import'
export type MoveEvidence = 'identical' | 'samePages' | 'likely' | 'nameOnly'

export interface DuplicateListCopy extends FileRef {
  kept: boolean; spare: boolean; missing: boolean; findings: HealthFinding[]
}

export interface DuplicateCopy extends FileRef {
  size: number; kept: boolean; spare: boolean; missing: boolean; rootPath?: string
  chapters: { id: number; title?: string; number?: number }[]
}

export interface HealthFile extends FileRef {
  rootFolderId: number; seriesId?: number; chapterFileId?: number; size: number
  contentHash?: string; status: string; analyzedAt?: string; findings: HealthFinding[]
  copies?: DuplicateListCopy[]; detail?: { case: UnlinkedCase; folder?: string | null } | null
}

export interface MoveRef {
  fileId: number; version: string; relativePath: string
  targetId: number; targetVersion: string; targetPath: string; evidence: MoveEvidence
}

export interface MissingSummary {
  total: number; weak: number; items: MoveRef[]
  rows: Record<string, { targetPath: string; evidence: MoveEvidence }>
  gone: { folder: string; count: number; items: FileRef[] }[]
}

export interface UnlinkedSummary {
  counts: { case: UnlinkedCase; count: number }[]
  outside: { folder: string; count: number }[]
  importable: { total: number; items: FileRef[] }
}

export interface HealthFilesPage {
  items: HealthFile[]; total: number
  spares?: { total: number; items: FileRef[] }; moves?: MissingSummary; cases?: UnlinkedSummary
}

export interface HealthScan {
  id: number; status: string; completed: number; total: number; verify: boolean; error?: string
}

export interface RunningItem {
  kind:
    | 'job' | 'enhance' | 'prepareAhead' | 'pageConversion' | 'creditScan'
    | 'watermarkScan' | 'downloads' | 'bulk' | 'sourceMatch'
  label?: string | null; startedAtUtc?: string | null; active?: number | null
  done?: number | null; total?: number | null; waiting?: number | null; detail?: string | null
  control?: 'stop' | 'pause' | 'resume' | null; stopId?: string | null
  phase?: 'learning' | 'searching' | 'holding' | null
}

export interface ScheduledJob {
  group: string; name: string; label: string; nextRunUtc: string | null; lastRunUtc: string | null
  intervalSeconds: number | null; running: boolean; paused: boolean; lastFailed: boolean; heavy: boolean
}

export interface RunningWork {
  process: { cpuPercent: number; memoryBytes: number; cores: number }; items: RunningItem[]
}

export interface HealthOverview {
  checks: HealthCheck[]; openFindings: number; files: number; scans: HealthScan[]
  roots: { id: number; path: string }[]
}

export interface Analysis {
  status: string; hash?: string; verified: boolean
  pages: { name: string; width: number; height: number }[]
  problems: { kind: string; severity: string; message: string }[]
}

export interface MatchChapter { id: number; number?: number; title?: string; hasFile: boolean }

export interface MatchCounterpart {
  chapterFileId: number; relativePath: string; size: number; sourceName: string
  healthFileId?: number; version?: string; status?: string; pages: number
  pixelHeight: number; contentHash?: string; chapterIds: number[]
}

export interface UnlinkedMatch {
  recognized: boolean; labelKind: 'chapter' | 'volume' | 'volumes' | 'unrecognized'
  number?: number; volumeEnd?: number; seriesId?: number; seriesTitle?: string
  chapters: MatchChapter[]; counterparts: MatchCounterpart[]
}

export interface FileDetail {
  file: HealthFile; analysis: Analysis; findings: HealthFinding[]
  chapters: { id: number; title?: string; number?: number; wanted: boolean }[]
  mappings: { id: number; sourceName: string; priority: number }[]
  match: UnlinkedMatch | null
  moved: {
    targetId: number; targetVersion: string; targetPath: string
    targetSize: number; targetPages: number; evidence: MoveEvidence
  } | null
  recordSize: number | null; recordPages: number | null
  copies: DuplicateCopy[]; relinkTo: { id: number; relativePath: string } | null
}

export interface HealthOperation {
  id: number; fileId: number; kind: string; status: string; version: string
  error?: string; createdAt: string; finishedAt?: string | null
  relativePath?: string | null; seriesId?: number | null; seriesTitle?: string | null; coverUrl?: string | null
}

export interface OperationGroup {
  key: string; kind: string; status: string; error?: string | null; count: number; rows: HealthOperation[]
}

export interface OperationDetail {
  operation: HealthOperation; file: HealthFile
  chapters: { id: number; title?: string; number?: number; wanted: boolean }[]
  relinkTo: { id: number; relativePath: string } | null
  candidates: { chapterId: number; analysis: Analysis }[]
  requiresReset: boolean; retryable: boolean
}

export interface SourceFailures {
  series: { id: number; seriesId: number; title: string; error: string; lastRefresh?: string }[]
  refreshing: boolean; done: number; total: number
}

export interface HealthOptions {
  warningPercent: number; errorPercent: number; warningGiB: number; errorGiB: number
  backupDays: number; timeZone: string | null; scanHour: number; automaticScanning: boolean; scanWorkers: number
}

type HealthPoll<T> = number | false | ((data: T | undefined) => number | false)

export function useHealthData<T>(path = '', enabled = true, poll: HealthPoll<T> = false, keepPrevious = false) {
  return useApiQuery<T>(['health-workspace', path], `/health${path}`, {
    enabled,
    placeholderData: keepPrevious ? keepPreviousData : undefined,
    staleTime: STATUS_STALE_MS,
    refetchInterval: typeof poll === 'function' ? (query) => poll(query.state.data as T | undefined) : poll,
    refetchIntervalInBackground: false,
  })
}

export function useHealthAction() {
  return useApiMutation(
    ({ path, body = {}, method = 'POST' }: { path: string; body?: unknown; method?: string }) =>
      api<HealthOperation>(`/health${path}`, { method, body: JSON.stringify(body) }),
    { meta: { silent: true }, invalidate: [['health-workspace'], ['health']] },
  )
}
