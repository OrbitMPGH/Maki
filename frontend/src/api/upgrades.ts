import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { i18n } from '@lingui/core'
import { msg, plural, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { api, apiDelete, apiPost, apiPut, ApiError, qs } from './client'
import { invalidateAll, useApiMutation, useApiQuery } from './queryHelpers'
import { useSaveSettingsRecord } from './settingsRecord'
import type { ChapterFileQualityDto } from './types'
import type { SourceOrderMode } from './hooks'

export type QualityTierName = 'unknown' | 'aggregator' | 'scanlator' | 'official' | 'volume'
export const QUALITY_TIERS: QualityTierName[] = ['unknown', 'aggregator', 'scanlator', 'official', 'volume']
export const QUALITY_TIER_LABELS: Record<QualityTierName, MessageDescriptor> = {
  unknown: msg`Unknown`,
  aggregator: msg`Aggregator`,
  scanlator: msg`Scanlator`,
  official: msg`Official`,
  volume: msg`Volume`,
}

export const QUALITY_TIER_COLOR: Record<QualityTierName, string> = {
  unknown: 'var(--neutral)',
  aggregator: 'var(--q-aggregator)',
  scanlator: 'var(--q-scanlator)',
  official: 'var(--q-official)',
  volume: 'var(--volume)',
}

export interface ProfileTierDto { tier: QualityTierName; allowed: boolean; grouped: boolean }
export interface FormatScoreDto { formatId: number; score: number }

export interface UpgradeProfileDto {
  id: number
  name: string
  description: string | null
  tiers: ProfileTierDto[]
  cutoff: QualityTierName
  upgradesEnabled: boolean
  minScoreDelta: number
  maxTierScoreDrop: number | null
  upgradeUntilScore: number
  formatScores: FormatScoreDto[]
  resolutionWeight: number
  compressionWeight: number
  pageTolerancePercent: number
  allowReplacingUnknown: boolean
  version: number
  seriesCount: number
}

export type UpgradeProfileInput = Omit<UpgradeProfileDto, 'id' | 'version' | 'seriesCount'>
export type FormatConditionType =
  | 'sourceIs' | 'sourceKindIs' | 'groupMatches' | 'releaseNameMatches'
  | 'minWidth' | 'imageFormatIs' | 'minBytesPerPage' | 'minPages' | 'languageIs'

export const FORMAT_CONDITION_TYPES: FormatConditionType[] = [
  'sourceIs', 'sourceKindIs', 'groupMatches', 'releaseNameMatches',
  'minWidth', 'imageFormatIs', 'minBytesPerPage', 'minPages', 'languageIs',
]

export const FORMAT_CONDITION_TYPE_LABELS: Record<FormatConditionType, MessageDescriptor> = {
  sourceIs: msg`Source is`,
  sourceKindIs: msg`Source kind is`,
  groupMatches: msg`Group matches (regex)`,
  releaseNameMatches: msg`Release name matches (regex)`,
  minWidth: msg`Minimum width (px)`,
  imageFormatIs: msg`Image format is`,
  minBytesPerPage: msg`Minimum bytes per page`,
  minPages: msg`Minimum pages`,
  languageIs: msg`Language is`,
}

export type SourceKindName = 'aggregator' | 'scanlator' | 'official'
export const SOURCE_KINDS: SourceKindName[] = ['aggregator', 'scanlator', 'official']
export const SOURCE_KIND_LABELS: Record<SourceKindName, MessageDescriptor> = {
  aggregator: msg`Aggregator`,
  scanlator: msg`Scanlator`,
  official: msg`Official`,
}

export type ImageFormatName = 'jpg' | 'png' | 'webp' | 'avif' | 'mixed'
export const IMAGE_FORMATS: ImageFormatName[] = ['jpg', 'png', 'webp', 'avif', 'mixed']

export interface FormatConditionDto {
  type: FormatConditionType
  value: string
  required: boolean
  negate: boolean
}

export interface QualityFormatDto {
  id: number
  name: string
  conditions: FormatConditionDto[]
  version: number
  profileCount: number
}

export type QualityFormatInput = Omit<QualityFormatDto, 'id' | 'version' | 'profileCount'>

export interface CutoffUnmetRowDto {
  seriesId: number
  seriesTitle: string
  chapterId: number
  chapterNumber: number | null
  chapterTitle: string | null
  fileId: number
  fileName: string
  quality: ChapterFileQualityDto
  profileId: number
  profileName: string
  cutoff: QualityTierName
  seriesCoverUrl: string | null
}

export interface CutoffUnmetPageDto {
  rows: CutoffUnmetRowDto[]
  total: number
  page: number
  pageSize: number
}

export interface UpgradesSummaryDto {
  profilesConfigured: boolean
  trashBytes: number
  trashFiles: number
  lastScanDate: string | null
  scanRunning: boolean
  pendingProposals: number
  lastVolumeSearchDate: string | null
}

export interface UpgradeSettings {
  enabled: boolean
  defaultProfileId: number | null
  scanHour: number
  maxPerDay: number
  maxProbesPerRun: number
  quietPeriodDays: number
  trashRetentionDays: number
  scanIncognito: boolean
  volumeSearch: boolean
  torrentAutoGrabMaxBytes: number
  volumeMissingTolerance: number
  volumeSearchesPerRun: number
  proposalExpiryDays: number
  autoApprove: boolean
  autoApproveMaxBytes: number
  missingSearch: boolean
  torrentMinSeeders: number
  unreadOnly: boolean
}

export interface QualitySnapshotDto {
  tier: QualityTierName
  sourceName: string | null
  group: string | null
  pageCount: number | null
  medianWidth: number | null
  medianHeight: number | null
  imageFormat: string | null
  sizeBytes: number | null
  score: number
}

export type UpgradeOutcome = 'pending' | 'applied' | 'parked' | 'rejected'

export interface UpgradeQueueInfoDto {
  outcome: UpgradeOutcome
  reason: string | null
  before: QualitySnapshotDto | null
  predicted: QualitySnapshotDto | null
  after: QualitySnapshotDto | null
  historyId: number | null
  historyGroupId: string | null
  replacedFiles?: number
  reverted: boolean
  trashAvailable: boolean
  force: boolean
}

export interface UpgradeHistoryRowDto {
  id: number
  seriesId: number
  seriesTitle: string
  chapterId: number
  chapterNumber: number | null
  chapterTitle: string | null
  fileId: number
  fileName: string
  before: QualitySnapshotDto
  after: QualitySnapshotDto
  profileName: string
  trashBytes: number
  trashAvailable: boolean
  createdAt: string
  revertedAt: string | null
  groupId: string | null
  groupSize: number
  seriesCoverUrl: string | null
}

export interface UpgradeHistoryPageDto {
  rows: UpgradeHistoryRowDto[]
  total: number
  page: number
  pageSize: number
}

export interface UpgradeCandidateOutcomeDto {
  mappingId: number
  sourceName: string
  sourceChapterId: string
  reason: string
  probed: boolean
  pageCount: number | null
  medianWidth: number | null
  score: number | null
}

export interface UpgradeScanResultDto {
  seriesScanned: number
  chaptersChecked: number
  candidatesProbed: number
  enqueued: number
  skipped: Record<string, number>
  candidates: UpgradeCandidateOutcomeDto[]
  queuedFromMappingId: number | null
}

export type UpgradeReasonCode =
  | 'tier_not_allowed' | 'score_not_higher' | 'estimate_not_higher' | 'fewer_pages'
  | 'unmeasurable' | 'quiet_period' | 'probe_failed' | 'source_cooldown'
  | 'enqueued' | 'upgrade_rejected' | 'reverted_by_user' | 'repeated_failure' | 'removal_scheduled'

export type UpgradeSkipReasonCode =
  | 'unmeasured' | 'trusted' | 'cutoff_met' | 'shared_file' | 'same_copy'
  | 'queued' | 'memoised' | 'probe_budget' | 'daily_cap' | 'unsupported_file'
  | 'no_other_source' | 'already_read' | 'no_profile' | 'upgrades_disabled' | 'incognito'

export const UPGRADE_REASON_LABELS: Record<UpgradeReasonCode | UpgradeSkipReasonCode, MessageDescriptor> = {
  tier_not_allowed: msg`That source's tier isn't allowed by the profile`,
  score_not_higher: msg`Didn't score higher than the current file`,
  estimate_not_higher: msg`Not sampled: this source's recent chapters wouldn't score higher`,
  fewer_pages: msg`Has fewer pages than the current file`,
  unmeasurable: msg`Couldn't be measured`,
  quiet_period: msg`This chapter was added or upgraded too recently`,
  probe_failed: msg`The sample download failed`,
  source_cooldown: msg`That source is rate-limited right now`,
  enqueued: msg`Queued for download`,
  upgrade_rejected: msg`Rejected after downloading the full chapter`,
  reverted_by_user: msg`Reverted by a user`,
  repeated_failure: msg`Its download failed too many times`,
  removal_scheduled: msg`Read file cleanup is going to delete this file`,
  unmeasured: msg`Not measured yet`,
  trusted: msg`Protected from upgrades`,
  cutoff_met: msg`Already meets the cutoff`,
  shared_file: msg`Shares a file with another chapter`,
  same_copy: msg`Same copy as the file on disk`,
  queued: msg`Already queued`,
  memoised: msg`Already checked recently`,
  no_other_source: msg`No other source lists it`,
  probe_budget: msg`Ran out of probes for this run`,
  daily_cap: msg`Daily upgrade cap reached`,
  unsupported_file: msg`Unsupported file type`,
  already_read: msg`Everyone reading the series has finished it`,
  no_profile: msg`No quality profile`,
  upgrades_disabled: msg`Upgrades are off for this profile`,
  incognito: msg`Incognito series are excluded`,
}

export function upgradeReasonLabel(renderLabel: (m: MessageDescriptor) => string, code: string): string {
  return renderLabel(UPGRADE_REASON_LABELS[code as UpgradeReasonCode | UpgradeSkipReasonCode] ?? code)
}

export function scanReasonSummary(
  renderLabel: (m: MessageDescriptor) => string,
  skipped: Record<string, number> | null | undefined,
): string {
  return Object.entries(skipped ?? {})
    .filter(([, count]) => count > 0)
    .sort(([, a], [, b]) => b - a)
    .map(([code, count]) => `${upgradeReasonLabel(renderLabel, code)} (${i18n.number(count)})`)
    .join(', ')
}

export interface NumberRangeDto { start: number; end: number }

export interface ReleaseSpanDto {
  volumeStart: number | null
  volumeEnd: number | null
  chapters: NumberRangeDto[]
  wholeSeries: boolean
}

export interface TorrentProposalDto {
  id: number
  seriesId: number
  seriesTitle: string
  title: string
  indexer: string
  sizeBytes: number
  span: ReleaseSpanDto
  reasons: string[]
  upgradeCount: number
  alreadyMetCount: number
  skippedCount: number
  missingCount: number
  unknownCount: number
  score: number
  tier: QualityTierName
  status: string
  createdAtUtc: string
  resolvedAtUtc: string | null
  queueItemId: number | null
  seriesCoverUrl: string | null
}

export type SpanVerdictName = 'ignore' | 'proposal' | 'autoGrab'

export interface ReleaseParsedDto {
  span: ReleaseSpanDto
  tier: QualityTierName
  score: number
  verdict: SpanVerdictName
  reasons: string[]
  upgradeCount: number
  alreadyMetCount: number
  missingCount: number
  titleMatched: boolean
  rivalTitle: string | null
}

export interface SeriesVolumeSearchResultDto {
  searched: boolean
  resultCount: number
  grabbed: number | null
  proposalId: number | null
  reason: string | null
}

export const PROPOSAL_REASON_LABELS: Record<string, MessageDescriptor> = {
  adds_missing_chapters: msg`Adds chapters you don't have yet`,
  over_budget: msg`Larger than the auto-grab size limit`,
  volume_span_unknown: msg`Its volumes aren't mapped to your chapters yet`,
  unknown_chapters: msg`Covers chapters Maki doesn't know about`,
  title_uncertain: msg`The title might be a different series`,
  title_related_series: msg`The title names a related series, not this one`,
  nothing_to_upgrade: msg`Nothing in it beats what you have`,
  no_span: msg`No volume or chapter range in the title`,
  no_profile: msg`No quality profile`,
  whole_series_pack: msg`Whole-series pack, needs your call`,
  language_mismatch: msg`Written in a different language from your files`,
  language_unknown: msg`The title doesn't say it's Japanese, needs your call`,
  language_mixed: msg`Your files are in more than one language, needs your call`,
  trailing_number: msg`Release number may be a sequel, not a chapter`,
  upgrades_disabled: msg`Automatic upgrades are off, needs your call`,
  markers_off: msg`Uses volume or chapter words from a language that is off in Settings > Library > File name parsing`,
}

export function proposalReasonLabel(renderLabel: (m: MessageDescriptor) => string, code: string): string {
  return renderLabel(PROPOSAL_REASON_LABELS[code] ?? code)
}

export type SpanVerdictKey = SpanVerdictName | 'titleUncertain'
export const SPAN_VERDICT_LABELS: Record<SpanVerdictKey, MessageDescriptor> = {
  autoGrab: msg`Auto-grab`,
  proposal: msg`Proposal`,
  ignore: msg`Not an upgrade`,
  titleUncertain: msg`Title uncertain`,
}

export const SPAN_VERDICT_COLOR: Record<SpanVerdictKey, string> = {
  autoGrab: 'var(--ok)',
  proposal: 'var(--warn)',
  ignore: 'var(--neutral)',
  titleUncertain: 'var(--warn)',
}

export const spanVerdictKey = (parsed: ReleaseParsedDto): SpanVerdictKey =>
  parsed.verdict === 'ignore' && !parsed.titleMatched ? 'titleUncertain' : parsed.verdict

const numberRangeText = (start: number, end: number): string =>
  start === end ? String(start) : now`${start} to ${end}`

export function releaseSpanText(span: ReleaseSpanDto): string | null {
  const { volumeStart, volumeEnd } = span
  const parts: string[] = []
  if (volumeStart != null && volumeEnd != null) {
    const range = numberRangeText(volumeStart, volumeEnd)
    parts.push(volumeStart === volumeEnd ? now`Volume ${range}` : now`Volumes ${range}`)
  }
  if (span.chapters.length > 0) {
    const ranges = span.chapters.map((c) => numberRangeText(c.start, c.end)).join(', ')
    const single = span.chapters.length === 1 && span.chapters[0].start === span.chapters[0].end
    parts.push(single ? now`chapter ${ranges}` : now`chapters ${ranges}`)
  }
  if (parts.length === 0) return span.wholeSeries ? now`Whole series` : null
  if (parts.length === 1) return parts[0]
  const [volumesText, chaptersText] = parts
  return now`${volumesText} + ${chaptersText}`
}

export function proposalCountsText(counts: {
  upgradeCount: number
  alreadyMetCount: number
  missingCount: number
}): string {
  const { upgradeCount, alreadyMetCount, missingCount } = counts
  const parts = [plural(upgradeCount, { one: 'Replaces # file', other: 'Replaces # files' })]
  if (missingCount > 0) {
    parts.push(
      plural(missingCount, { one: "adds # chapter you don't have", other: "adds # chapters you don't have" }),
    )
  }
  if (alreadyMetCount > 0) parts.push(now`${alreadyMetCount} already at cutoff`)
  return typeof Intl.ListFormat === 'function'
    ? new Intl.ListFormat(i18n.locale || undefined).format(parts)
    : parts.join(', ')
}

const NOT_ELIGIBLE_LABELS: Record<string, MessageDescriptor> = {
  not_eligible_disabled: msg`Volume search is turned off`,
  not_eligible_no_profile: msg`This series has no quality profile`,
  not_eligible_cutoff: msg`This series' profile doesn't aim for volume releases`,
  not_eligible_nothing_below_cutoff: msg`Every file already meets the cutoff`,
  not_eligible_pending_proposal: msg`A proposal is already waiting for this series`,
  not_eligible_incognito: msg`Incognito series are excluded`,
  not_eligible_no_indexer: msg`No indexer is configured`,
  not_eligible_no_prowlarr: msg`No indexer is configured`,
  not_eligible_not_found: msg`Series not found`,
  not_eligible_recent: msg`This series was searched in the last week`,
  not_eligible_profile_disabled: msg`Upgrades are turned off in this series' profile`,
}

export function volumeSearchResultText(
  renderLabel: (m: MessageDescriptor) => string,
  result: SeriesVolumeSearchResultDto,
): string {
  if (result.grabbed != null) return now`Queued a volume release`
  if (result.proposalId != null) return now`Proposal created`
  if (result.reason === 'search_failed') return now`Indexer search failed`
  if (result.reason === 'grab_failed') return now`Could not queue the release`
  if (!result.searched) {
    const label = result.reason ? NOT_ELIGIBLE_LABELS[result.reason] : undefined
    return label ? renderLabel(label) : now`This series isn't eligible for a volume search`
  }
  return result.resultCount === 0 ? now`No releases found` : now`Nothing worth grabbing in the results`
}

export interface SourceQualityDto {
  mappingId: number
  samples: number
  medianWidth: number
  bitsPerPixel: number
  imageFormat: string | null
  latestUtc: string
  reliable: boolean
  resolutionPoints: number | null
  compressionPoints: number | null
}

export interface SourceOrderDto {
  seriesMode: SourceOrderMode | null
  defaultMode: SourceOrderMode
  mode: SourceOrderMode
  order: number[]
  sources: SourceQualityDto[]
  scout: ScoutSnapshot | null
  qualityOrder: number[]
  tiers: Record<number, QualityTierName>
  demoted: Record<number, SourceDemotion>
  foldCheck?: FoldCheckSnapshot | null
}

export interface FoldCheckSnapshot {
  running: boolean
  phase: 'counting' | 'comparing' | 'folding' | 'done'
  counted: number
  hashed: number
  folded: number
  startedAtUtc: string
  finishedAtUtc: string | null
}

export type SourceDemotion = 'unreliable' | 'truncated'

export interface ScoutSnapshot {
  running: boolean
  probes: number
  done: number
  measured: number
  startedAtUtc: string
  finishedAtUtc: string | null
  chapters: string[]
  sources: ScoutSourceProgress[]
}

export interface ScoutSourceProgress {
  mappingId: number
  state: 'waiting' | 'measuring' | 'done' | 'failed' | 'skipped'
  planned: number
  done: number
  measured: number
  problem: 'cooldown' | 'failed' | null
}

export interface SeriesScanStatus {
  state: 'queued' | 'running' | 'done' | 'busy' | 'failed' | 'cancelled'
  queuedAtUtc: string
  finishedAtUtc: string | null
  chaptersChecked: number
  probed: number
  queued: number
  skipped: Record<string, number> | null
}

export const upgradeScanStatusKey = (seriesId: number) => ['upgrade-scan-status', seriesId]

export function useSeriesUpgradeScanStatus(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: upgradeScanStatusKey(seriesId),
    queryFn: async () => (await api<SeriesScanStatus | undefined>(`/upgrades/scan/status?seriesId=${seriesId}`)) ?? null,
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
    meta: { inlineNotFound: true },
    refetchInterval: (q) => (q.state.data?.state === 'queued' || q.state.data?.state === 'running' ? 2000 : false),
  })
}

