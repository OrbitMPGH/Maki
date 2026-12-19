import { ApiError, api, apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export type Section = Record<string, unknown>

export type CustomSourceDefinition = Record<string, unknown> & {
  id?: string; name?: string; baseUrl?: string; language?: string; kind?: string
  content?: string[]; rating?: string; flareSolverr?: boolean; minIntervalMs?: number
  engine?: string | null; engineOptions?: { seriesPath?: string; chapterList?: string } | null
  series?: Section & { url?: string }; chapters?: Section; pages?: Section
  search?: Section | null; catalogue?: Section | null
  sample?: { seriesUrl?: string; chapterUrl?: string; query?: string | null }
}

/** Strips nulls/undefined from server responses so exported JSON stays concise. */
export function compact<T>(value: T): T {
  if (Array.isArray(value)) return value.map(compact) as T
  if (value && typeof value === 'object') {
    return Object.fromEntries(
      Object.entries(value as Record<string, unknown>)
        .filter(([, v]) => v !== null && v !== undefined)
        .map(([k, v]) => [k, compact(v)]),
    ) as T
  }
  return value
}

export interface CustomSourceEntry {
  id: string | null; sourceName: string | null; name: string | null; valid: boolean
  problem: string | null; linkedSeries: number; definition: CustomSourceDefinition
}

export interface CustomSourceProblem { code: string; error: string }
export type CustomSourceStepName = 'search' | 'series' | 'chapters' | 'pages' | 'image'

export interface CustomSourceTestStep {
  name: CustomSourceStepName; status: 'ok' | 'failed' | 'skipped'
  error: string | null; detail: Record<string, unknown> | null
}

export interface CustomSourceTestReport { passed: boolean; steps: CustomSourceTestStep[] }
export type IdentityReason = 'language' | 'host' | 'chapters' | 'imageHosts' | 'unverified'

export interface IdentityChange {
  code: 'error.customSource.identityChange'; error: string; reasons: IdentityReason[]
  linkedSeries: number; changes: { before: string | null; after: string | null }[]
}

const listKey = ['custom-sources'] as const
const repositoriesKey = ['custom-sources', 'repositories'] as const
const SOURCE_KEYS = [listKey, ['sources'], ['settings', 'sources']] as const
const REPO_KEYS = [...SOURCE_KEYS, repositoriesKey] as const

export const useCustomSources = (enabled = true) =>
  useApiQuery<CustomSourceEntry[]>(listKey, '/custom-sources', { enabled })

function badRequestArray<T>(error: unknown, field: string): T[] | null {
  if (!(error instanceof ApiError) || error.status !== 400) return null
  const arr = (error.payload as Record<string, unknown> | null)?.[field]
  return Array.isArray(arr) ? (arr as T[]) : null
}

export const problemsOf = (error: unknown) => badRequestArray<CustomSourceProblem>(error, 'problems')
export const failedStepsOf = (error: unknown) => badRequestArray<CustomSourceTestStep>(error, 'steps')

export function identityChangeOf(error: unknown): IdentityChange | null {
  if (!(error instanceof ApiError) || error.status !== 409) return null
  const payload = error.payload as IdentityChange | null
  return payload?.code === 'error.customSource.identityChange' ? payload : null
}

export const useTestCustomSource = () =>
  useApiMutation((definition: CustomSourceDefinition) =>
    apiPost<CustomSourceTestReport>('/custom-sources/test', definition),
  )

type SourceSaveResult = { created: boolean; sourceName: string }
const confirmQs = (confirm: boolean) => (confirm ? '?confirm=true' : '')

export const useSaveCustomSource = () =>
  useApiMutation(
    ({ definition, confirm }: { definition: CustomSourceDefinition; confirm: boolean }) =>
      apiPut<SourceSaveResult>(`/custom-sources/${encodeURIComponent(definition.id ?? '')}${confirmQs(confirm)}`, definition),
    { invalidate: SOURCE_KEYS },
  )

export const useDeleteCustomSource = () =>
  useApiMutation((id: string) => apiDelete(`/custom-sources/${encodeURIComponent(id)}`), { invalidate: SOURCE_KEYS })

export const fetchCustomSourceExport = (id: string) =>
  api<CustomSourceDefinition>(`/custom-sources/${encodeURIComponent(id)}`)

export interface ProbeChapterRow {
  id: string | null; text: string | null; number: number | null; date: string | null; link: string | null
}

export interface ProbeChapterGuess {
  chapters: Section; count: number; numbered: number; fromSample: boolean; rows: ProbeChapterRow[]
}

export interface ProbeSiteResult {
  draft: CustomSourceDefinition; viaFlareSolverr: boolean; title: string | null; seriesId: string
  engine: { engine: string; options: { seriesPath: string; chapterList: string } } | null
  chapters: ProbeChapterGuess[]
  pages: {
    pages: Section; count: number; preview: string[]
    image: { ok: boolean; format: string | null; bytes: number; error: string | null }
  } | null
  chapterError: string | null
  hostTaken: { name: string; displayName: string; custom: string | null } | null
}

export interface ProbeSearchResult {
  search: Section | null; catalogue: Section | null; results: number; titles: string[]
  tried: { url: string; found: boolean; error: string | null }[]
}

export const useProbeSite = () =>
  useApiMutation((body: { seriesUrl: string; chapterUrl: string | null }) =>
    apiPost<ProbeSiteResult>('/custom-sources/probe', body),
  )

export const useProbeSearch = () =>
  useApiMutation((body: { baseUrl: string; seriesTemplate: string; seriesUrl: string; query: string }) =>
    apiPost<ProbeSearchResult>('/custom-sources/probe/search', body),
  )

export type RepositoryEntryState = 'available' | 'installed' | 'updateAvailable' | 'detached' | 'idTaken' | 'needsNewerMaki'

export interface CustomRepositoryEntry {
  id: string; name: string; language: string; version: number
  state: RepositoryEntryState; installedVersion: number | null
}

export interface CustomRepository {
  url: string; name: string; autoUpdate: boolean; secure: boolean
  lastCheckedUtc: string | null; lastError: string | null; definitions: CustomRepositoryEntry[]
}

export interface CustomSourceUpdatePreview {
  id: string; fromVersion: number; toVersion: number
  current: Record<string, unknown>; next: Record<string, unknown>; changedFields: string[]
}

export const useCustomRepositories = (enabled = true) =>
  useApiQuery<CustomRepository[]>(repositoriesKey, '/custom-sources/repositories', { enabled })

const useRepositoryMutation = <T, R>(fn: (body: T) => Promise<R>) => useApiMutation(fn, { invalidate: REPO_KEYS })

export const useAddRepository = () =>
  useRepositoryMutation((url: string) => apiPost<CustomRepository>('/custom-sources/repositories', { url }))
export const useRemoveRepository = () =>
  useRepositoryMutation((url: string) =>
    apiDelete<{ detached: number }>(`/custom-sources/repositories?url=${encodeURIComponent(url)}`),
  )
export const useSetRepositoryAutoUpdate = () =>
  useRepositoryMutation((body: { url: string; autoUpdate: boolean }) =>
    apiPut<void>('/custom-sources/repositories/autoupdate', body),
  )
export const useRefreshRepositories = () =>
  useRepositoryMutation((url: string | null) =>
    apiPost<CustomRepository[]>('/custom-sources/repositories/refresh', { url }),
  )
export const useInstallFromRepository = () =>
  useRepositoryMutation(({ url, id, confirm }: { url: string; id: string; confirm: boolean }) =>
    apiPost<SourceSaveResult>(`/custom-sources/repositories/install${confirmQs(confirm)}`, { url, id }),
  )
export const useApplyCustomSourceUpdate = () =>
  useRepositoryMutation(({ id, confirm }: { id: string; confirm: boolean }) =>
    apiPost<SourceSaveResult>(`/custom-sources/${encodeURIComponent(id)}/update${confirmQs(confirm)}`),
  )
export const useRevertCustomSource = () =>
  useRepositoryMutation(({ id, confirm }: { id: string; confirm: boolean }) =>
    apiPost<SourceSaveResult>(`/custom-sources/${encodeURIComponent(id)}/revert${confirmQs(confirm)}`),
  )

export const useCustomSourceUpdatePreview = (id: string | null) =>
  useApiQuery<CustomSourceUpdatePreview>(
    ['custom-sources', 'update', id],
    `/custom-sources/${encodeURIComponent(id ?? '')}/update`,
    { enabled: id !== null, retry: false },
  )
