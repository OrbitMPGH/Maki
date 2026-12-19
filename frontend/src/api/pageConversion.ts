import { useEffect, useState } from 'react'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, apiBlob, apiPost, apiPut, qs } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { QualityTierName } from './upgrades'
import { jpegXlAccept } from '../lib/enhance/jpegXl'

export type PageConversionFormat = 'webp' | 'avif' | 'jxl'
export type PageConversionStop = 'smallest' | 'compact' | 'balanced' | 'high' | 'lossless'
export const PAGE_CONVERSION_STOPS: readonly PageConversionStop[] = ['smallest', 'compact', 'balanced', 'high', 'lossless']
export const DEFAULT_PAGE_CONVERSION_STOP: PageConversionStop = 'high'

export const DEFAULT_SPLIT_HEIGHT = 5000
export const MIN_SPLIT_HEIGHT = 1000
export const MAX_SPLIT_HEIGHT = 13000

export interface PageConversionSettings {
  format: PageConversionFormat | null
  stop: PageConversionStop
  pngLossless: boolean
  splitHeight?: number | null
  colourFormat?: PageConversionFormat | null
  colourStop?: PageConversionStop | null
}

export interface PageTarget {
  format: PageConversionFormat
  stop: PageConversionStop
}

export function colourTargetOf(value: {
  format?: PageConversionFormat | null
  stop: PageConversionStop | null
  colourFormat?: PageConversionFormat | null
  colourStop?: PageConversionStop | null
}): PageTarget | null {
  if (!value.colourStop) return null
  const colour: PageTarget = { format: value.colourFormat ?? 'webp', stop: value.colourStop }
  const grey = value.format && value.stop ? { format: value.format, stop: value.stop } : null
  return grey && sameTarget(colour, grey) ? null : colour
}

export function sameTarget(a: PageTarget, b: PageTarget): boolean {
  return a.stop === b.stop && (a.stop === 'lossless' || a.format === b.format)
}

export interface PageConversionSample {
  fileId: number; chapterId: number; seriesId: number; seriesTitle: string; chapterLabel: string
  page: number; pageCount: number; reason: 'greyscale' | 'colour' | 'heaviest' | 'custom' | 'tall'
  tier: string; fileSize: number
}

export interface PageConversionSamples { samples: PageConversionSample[] }

export interface PageConversionPassTotals {
  startedAtUtc: string; finishedAtUtc: string | null
  converted: number; unchanged: number; hardlinked: number; failed: number; savedBytes: number
}

export interface PageConversionStatus {
  settings: PageConversionSettings
  pass: {
    state: 'idle' | 'running' | 'paused'
    hold: 'lowDisk' | 'conversionOff' | 'settingsChanged' | null
    currentFile: string | null
    totals: PageConversionPassTotals | null
  }
  library: {
    convertedFiles: number; savedBytes: number; pendingFiles: number; queuedFiles: number
    trashBytes: number; trashFiles: number; trashDays: number; ruleCount: number; overrideSeries: number
  }
  parallel: { limit: number | null; default: number; max: number }
  jpegXlAvailable?: boolean
}

const key = ['page-conversion']

export function usePageConversion() {
  return useApiQuery<PageConversionStatus>(key, '/pageconversion', {
    refetchInterval: (q) =>
      q.state.data?.pass.state === 'running' ? 3000 : q.state.data?.library.queuedFiles ? 10_000 : false,
  })
}

export const useStartPageConversion = () =>
  useApiMutation(() => apiPost<PageConversionStatus>('/pageconversion/start'), { setQuery: key })

export const useSavePageConversionParallel = () =>
  useApiMutation((limit: number | null) => apiPut<PageConversionStatus>('/pageconversion/parallel', { limit }), {
    setQuery: key,
  })

export const usePausePageConversion = () =>
  useApiMutation(() => apiPost<PageConversionStatus>('/pageconversion/pause'), { setQuery: key })

export interface PageConversionConditions {
  tiers?: QualityTierName[]
  sources?: string[]
  formats?: string[]
  seriesTypes?: string[]
  tags?: string[]
  bppUnder?: number; bppOver?: number; sizeOverBytes?: number; sizeUnderBytes?: number
}

export interface PageConversionRule {
  id?: number | null
  name: string
  conditions: PageConversionConditions
  action: 'skip' | 'convert'
  stop: PageConversionStop | null
  format?: PageConversionFormat | null
  colourFormat?: PageConversionFormat | null
  colourStop?: PageConversionStop | null
}

export interface PageConversionRules { rules: PageConversionRule[] }
export interface PageConversionScopeRequest extends PageConversionSettings { rules: PageConversionRule[] }
export interface ScopeBucket { files: number; bytes: number }

export interface PageConversionScope {
  rules: ScopeBucket[]; default: ScopeBucket; overrides: ScopeBucket
  alreadyCompact: ScopeBucket; convertedEarlier: ScopeBucket
}

export const MAX_PAGE_CONVERSION_RULES = 50
const rulesKey = [...key, 'rules']

export const usePageConversionRules = () => useApiQuery<PageConversionRules>(rulesKey, '/pageconversion/rules')