export const sourceOrderKey = (seriesId: number) => ['source-order', seriesId]
export const useSourceOrder = (seriesId: number) =>
  useApiQuery<SourceOrderDto>(sourceOrderKey(seriesId), `/sourcemapping/quality?seriesId=${seriesId}`, {
    refetchInterval: (q) => (q.state.data?.scout?.running || q.state.data?.foldCheck?.running ? 2000 : false),
  })

export const useMeasureSources = (seriesId: number) =>
  useApiMutation(() => apiPost<ScoutSnapshot>('/sourcemapping/scout', { seriesId }), {
    invalidate: [['source-order', seriesId]],
    onSuccess: (scout, _vars, qc) => {
      qc.setQueryData<SourceOrderDto>(['source-order', seriesId], (old) => (old ? { ...old, scout } : old))
    },
  })

export const useSetSourceOrderMode = (seriesId: number) =>
  useApiMutation((mode: SourceOrderMode | null) => apiPut('/sourcemapping/ordermode', { seriesId, mode }), {
    invalidate: [['source-order', seriesId]],
  })

export const UPGRADE_PROFILES_KEY = ['upgrade-profiles']
export const useUpgradeProfiles = (enabled = true) =>
  useApiQuery<UpgradeProfileDto[]>(UPGRADE_PROFILES_KEY, '/upgrade-profiles', { staleTime: 5 * 60 * 1000, enabled })

const PROFILE_KEYS = [['upgrade-profiles'], ['upgrades'], ['series'], ['chapters'], ['series-files'], ['source-order']] as const
const FORMAT_KEYS = [['quality-formats'], ['upgrade-profiles'], ['upgrades'], ['series-files']] as const
const UPGRADE_KEYS = [['upgrades'], ['chapters'], ['series-files'], ['queue'], ['queue-summary'], ['queue-history']] as const

export const useCreateUpgradeProfile = () =>
  useApiMutation((input: UpgradeProfileInput) => apiPost<UpgradeProfileDto>('/upgrade-profiles', input), { invalidate: PROFILE_KEYS })

export const useUpdateUpgradeProfile = () =>
  useApiMutation(({ id, ...input }: UpgradeProfileInput & { id: number }) => apiPut<UpgradeProfileDto>(`/upgrade-profiles/${id}`, input), {
    invalidate: PROFILE_KEYS,
  })

export const useDeleteUpgradeProfile = () =>
  useApiMutation((id: number) => apiDelete(`/upgrade-profiles/${id}`), { invalidate: PROFILE_KEYS })

export const useQualityFormats = () => useApiQuery<QualityFormatDto[]>(['quality-formats'], '/quality-formats')
export const useCreateQualityFormat = () =>
  useApiMutation((input: QualityFormatInput) => apiPost<QualityFormatDto>('/quality-formats', input), { invalidate: FORMAT_KEYS })