export function useSavePageConversionPlan() {
  return useApiMutation(
    (plan: { settings: PageConversionSettings; rules: PageConversionRule[] }) =>
      apiPut<PageConversionStatus>('/pageconversion/plan', plan),
    { setQuery: key, onSuccess: (_s, _p, qc) => void qc.invalidateQueries({ queryKey: rulesKey, exact: true }) },
  )
}

export type PageConversionScopeResult = PageConversionScope & { ruleKeys: string[] }

export function usePageConversionScope(request: PageConversionScopeRequest | null, ruleKeys: readonly string[]) {
  const body = JSON.stringify(request)
  return useQuery({
    queryKey: [...key, 'scope', body, ruleKeys.join(',')],
    queryFn: async (): Promise<PageConversionScopeResult> => ({
      ...(await api<PageConversionScope>('/pageconversion/scope', { method: 'POST', body })),
      ruleKeys: [...ruleKeys],
    }),
    enabled: request !== null,
    placeholderData: keepPreviousData,
    staleTime: 30_000,
    gcTime: 60_000,
    retry: false,
    meta: { silent: true },
  })
}

export const usePageConversionSamples = () =>
  useApiQuery<PageConversionSamples>([...key, 'samples'], '/pageconversion/samples', { staleTime: 5 * 60_000 })

export type SampleKind = 'greyscale' | 'colour'
export interface RowSamplesRequest { plan: PageConversionScopeRequest; row: number; kind: SampleKind }

export function useRowSamples(request: RowSamplesRequest | null) {
  const body = JSON.stringify(request)
  return useQuery({
    queryKey: [...key, 'samples', 'row', body],
    queryFn: () => api<PageConversionSamples>('/pageconversion/samples/row', { method: 'POST', body }),
    enabled: request !== null,
    staleTime: 5 * 60_000,
    retry: false,
    meta: { silent: true },
  })
}

export const usePageConversionSample = (fileId: number | null) =>
  useApiQuery<PageConversionSample>([...key, 'samples', fileId], `/pageconversion/samples/${fileId}`, {
    enabled: fileId !== null,
    retry: false,
    meta: { silent: true },
  })

export interface PageSplitPreview { sample: PageConversionSample; width: number; height: number; cuts: number[] }

export const usePageSplitPreview = (height: number | null) =>
  useApiQuery<PageSplitPreview>([...key, 'split', height], `/pageconversion/split?height=${height}`, {
    enabled: height !== null,
    placeholderData: keepPreviousData,
    staleTime: 5 * 60_000,
    retry: false,
    meta: { silent: true },
  })

export interface PreviewRequest {
  fileId: number; page: number; format: PageConversionFormat; stop: PageConversionStop; pngLossless: boolean
  colour?: PageTarget | null; original?: boolean
}

export interface PreviewPage {
  url: string; originalBytes: number; encodedBytes: number; kept: boolean; keptReason: string | null; colour: boolean
}

function previewPath(r: PreviewRequest): string {
  const base = `/pageconversion/preview/${r.fileId}/${r.page}`
  if (r.original) return `${base}?original=true`
  return `${base}${qs({
    format: r.format,
    stop: r.stop,
    pngLossless: r.pngLossless,
    colourFormat: r.colour?.format,
    colourStop: r.colour?.stop,
  })}`
}

const previewKey = (r: PreviewRequest | null) =>
  [...key, 'preview', r?.fileId ?? 0, r?.page ?? 0, r ? previewPath(r) : '']

async function fetchPreview(request: PreviewRequest) {
  // Without it a JPEG XL preview comes back as WebP made from it, which would show JPEG XL worse than it is.
  const { blob, headers } = await apiBlob(previewPath(request), { headers: await jpegXlAccept() })
  return {
    blob,
    originalBytes: Number(headers.get('X-Maki-Original-Bytes') ?? blob.size),
    encodedBytes: Number(headers.get('X-Maki-Encoded-Bytes') ?? blob.size),
    kept: headers.get('X-Maki-Kept') === '1',
    keptReason: headers.get('X-Maki-Kept-Reason'),
    colour: headers.get('X-Maki-Colour') === '1',
  }
}

const previewQueryOpts = { staleTime: Infinity, gcTime: 60_000, retry: false, meta: { silent: true } } as const

export function usePreviewSize(request: PreviewRequest | null) {
  return useQuery({
    queryKey: previewKey(request),
    queryFn: () => fetchPreview(request!),
    enabled: request !== null,
    select: (answer) => (answer.kept ? null : answer.encodedBytes),
    ...previewQueryOpts,
  })
}