export const useUpdateQualityFormat = () =>
  useApiMutation(({ id, ...input }: QualityFormatInput & { id: number }) => apiPut<QualityFormatDto>(`/quality-formats/${id}`, input), {
    invalidate: FORMAT_KEYS,
  })

export const useDeleteQualityFormat = () =>
  useApiMutation((id: number) => apiDelete(`/quality-formats/${id}`), { invalidate: FORMAT_KEYS })

export const useCutoffUnmet = (page: number, pageSize = 50, seriesId?: number, enabled = true) =>
  useQuery({
    queryKey: ['upgrades', 'cutoff-unmet', { page, pageSize, seriesId }],
    queryFn: ({ signal }) => api<CutoffUnmetPageDto>(`/upgrades/cutoff-unmet${qs({ page, pageSize, seriesId })}`, { signal }),
    placeholderData: keepPreviousData,
    enabled,
  })

export const useUpgradesSummary = (enabled = true) =>
  useApiQuery<UpgradesSummaryDto>(['upgrades', 'summary'], '/upgrades/summary', { enabled })

export const useUpgradeSettings = (enabled = true) =>
  useApiQuery<UpgradeSettings>(['settings', 'upgrades'], '/settings/upgrades', { enabled })

export function useSaveUpgradeSettings() {
  const qc = useQueryClient()
  return useSaveSettingsRecord<UpgradeSettings>(['settings', 'upgrades'], '/settings/upgrades', () =>
    invalidateAll(qc, [['upgrades'], ['chapters'], ['series-files'], ['source-order']]),
  )
}

export const useUpgradeHistory = (page: number, pageSize = 25, seriesId?: number, enabled = true) =>
  useQuery({
    queryKey: ['upgrades', 'history', { page, pageSize, seriesId }],
    queryFn: ({ signal }) => api<UpgradeHistoryPageDto>(`/upgrades/history${qs({ page, pageSize, seriesId })}`, { signal }),
    placeholderData: keepPreviousData,
    enabled,
  })

export const useRevertUpgrade = () =>
  useApiMutation((historyId: number) => apiPost<UpgradeHistoryRowDto>(`/upgrades/history/${historyId}/revert`), {
    invalidate: UPGRADE_KEYS,
    meta: { silent: true },
  })

export const useRevertUpgradeGroup = () =>
  useApiMutation((groupId: string) => apiPost<unknown>(`/upgrades/history/group/${groupId}/revert`), {
    invalidate: UPGRADE_KEYS,
    meta: { silent: true },
  })

export const useTorrentProposals = (seriesId?: number, enabled = true) =>
  useApiQuery<TorrentProposalDto[]>(
    ['upgrades', 'proposals', seriesId],
    `/upgrades/proposals${qs({ status: 'pending', seriesId })}`,
    { enabled },
  )

export const proposalSettledElsewhere = (error: unknown): boolean =>
  error instanceof ApiError && (error.status === 409 || error.status === 404)