export function usePreviewPage(request: PreviewRequest | null) {
  const query = useQuery({
    queryKey: previewKey(request),
    queryFn: () => fetchPreview(request!),
    enabled: request !== null,
    // Keep the old image only across format/stop changes on the same page so wipes never overlay two pages.
    placeholderData: (prev, prevQuery) =>
      prevQuery?.queryKey[2] === request?.fileId && prevQuery?.queryKey[3] === request?.page ? prev : undefined,
    ...previewQueryOpts,
  })

  const answer = query.data
  const [data, setData] = useState<PreviewPage | undefined>(undefined)
  useEffect(() => {
    if (!answer) {
      setData(undefined)
      return
    }
    const { blob, ...meta } = answer
    const url = URL.createObjectURL(blob)
    setData({ url, ...meta })
    return () => URL.revokeObjectURL(url)
  }, [answer])

  return {
    data,
    isFetching: query.isFetching,
    isPlaceholder: query.isPlaceholderData,
    isError: query.isError,
    error: query.error,
    refetch: query.refetch,
  }
}

interface EstimateMetrics {
  files: number; bytes: number
  expected: number; expectedLow: number; expectedHigh: number
  seconds: number; secondsLow: number; secondsHigh: number
}

export interface EstimateBucket extends EstimateMetrics {
  skip: boolean; sampledFiles: number; hardlinkedBytes: number
}

export interface EstimateTotal extends EstimateMetrics { sampled: boolean }

export interface EstimatePassedOver {
  hardlinkedFiles: number; hardlinkedBytes: number; cleanupDue: number; alreadyCompact: number
  downloadInFlight: number; pendingImport: number; skippedByRule: number; skippedByRuleBytes: number
  neverSeries: number; neverFiles: number; neverBytes: number; undone: number
  alreadyChecked: number; alreadyCheckedBytes: number
}

export interface EstimateConvertedEarlier { checkedWith: string; files: number; savedBytes: number }

export interface EstimateResult {
  rules: EstimateBucket[]; default: EstimateBucket; overrides: EstimateBucket
  passedOver: EstimatePassedOver; convertedEarlier: EstimateConvertedEarlier[]
  convertedWithOriginalInTrash: number; msPerMegapixel: number; total: EstimateTotal
}

export type EstimateState = 'idle' | 'running' | 'done' | 'failed' | 'cancelled'

export interface PageConversionEstimate {
  state: EstimateState; done: number; total: number; result: EstimateResult | null
  error: string | null; startedAtUtc: string | null; finishedAtUtc: string | null; planHash: string | null
}

export interface PageConversionPlanRequest { settings: PageConversionSettings; rules: PageConversionRule[] }

const estimateKey = [...key, 'estimate']
const estimateMarkKey = [...estimateKey, 'mark']

export function usePageConversionEstimate() {
  return useApiQuery<PageConversionEstimate>(estimateKey, '/pageconversion/estimate', {
    refetchInterval: (q) => (q.state.data?.state === 'running' ? 2000 : false),
    retry: false,
  })
}

export interface EstimateRequestMark { requestKey: string; planHash: string | null }

/** The request as the server tells plans apart: rule names and ids do not change what an estimate says. */
export function estimateRequestKey(plan: PageConversionPlanRequest): string {
  return JSON.stringify({
    settings: plan.settings,
    rules: plan.rules.map((r) => ({
      conditions: r.conditions,
      action: r.action,
      stop: r.stop,
      format: r.format ?? null,
      colourFormat: r.colourFormat ?? null,
      colourStop: r.colourStop ?? null,
    })),
  })
}

export const useEstimateMark = () =>
  useQuery({
    queryKey: estimateMarkKey,
    queryFn: () => null as EstimateRequestMark | null,
    enabled: false,
    staleTime: Infinity,
    gcTime: Infinity,
  })

export function useStartPageConversionEstimate() {
  const qc = useQueryClient()
  return useApiMutation((plan: PageConversionPlanRequest) => apiPost<PageConversionEstimate>('/pageconversion/estimate', plan), {
    setQuery: estimateKey,
    onMutate: () => qc.cancelQueries({ queryKey: estimateKey }),
    onSuccess: (estimate, plan) => {
      qc.setQueryData<EstimateRequestMark>(estimateMarkKey, {
        requestKey: estimateRequestKey(plan),
        planHash: estimate.planHash,
      })
    },
  })
}

export interface SeriesConversion {
  convertedFiles: number; savedBytes: number; restorableFiles: number; restorableBytes: number; checkedWith: string[]
}

export interface UndoConversionRequest { setNever: boolean; convertAgain: boolean }
export interface UndoConversionResult { restored: number; skipped: number; reasons: string[] }

export const seriesConversionKey = (seriesId: number) => [...key, 'series', seriesId]

export const useSeriesConversion = (seriesId: number, enabled = true) =>
  useApiQuery<SeriesConversion>(seriesConversionKey(seriesId), `/series/${seriesId}/pageconversion/history`, {
    enabled,
    retry: false,
    meta: { silent: true },
  })

export function useUndoSeriesConversion() {
  return useApiMutation(
    ({ seriesId, ...request }: UndoConversionRequest & { seriesId: number }) =>
      apiPost<UndoConversionResult>(`/series/${seriesId}/pageconversion/undo`, request),
    {
      invalidate: (_r, { seriesId }) => [['series'], ['chapters'], seriesConversionKey(seriesId)],
      onSuccess: (_r, _v, qc) => void qc.invalidateQueries({ queryKey: key, exact: true }),
    },
  )
}