function useProposalMutation(action: 'grab' | 'dismiss') {
  const qc = useQueryClient()
  const refresh = (seriesId: number) =>
    invalidateAll(qc, [['upgrades'], ['queue'], ['queue-summary'], ['series', seriesId]])
  return useApiMutation(
    ({ id }: { id: number; seriesId: number }) =>
      apiPost<{ queueItemId: number } | void>(`/upgrades/proposals/${id}/${action}`),
    {
      onSuccess: (_result, { seriesId }) => refresh(seriesId),
      onError: (error, { seriesId }) => {
        if (proposalSettledElsewhere(error)) refresh(seriesId)
      },
    },
  )
}

export const useGrabProposal = () => useProposalMutation('grab')
export const useDismissProposal = () => useProposalMutation('dismiss')
export const useVolumeSearch = () =>
  useApiMutation(
    (seriesId?: number) => apiPost<SeriesVolumeSearchResultDto | { started: true }>('/upgrades/volume-search', { seriesId: seriesId ?? null }),
    { invalidate: [['upgrades'], ['queue'], ['queue-summary'], ['series']], meta: { silent: true } },
  )

export const isVolumeSearchStarted = (
  result: SeriesVolumeSearchResultDto | { started: true },
): result is { started: true } => 'started' in result

export const useSetFileTrusted = () =>
  useApiMutation(
    ({ fileId, trusted }: { fileId: number; trusted: boolean }) => apiPost<{ trusted: boolean }>(`/chapter-files/${fileId}/trusted`, { trusted }),
    { invalidate: UPGRADE_KEYS, meta: { silent: false } },
  )

export const useRunUpgradeScan = () =>
  useApiMutation((seriesId?: number) => apiPost<{ started: true }>('/upgrades/scan', { seriesId: seriesId ?? null }), {
    invalidate: [['upgrades'], ['queue'], ['queue-summary'], ['queue-history'], ['series'], ['chapters'], ['upgrade-scan-status']],
    meta: { silent: true },
  })

export const useUpgradeChapterNow = () =>
  useApiMutation((chapterId: number) => apiPost<UpgradeScanResultDto>('/upgrades/scan', { chapterId }), {
    invalidate: [['upgrades'], ['queue'], ['queue-summary'], ['queue-history'], ['chapters'], ['series']],
    meta: { silent: true },
  })
