import { LazyOverlay } from '../components/LazyOverlay'
import { SearchInput } from '../components/ui/SearchInput'
import { errorText } from '../api/errorText'
import { Fragment, Suspense, startTransition, useCallback, useDeferredValue, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { pruneSelection } from '../lib/pruneSelection'
import { queueByChapter } from '../api/queuePatch'
import { retryableLazy } from '../lib/retryableLazy'
import { whenIdle } from '../lib/routePreload'
import { reduceMotion } from '../lib/a11yPrefs'
import { DUR, pacedMs } from '../lib/motion'
import type { CSSProperties, FormEvent, ReactNode, RefObject } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { msg, plural, t as staticT } from '@lingui/core/macro'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { useLingui as useLinguiReact } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'
import { ActionIcon, Anchor, Box, Button, Checkbox, Divider, Group, Loader, Menu, NumberInput, Pagination, Paper, Radio, Select, Skeleton, Spoiler, Stack, Table, Tabs, Text, VisuallyHidden } from '@mantine/core'
import { HoverTooltip } from '../components/series/HoverTooltip'
import {
  IconArrowLeft, IconBook, IconChevronDown, IconCheck, IconFilter, IconCircleCheck, IconDownload, IconEye, IconEyeCheck, IconHistory,
  IconLink, IconPencil, IconHourglass, IconLinkOff, IconListCheck, IconSearch, IconSend, IconRowRemove, IconTrash, IconWand, IconX,
  IconDeviceTv, IconEyeOff, IconSortAscending, IconSortAscendingNumbers, IconSortDescending, IconSortDescendingNumbers, IconDatabase,
  IconFileText, IconFileUnknown,
} from '../lib/icons'
import { useMediaQuery } from '@mantine/hooks'
import { notifications, warnToast, errToast, okToast } from '../lib/toast'
import { onRovingKeyDown } from '../lib/rovingFocus'
import { Link, useLocation, useNavigate, useParams, useSearchParams } from 'react-router-dom'
import {
  useChapters, useSourceMappings, useSources, useArchiveSeries, useDismissArchiveHint, useDismissCompleteHint, useDismissRateHint,
  useDeleteSeries, useRemoveArchivedFiles, useRestoreSeries, useMoveSeries, useRefreshMetadata, useRefreshSeries, useRescanSeries,
  useUpdateComicInfo, useRootFolders, useSearchChapter, useDownloadChapters, useDownloadNext, useSearchMissing, useSeries, useSeriesDetail,
  useSetChaptersWanted, useClearDelisted, useSetIncognito, useSetSeriesNotificationMode, useSetSeriesPrepareAhead, useSetMonitorMode,
  useSetUpgradeProfile, useSetReadFileCleanup, useSetSeriesPageConversion, useRateSeries, useSetRating, useFinalizeRating,
  useSetProvisionalRating, useDismissRatingCheckpoint, useToggleChapterWanted, useUnlinkChapters, useDeleteChapterFiles, useDeleteChapters,
  useSeriesQueue, useSeriesQueueChapters, useSeriesFilesSummary, useRecommendationDetail, hasReviewIds,
} from '../api/hooks'
import { useRatingFormat } from '../api/ratings'
import {
  useContinueReading, useReadTracking, useSeriesReadProgress, useSetChapterRead, useSetChaptersState, warmReaderCredits,
  type ChapterProgressDto, type ChapterReadState,
} from '../api/reader'
import { noteCountsKey, useSeriesNoteCounts } from '../api/notes'
import { useApplyAnimeResume, useDismissAnimeResume, useSeriesAnimeResume } from '../api/animeResume'
import { useCreateSeriesRequest } from '../api/requests'
import { altTitleLabel, otherTitles, readableTitles } from '../api/titles'
import type { ChapterDto } from '../api/types'
import {
  isVolumeSearchStarted, volumeSearchResultText, useRunUpgradeScan, useSetFileTrusted, useTorrentProposals, useUpgradeChapterNow,
  scanReasonSummary, useSeriesUpgradeScanStatus, useUpgradeProfiles, useVolumeSearch,
} from '../api/upgrades'
import type { UpgradeScanResultDto } from '../api/upgrades'
import { useSeriesChapterSummary, useSeriesPageBundle } from '../api/bundles'
import { api, ApiError, isOfflineUnavailable } from '../api/client'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { useDocumentTitle } from '../lib/documentTitle'
import { usePageLabel } from '../lib/navHistory'
import { AnimeCoverageBar } from '../components/AnimeCoverageBar'
import { TYPE_LABELS } from '../components/CatalogueFilters'
import { EditChaptersModal } from '../components/EditChaptersModal'
import { ScoreFigure } from '../components/discover/ScoreFigure'
import { ScoredSiteChips } from '../components/ScoredSiteChips'
import { RelatedSeriesSection } from '../components/RelatedSeriesSection'
import { TagBuckets } from '../components/TagBuckets'
import { SimilarSeriesSection } from '../components/SimilarSeriesSection'
import { TorrentProposalCard } from '../components/upgrades/TorrentProposalCard'
import { RequestForm } from '../components/RequestForm'
import { AnimeResumeCallout } from '../components/series/AnimeResumeCallout'
import { ChapterViewMenu } from '../components/series/ChapterViewMenu'
import { ChapterTableBody, type RenderedRow } from '../components/series/ChapterTableBody'
import { type ChapterRowActions, type ChapterSpanRowActions, type ChapterVolumeRowActions } from '../components/series/ChapterTableRows'
import { CHAPTER_WINDOW_THRESHOLD } from '../components/series/useChapterTableWindow'
import {
  CHAPTER_SORTS, chapterLabel, finishedHighWater, groupByVolume, isDescendingSort, isReleaseSort, isSkipped, mostHaveVolumes,
  parseHiddenColumns, readLanguagesOf, readStateOf, serializeHiddenColumns, sortChapters, volumeOf, volumeQueueState,
  type VolumeQueueState, type ChapterSort, type FileOrigin, type HidableChapterColumn, type VolumeGroup,
} from '../components/series/chapterTable'
import { ArchivedBanner } from '../components/series/ArchivedBanner'
import { SeriesTorrentDownloads } from '../components/series/SeriesTorrentDownloads'
import { ArchiveHint } from '../components/series/ArchiveHint'
import { CompleteHint } from '../components/series/CompleteHint'
import { RateHint } from '../components/series/RateHint'
import { RatingCheckpointPrompt } from '../components/series/RatingCheckpointPrompt'
import { ratesProvisionally } from '../lib/rating'
import { useSeriesConversion } from '../api/pageConversion'
import { SeriesActionsMenu } from '../components/series/SeriesActionsMenu'
import { SeriesPausedButton, SeriesPauseMenuItem } from '../components/series/SeriesQueuePause'
import { MetadataLock } from '../components/series/MetadataLock'
import { useLinkSeriesMetadata } from '../api/seriesMetadata'
import { SeriesHero, SeriesHeroSkeleton } from '../components/series/SeriesHero'
import { SeriesReviews } from '../components/series/SeriesReviews'
import { useChangeReadingStatus } from '../components/series/ReadingStatus'
import { ReadingFootLine, SeriesReadingPanel } from '../components/series/SeriesReadingPanel'
import { useSeriesReadingStats } from '../api/seriesReadingStats'
import { SeriesTagsEditor } from '../components/SeriesTagsEditor'
import { SeriesScrobbleSection } from '../components/SeriesScrobbleSection'
import { SourceMappingsSection } from '../components/SourceMappingsSection'
import { ReleaseOutlookSummary } from '../components/releases/ReleaseOutlookSummary'
import type { PickChapter } from '../components/SourceCompareModal'
import { formatDate, formatDateTime, formatDecimal, formatReadingTime } from '../format'
import { contentRatingVisual, seriesProgressVisual, seriesStatusVisual } from '../components/ui/status'
import { readStored, writeStored } from '../components/ui/viewPrefs'
import { MonoValue } from '../components/ui/MonoValue'
import { Callout } from '../components/ui/Callout'
import { parseNumberingClash } from '../lib/numberingClash'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { RemoveOfflineSeriesDialog, useRemoveOfflineChapter } from '../components/OfflineRemoval'
import { ModalFooter } from '../components/ui/ModalShell'
import { MetaList } from '../components/ui/MetaList'
import { SectionHeader } from '../components/ui/SectionHeader'
import { useColumnWidths, type ColumnSpec } from '../lib/useColumnWidths'
import { useStableActions } from '../lib/useStableActions'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError } from '../components/ui/ListState'
import { FigureStripReveal, HintLabel } from '../components/ui/FigureStrip'
import { Panel } from '../components/ui/Panel'
import { PanelTitle } from '../components/ui/PanelTitle'
import { LuckyButton } from '../components/LuckyButton'
import { isUnfinished } from '../lib/lucky'
import { activeSeries } from '../lib/series'
import { showRestoreResult } from '../components/series/restoreToast'
import { buildAnimeSpans, mergeAnimeMarkers, pairAnimeMarkers, type AnimeSpan } from '../lib/animeCoverage'
import { cleanSynopsis, splitSynopsis } from '../lib/synopsis'
import { GlossedChip, GlossaryText } from '../components/glossary/Glossary'
import { keyboardFocus } from '../components/glossary/glossName'
import { useGlossaryOptions } from '../lib/glossary/useGlossary'
import { useIncognitoOptions } from '../components/ui/incognito'
import { useSeriesNotificationOptions } from '../components/ui/seriesNotifications'
import { scrollBehavior } from '../lib/scrollBehavior'
import { pageScrollTop, pageViewportHeight, scrollPageTo } from '../lib/pageScroll'
import { LastPagesPanel, LastPagesSegment, useSeriesLastPages } from '../components/series/SeriesLastPages'
import { useRowFold } from '../components/series/useRowFold'
import { offersPermanentDelete, useRecycleBinDays } from '../api/recycleBin'
import { PermanentDeleteFallback } from '../components/PermanentDeleteFallback'
import { pwaSupported } from '../lib/pwa/serviceWorker'

const LazyNotesPanel = retryableLazy(() => import('../components/notes/NotesPanel'))
const LazyLinkChaptersModal = retryableLazy(() => import('../components/LinkChaptersModal').then((m) => ({ default: m.LinkChaptersModal })))
const LazyRelinkFilesModal = retryableLazy(() => import('../components/RelinkFilesModal').then((m) => ({ default: m.RelinkFilesModal })))
const LazyReleaseSearchModal = retryableLazy(() => import('../components/ReleaseSearchModal').then((m) => ({ default: m.ReleaseSearchModal })))
const LazyRenameSeriesModal = retryableLazy(() => import('../components/RenameSeriesModal').then((m) => ({ default: m.RenameSeriesModal })))
const LazyRemoveArchivedFilesDialog = retryableLazy(() => import('../components/series/RemoveArchivedFilesDialog').then((m) => ({ default: m.RemoveArchivedFilesDialog })))
const LazyArchiveSeriesDialog = retryableLazy(() => import('../components/series/ArchiveSeriesDialog').then((m) => ({ default: m.ArchiveSeriesDialog })))
const LazyRemoveSeriesDialog = retryableLazy(() => import('../components/series/RemoveSeriesDialog').then((m) => ({ default: m.RemoveSeriesDialog })))
const LazyUndoConversionModal = retryableLazy(() => import('../components/series/UndoConversionModal').then((m) => ({ default: m.UndoConversionModal })))
const LazyRestoreSeriesDialog = retryableLazy(() => import('../components/series/RestoreSeriesDialog').then((m) => ({ default: m.RestoreSeriesDialog })))
const LazyEditMetadataModal = retryableLazy(() => import('../components/series/EditMetadataModal').then((m) => ({ default: m.EditMetadataModal })))
const LazyMetadataHistoryModal = retryableLazy(() => import('../components/series/MetadataHistoryModal').then((m) => ({ default: m.MetadataHistoryModal })))
const LazyImportMatchFinder = retryableLazy(() => import('../components/import/ImportMatchFinder').then((m) => ({ default: m.ImportMatchFinder })))
const LazyUpgradeNowResultModal = retryableLazy(() => import('../components/series/UpgradeNowResultModal').then((m) => ({ default: m.UpgradeNowResultModal })))
const LazySeriesFilesSection = retryableLazy(() => import('../components/SeriesFilesSection').then((m) => ({ default: m.SeriesFilesSection })))
const LazySourceCompareModal = retryableLazy(() => import('../components/SourceCompareModal').then((m) => ({ default: m.SourceCompareModal })))
const LazySeriesScanlationGroupsModal = retryableLazy(() => import('../components/ScanlationGroupsModal').then((m) => ({ default: m.SeriesScanlationGroupsModal })))
import { removeSeriesOffline, saveChaptersOffline, saveUnreadOffline, useOfflineChapters } from '../pwa/offlineChapters'
import { FormModal } from '../components/FormModal'

const isSpecial = (c: ChapterDto) => c.number !== null && c.number % 1 !== 0
const TABS = ['details', 'chapters', 'files'] as const
type Tab = (typeof TABS)[number]
const CHAPTER_PAGE_SIZE_STORAGE_KEY = 'series-chapter-page-size'
const CHAPTER_PAGE_SIZES = ['10', '25', '50', '75', '100', 'all'] as const
type ChapterPageSize = (typeof CHAPTER_PAGE_SIZES)[number]
const CHAPTER_FILTER_STORAGE_KEY = 'series-chapter-filter'
const CHAPTER_FILTERS = ['all', 'wanted', 'missing', 'fileMissing', 'downloaded', 'unread', 'main', 'specials', 'cutoffUnmet', 'skipped', 'delisted'] as const
type ChapterFilter = (typeof CHAPTER_FILTERS)[number]
const CHAPTER_SORT_STORAGE_KEY = 'series-chapter-sort'
const CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY = 'series-chapter-hidden-columns'
const CHAPTER_GROUPING_STORAGE_KEY = 'series-chapter-grouping'
const CHAPTER_GROUPINGS = ['auto', 'on', 'off'] as const
const CHAPTER_COLUMNS_STORAGE_KEY = 'series-chapter-columns'
const CHAPTER_COLUMNS = { chapter: { width: 200, min: 110 }, released: { width: 120, min: 90 }, source: { width: 220, min: 100 }, status: { width: 240, min: 140 } }
const CHAPTER_WANTED_COLUMN_WIDTH = 80
const CHAPTER_ACTIONS_COLUMN_WIDTH = 124
const CHAPTER_FIXED_COLUMNS_WIDTH = CHAPTER_WANTED_COLUMN_WIDTH + CHAPTER_ACTIONS_COLUMN_WIDTH
const CHAPTER_TITLE_MIN_WIDTH = 220
type ChapterColumn = keyof typeof CHAPTER_COLUMNS
const CHAPTER_COLUMN_KEYS = Object.keys(CHAPTER_COLUMNS) as ChapterColumn[]
const CHAPTER_COLUMN_MAX = 640
type ChapterLayout = 'full' | 'compact' | 'list'
const CHAPTER_SHED_COLUMN: ChapterColumn = 'released'
type HiddenChapterColumns = ReadonlySet<HidableChapterColumn>
const NO_HIDDEN_COLUMNS: HiddenChapterColumns = new Set()
const shownChapterColumns = (layout: ChapterLayout, hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS) =>
  CHAPTER_COLUMN_KEYS.filter((key) => !hidden.has(key as HidableChapterColumn) && !(layout === 'compact' && key === CHAPTER_SHED_COLUMN))
const chapterColumnsWidthFor = (
  widths: Record<ChapterColumn, number>,
  layout: ChapterLayout,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
) =>
  CHAPTER_FIXED_COLUMNS_WIDTH + (hidden.has('title') ? 0 : CHAPTER_TITLE_MIN_WIDTH) + shownChapterColumns(layout, hidden).reduce((sum, key) => sum + widths[key], 0)
const CHAPTER_DEFAULT_WIDTHS = Object.fromEntries(CHAPTER_COLUMN_KEYS.map((key) => [key, CHAPTER_COLUMNS[key].width])) as Record<ChapterColumn, number>
const chapterFullMinWidth = (hidden: HiddenChapterColumns) => chapterColumnsWidthFor(CHAPTER_DEFAULT_WIDTHS, 'full', hidden)
const chapterCompactMinWidth = (hidden: HiddenChapterColumns) => chapterColumnsWidthFor(CHAPTER_DEFAULT_WIDTHS, 'compact', hidden)
const chapterTableMinWidthFor = (
  widths: Record<ChapterColumn, number>,
  layout: ChapterLayout,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
) =>
  Math.min(chapterColumnsWidthFor(widths, layout, hidden), layout === 'full' ? chapterFullMinWidth(hidden) : chapterCompactMinWidth(hidden))
const chapterLayoutFor = (
  panelWidth: number,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
  extra = 0,
): ChapterLayout =>
  panelWidth === 0 || panelWidth >= chapterFullMinWidth(hidden) + extra ? 'full' : panelWidth >= chapterCompactMinWidth(hidden) + extra ? 'compact' : 'list'
type ChapterColumnRoom =  { panel: number; layout: ChapterLayout; widths: Record<ChapterColumn, number> | null; hidden: HiddenChapterColumns }
const chapterColumnSpecsWithin = (room: RefObject<ChapterColumnRoom>) =>
  Object.fromEntries(
      CHAPTER_COLUMN_KEYS.map((key): [ChapterColumn, ColumnSpec] => [key, {
        ...CHAPTER_COLUMNS[key],
        get max() {
          const { panel, layout, widths, hidden } = room.current
          if (panel === 0 || layout === 'list' || !widths) return CHAPTER_COLUMN_MAX
          const others = shownChapterColumns(layout, hidden).reduce((sum, k) => (k === key ? sum : sum + widths[k]), 0)
          const titleMin = hidden.has('title') ? 0 : CHAPTER_TITLE_MIN_WIDTH
          const left = Math.floor(panel - CHAPTER_FIXED_COLUMNS_WIDTH - titleMin - others)
          return Math.min(CHAPTER_COLUMN_MAX, Math.max(CHAPTER_COLUMNS[key].min, left))
        },
      }]),
  ) as Record<ChapterColumn, ColumnSpec>
const CHAPTER_PAGE_SIZE_LABELS: Record<ChapterPageSize, MessageDescriptor> = {
  '10': msg`10 / page`, '25': msg`25 / page`, '50': msg`50 / page`, '75': msg`75 / page`, '100': msg`100 / page`, all: msg`All`,
}

function useChapterPageSizeOptions() {
  const { _, i18n } = useLinguiReact()
  return useMemo(() => CHAPTER_PAGE_SIZES.map((value) => ({ value, label: _(CHAPTER_PAGE_SIZE_LABELS[value]) })), [_, i18n.locale])
}
const LARGE_WANTED_DOWNLOAD_THRESHOLD = 50
const NO_ROWS: RenderedRow[] = []
const NO_VOLUME_KEYS: string[] = []
const NO_CHAPTER_IDS: number[] = []
type ReadTimeEstimate =  {
  seconds: number; remainingChapters: number; style: 'scrolling' | 'paged'; sampleChapters: number; seriesSpecific: boolean;
}
const MONITOR_MODE_LABELS: Record<string, MessageDescriptor> = { All: msg`all chapters`, MainOnly: msg`main (no specials)`, Smart: msg`smart`, None: msg`none`, }
const chapterFilters: Record<string, (c: ChapterDto) => boolean> = {
  all: () => true,
  wanted: (c) => c.wanted,
  missing: (c) => !c.hasFile && !c.fileRemovedAt,
  fileMissing: (c) => c.hasFile && c.fileMissing,
  downloaded: (c) => c.hasFile && !c.fileMissing,
  specials: isSpecial,
  main: (c) => !isSpecial(c),
  // Matches `/upgrades/cutoff-unmet`, which excludes trusted files even when their cutoff isn't met.
  cutoffUnmet: (c) => c.fileQuality?.cutoffMet === false && !c.fileQuality?.trusted,
  delisted: (c) => c.delistedAt != null,
}
const TOOLTIP_EVENTS = { hover: true, focus: true, touch: true }
const notify = {
  ok: (message: string) => notifications.show({ message, color: 'var(--ok)' }), info: (message: string) => notifications.show({ message, color: 'var(--info)' }),
  err: (message: string) => notifications.show({ message, color: 'var(--danger)' }),
}

export default function SeriesDetailPage() { const { id } = useParams(); return <SeriesDetailBody key={id} /> }

function SeriesDetailBody() {
  const renderLabel = useLabel()
  const incognitoOptions = useIncognitoOptions()
  const notificationOptions = useSeriesNotificationOptions()
  const { t, i18n } = useLingui()
  const chapterPageSizeOptions = useChapterPageSizeOptions()
  const { id } = useParams()
  const seriesId = Number(id)
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedTab = searchParams.get('tab')
  const urlTab = TABS.includes(requestedTab as Tab) ? (requestedTab as Tab) : 'details'
  const [tab, setTab] = useState<Tab>(urlTab)
  const [syncedUrlTab, setSyncedUrlTab] = useState<Tab>(urlTab)
  if (urlTab !== syncedUrlTab) { setSyncedUrlTab(urlTab); setTab(urlTab) }
  const [tabSwitched, setTabSwitched] = useState(false)
  const changeTab = (value: string | null) => {
    if (!value || !TABS.includes(value as Tab)) return
    setTabSwitched(true)
    setTab(value as Tab)
    const next = new URLSearchParams(searchParams)
    if (value === 'details') next.delete('tab')
    else next.set('tab', value)
    setSearchParams(next, { replace: true })
  }
  const isMobile = useMediaQuery('(max-width: 47.99em)')
  const pageBundlePending = useSeriesPageBundle(seriesId)
  const bundleReady = !pageBundlePending
  const [belowFoldReady, setBelowFoldReady] = useState(false)
  useEffect(() => { setBelowFoldReady(false); const id = requestAnimationFrame(() => { startTransition(() => setBelowFoldReady(true)) }); return () => cancelAnimationFrame(id) }, [seriesId])
  const chaptersTabOpen = tab === 'chapters'
  const { data: chapters, isError: chaptersFailed, error: chaptersError, refetch: refetchChapters } = useChapters(seriesId, chaptersTabOpen)
  const { data: chapterSummary } = useSeriesChapterSummary(seriesId, bundleReady && !chapters)
  const { data: series, isLoading: seriesQueryLoading, error: seriesError } = useSeriesDetail(seriesId, bundleReady)
  const isLoading = (seriesQueryLoading || pageBundlePending) && !series
  usePageLabel(series?.title)
  useDocumentTitle(series?.displayTitle)
  const { data: providerDetail } = useRecommendationDetail(bundleReady && series?.mangaBakaId != null ? String(series.mangaBakaId) : null)
  const providerTags = providerDetail?.tags ?? []
  const glossary = useGlossaryOptions()
  const [openSynopsis, setOpenSynopsis] = useState<string | null>(null)
  const communityScore = providerDetail?.rating ?? null
  const sourceRatings = providerDetail?.sourceRatings ?? []
  const { data: sources } = useSources()
  const numberingClashes = useMemo(() => parseNumberingClash(series?.numberingClash), [series?.numberingClash])
  const fileOrigin = useCallback((name: string, releaseName: string | null): FileOrigin => {
    const source = sources?.find((x) => x.name === name)
    if (source) { return { label: source.displayName, scraped: true, hint: '' } }
    if (name === 'import') { return { label: t`Imported`, scraped: false, hint: t`Brought in from disk, not downloaded by Maki` } }
    if (name.startsWith('torrent:')) {
      const indexer = name.slice('torrent:'.length)
      const hint = releaseName ? t`Grabbed from ${indexer}: ${releaseName}` : t`Grabbed from ${indexer}`
      return { label: t`Torrent`, scraped: false, hint }
    }
    return { label: name, scraped: false, hint: '' }
  }, [sources, t])
  const queryClient = useQueryClient()
  const wasMatching = useRef(false)
  useEffect(() => {
    const matching = series?.sourceMatchPending ?? false
    if (wasMatching.current && !matching) {
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', seriesId] })
    }
    wasMatching.current = matching
  }, [series?.sourceMatchPending, seriesId, queryClient])
  const wasLinking = useRef(false)
  useEffect(() => {
    const linking = series?.importLinkPending ?? false
    if (wasLinking.current && !linking) {
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', seriesId] })
    }
    wasLinking.current = linking
  }, [series?.importLinkPending, seriesId, queryClient])
  const readTracking = useReadTracking()
  const { data: readingStats } = useSeriesReadingStats(seriesId, readTracking && bundleReady)
  const { data: progressRows } = useSeriesReadProgress(seriesId, chaptersTabOpen)
  const { data: continueAt } = useContinueReading(seriesId, bundleReady)
  const heroBeside = useMediaQuery('(min-width: 68.8125em)') ?? false
  const lastPages = useSeriesLastPages(seriesId, series?.contentRating, bundleReady && Boolean(continueAt))
  useEffect(() => { if (continueAt?.chapterId != null) warmReaderCredits(continueAt.chapterId) }, [continueAt?.chapterId])
  const { data: filesSummary } = useSeriesFilesSummary(seriesId, bundleReady)
  useEffect(() => (bundleReady ? whenIdle(LazySeriesFilesSection.preload) : undefined), [bundleReady])
  const setRead = useSetChapterRead(seriesId)
  const { data: animeResume } = useSeriesAnimeResume(seriesId, bundleReady && readTracking && Boolean(series?.animeStart || series?.animeEnd))
  const applyAnimeResume = useApplyAnimeResume(seriesId)
  const dismissAnimeResumeMutation = useDismissAnimeResume(seriesId)
  const readProgress = useMemo(() => new Map((progressRows ?? []).map((p) => [p.chapterId, p])), [progressRows])
  const readStateFor = useCallback((c: ChapterDto) => readStateOf(readProgress.get(c.id)), [readProgress])
  const { data: noteCountRows } = useSeriesNoteCounts(seriesId, chaptersTabOpen)
  const noteCounts = useMemo(() => new Map((noteCountRows ?? []).map((n) => [n.chapterId, n])), [noteCountRows])
  const [notesPanel, setNotesPanel] = useState<{ chapterId: number; open: boolean } | null>(null)
  const canSaveOffline = pwaSupported()
  const { records: offlineRecords, progress: offlineProgress } = useOfflineChapters()
  const { offlineSaved, offlineBytes } = useMemo(() => {
    const mine = [...offlineRecords.values()].filter((r) => r.seriesId === seriesId)
    return { offlineSaved: mine.length, offlineBytes: mine.reduce((sum, r) => sum + r.bytes, 0) }
  }, [offlineRecords, seriesId])
  const [removeOfflineOpen, setRemoveOfflineOpen] = useState(false)
  const removeOfflineChapter = useRemoveOfflineChapter()
  const { data: queue } = useSeriesQueue(seriesId, bundleReady)
  const { data: queueRows } = useSeriesQueueChapters(seriesId, bundleReady)
  const queueSeriesTitle = series?.title ?? ''
  const queueByChapterId = useMemo(() => queueByChapter(queue?.items ?? [], queueRows, { id: seriesId, title: queueSeriesTitle }), [queue, queueRows, seriesId, queueSeriesTitle])
  const volumeQueueKey = useMemo(() => {
    const states = new Map<number, VolumeQueueState>()
    const rows = [...(queue?.items ?? []).filter((q) => q.seriesId === seriesId), ...(queueRows ?? [])]
    for (const q of rows) {
      if (q.chapterId === null) continue
      const state = volumeQueueState(q.status)
      const current = states.get(q.chapterId)
      if (state && current !== 'active' && !(current === 'held' && state === 'failed')) states.set(q.chapterId, state)
    }
    return [...states].map(([id, state]) => `${id}:${state}`).join(',')
  }, [queue, queueRows, seriesId])
  const volumeQueueStates = useMemo(
      () => new Map(volumeQueueKey === '' ? [] : volumeQueueKey.split(',').map((entry) => {
        const [id, state] = entry.split(':')
        return [Number(id), state as VolumeQueueState] as const
      })),
      [volumeQueueKey],
  )
  const torrentDownloads = useMemo(() => (queue?.items ?? []).filter((q) => q.seriesId === seriesId && q.releaseTitle != null), [queue, seriesId])
  const deleteSeries = useDeleteSeries()
  const archiveSeries = useArchiveSeries()
  const dismissArchiveHint = useDismissArchiveHint()
  const dismissCompleteHint = useDismissCompleteHint()
  const dismissRateHint = useDismissRateHint()
  const restoreSeries = useRestoreSeries()
  const removeArchivedFiles = useRemoveArchivedFiles()
  const refresh = useRefreshSeries()
  const refreshMetadata = useRefreshMetadata()
  const rescan = useRescanSeries()
  const moveSeries = useMoveSeries()
  const { data: rootFolders } = useRootFolders()
  const [moveModalOpen, setMoveModalOpen] = useState(false)
  const [renameModalOpen, setRenameModalOpen] = useState(false)
  const [comicInfoModalOpen, setComicInfoModalOpen] = useState(false)
  const [replaceComicInfoTitles, setReplaceComicInfoTitles] = useState(false)
  const updateComicInfo = useUpdateComicInfo()
  const [editMetadataOpen, setEditMetadataOpen] = useState(false)
  const [linkMetadataOpen, setLinkMetadataOpen] = useState(false)
  const linkMetadata = useLinkSeriesMetadata()
  const [metadataHistoryOpen, setMetadataHistoryOpen] = useState(false)
  const [moveTarget, setMoveTarget] = useState<string | null>(null)
  const [moveFiles, setMoveFiles] = useState(true)
  const search = useSearchChapter()
  const [downloadingChapterIds, setDownloadingChapterIds] = useState<Set<number>>(() => new Set())
  const toggleWanted = useToggleChapterWanted()
  const searchMissing = useSearchMissing()
  const downloadChapters = useDownloadChapters()
  const downloadNext = useDownloadNext()
  const [downloadAllConfirmOpen, setDownloadAllConfirmOpen] = useState(false)
  const [nextCountOpen, setNextCountOpen] = useState(false)
  const [nextCount, setNextCount] = useState<number | string>(10)
  const setMonitorMode = useSetMonitorMode()
  const setUpgradeProfile = useSetUpgradeProfile()
  const setReadFileCleanup = useSetReadFileCleanup()
  const setSeriesPageConversion = useSetSeriesPageConversion()
  const { data: upgradeProfiles } = useUpgradeProfiles()
  const setFileTrusted = useSetFileTrusted()
  const upgradeChapterNow = useUpgradeChapterNow()
  const runUpgradeScan = useRunUpgradeScan()
  const { data: scanStatus } = useSeriesUpgradeScanStatus(seriesId, bundleReady)
  const scanning = scanStatus?.state === 'queued' || scanStatus?.state === 'running'
  const scanWasRunning = useRef(false)
  useEffect(() => {
    if (!scanStatus) return
    if (scanStatus.state === 'queued' || scanStatus.state === 'running') { scanWasRunning.current = true; return }
    if (!scanWasRunning.current) return
    scanWasRunning.current = false
    void queryClient.invalidateQueries({ queryKey: ['series'] })
    void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
    void queryClient.invalidateQueries({ queryKey: ['upgrades'] })
    const { queued, chaptersChecked } = scanStatus
    if (scanStatus.state === 'done') {
      const reasons = scanReasonSummary(renderLabel, scanStatus.skipped)
      notifications.show({
        color: queued > 0 ? 'var(--ok)' : 'var(--info)',
        title:
          chaptersChecked === 0
            ? staticT`Upgrade scan finished with nothing to check`
            : queued > 0
              ? plural(queued, {
                  one: 'Upgrade scan finished: # better copy queued',
                  other: 'Upgrade scan finished: # better copies queued',
                })
              : plural(chaptersChecked, {
                  one: 'Upgrade scan finished: no better copy for the # chapter checked',
                  other: 'Upgrade scan finished: no better copies for the # chapters checked',
                }),
        message: chaptersChecked === 0 ? staticT`It needs a quality profile and downloaded chapters.` : reasons ? staticT`Passed over: ${reasons}` : undefined,
        autoClose: reasons ? 10_000 : undefined,
      })
    } else if (scanStatus.state === 'busy') { warnToast(staticT`Another upgrade scan was already running, so this one did not run. Try again once it finishes.`) } else if (scanStatus.state === 'cancelled') { notifications.show({ color: 'var(--info)', message: staticT`The upgrade scan was stopped.` }) } else { errToast(staticT`The upgrade scan could not run. The server log has the details.`) }
  }, [scanStatus, queryClient, seriesId, renderLabel])
  const runVolumeSearch = useVolumeSearch()
  const [upgradeNowResult, setUpgradeNowResult] = useState<UpgradeScanResultDto | null>(null)
  const [upgradeNowModalOpen, setUpgradeNowModalOpen] = useState(false)
  const setIncognito = useSetIncognito()
  const setNotificationMode = useSetSeriesNotificationMode()
  const setPrepareAhead = useSetSeriesPrepareAhead()
  const changeReadingStatus = useChangeReadingStatus()
  const rateSeries = useRateSeries()
  const ratingToast = useRef<string | null>(null)
  const { format: formatRating } = useRatingFormat()
  const finalizeRating = useFinalizeRating()
  const saveLeavingRating = useSetRating({ silent: true })
  const setSoFar = useSetProvisionalRating()
  const dismissCheckpoint = useDismissRatingCheckpoint()
  const unlinkChapters = useUnlinkChapters()
  const setChaptersWanted = useSetChaptersWanted()
  const clearDelisted = useClearDelisted()
  const [keepingFrom, setKeepingFrom] = useState<'alert' | 'select'>('alert')
  const [alertDelistedIds, setAlertDelistedIds] = useState<number[]>([])
  const keepDelisted = (chapterIds: number[], from: 'alert' | 'select') => {
    setKeepingFrom(from)
    clearDelisted.mutate(chapterIds, {
      onSuccess: (r) => {
        notify.ok(plural(r.cleared, { one: 'Kept # chapter', other: 'Kept # chapters' }))
        if (from === 'select') exitSelectMode()
      },
    })
  }
  const deleteChapters = useDeleteChapters()
  const deleteChapterFiles = useDeleteChapterFiles()
  const [releaseModalOpen, setReleaseModalOpen] = useState(false)
  const cutoffUnmetChipVisible = useMemo(() => (chapters ?? []).some((c) => c.fileQuality?.cutoffMet != null || chapterFilters.cutoffUnmet(c)), [chapters])
  const [chapterFilterPreference, setChapterFilterPreference] = useState<ChapterFilter>(() => readStored(CHAPTER_FILTER_STORAGE_KEY, CHAPTER_FILTERS, 'all'))
  const setChapterFilter = (value: string) => {
    if (!CHAPTER_FILTERS.includes(value as ChapterFilter)) return
    setChapterFilterPreference(value as ChapterFilter)
    writeStored(CHAPTER_FILTER_STORAGE_KEY, value)
  }
  const [chapterSort, setChapterSortState] = useState<ChapterSort>(() => readStored(CHAPTER_SORT_STORAGE_KEY, CHAPTER_SORTS, 'asc'))
  const chapterSortedByRelease = isReleaseSort(chapterSort)
  const chapterSortDescending = isDescendingSort(chapterSort)
  const setChapterSort = (next: ChapterSort) => { setChapterSortState(next); writeStored(CHAPTER_SORT_STORAGE_KEY, next) }
  const toggleChapterSort = () => setChapterSort(chapterSortedByRelease ? (chapterSortDescending ? 'releasedAsc' : 'releasedDesc') : (chapterSortDescending ? 'asc' : 'desc'))
  const chooseChapterSortKey = (key: 'number' | 'released') =>
      setChapterSort(key === 'released' ? (chapterSortDescending ? 'releasedDesc' : 'releasedAsc') : (chapterSortDescending ? 'desc' : 'asc'))
  const [hiddenChapterColumns, setHiddenChapterColumns] = useState<HiddenChapterColumns>(() => {
    try { return parseHiddenColumns(localStorage.getItem(CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY)) } catch { return NO_HIDDEN_COLUMNS }
  })
  const toggleChapterColumn = (column: HidableChapterColumn) => {
    const next = new Set(hiddenChapterColumns)
    if (!next.delete(column)) next.add(column)
    setHiddenChapterColumns(next)
    writeStored(CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY, serializeHiddenColumns(next))
  }
  const [chapterGroupingPref, setChapterGroupingPref] = useState(() => readStored(CHAPTER_GROUPING_STORAGE_KEY, CHAPTER_GROUPINGS, 'auto'))
  const [collapsedVolumes, setCollapsedVolumes] = useState<ReadonlySet<string>>(new Set())
  const toggleVolume = useCallback((key: string) => {
    setCollapsedVolumes((current) => {
      const next = new Set(current)
      if (!next.delete(key)) next.add(key)
      return next
    })
  }, [])
  const chapterColumnRoom = useRef<ChapterColumnRoom>({ panel: 0, layout: 'full', widths: null, hidden: hiddenChapterColumns })
  const [chapterColumnSpecs] = useState(() => chapterColumnSpecsWithin(chapterColumnRoom))
  const { widths: chapterColumnWidths, handleProps: chapterColumnHandle } = useColumnWidths(
      CHAPTER_COLUMNS_STORAGE_KEY,
      chapterColumnSpecs,
      (widths, key, shift) => {
        chapterTable ?.querySelector<HTMLElement>('.mantine-TableScrollContainer-scrollContainer')
            ?.style.setProperty(
                '--table-min-width',
                `${chapterTableMinWidthFor(widths, chapterColumnRoom.current.layout, chapterColumnRoom.current.hidden)}px`,
            )
        const overlay = chapterTable?.querySelector<HTMLElement>('.chapter-span-overlay')
        if (overlay) overlay.style.transform = key === 'chapter' && shift ? `translateX(${shift}px)` : ''
      },
  )
  const [chapterSearch, setChapterSearch] = useState('')
  const [chapterPageSizePreference, setChapterPageSizePreference] = useState<ChapterPageSize>(() => readStored(CHAPTER_PAGE_SIZE_STORAGE_KEY, CHAPTER_PAGE_SIZES, '50'))
  const setChapterPageSize = (value: string | null) => {
    if (!value || !CHAPTER_PAGE_SIZES.includes(value as ChapterPageSize)) return
    const next = value as ChapterPageSize
    setChapterPageSizePreference(next)
    writeStored(CHAPTER_PAGE_SIZE_STORAGE_KEY, next)
  }
  const [chapterPage, setChapterPage] = useState(1)
  const [selectMode, setSelectMode] = useState(false)
  const [selectionMounted, setSelectionMounted] = useState(false)
  const [selectionOpen, setSelectionOpen] = useState(false)
  useEffect(() => {
    if (selectMode) {
      setSelectionMounted(true)
      if (reduceMotion()) { setSelectionOpen(true); return }
      const raf = requestAnimationFrame(() => setSelectionOpen(true))
      return () => cancelAnimationFrame(raf)
    }
    setSelectionOpen(false)
    if (reduceMotion()) { setSelectionMounted(false); return }
    const timer = window.setTimeout(() => setSelectionMounted(false), pacedMs(DUR.slide) + 40)
    return () => window.clearTimeout(timer)
  }, [selectMode])
  const [selected, setSelected] = useState<Set<number>>(new Set())
  const selectedNoteCount = useMemo(() => {
    let total = 0
    for (const id of selected) {
      const counts = noteCounts.get(id)
      if (counts) total += counts.total
    }
    return total
  }, [selected, noteCounts])
  const [linkChapterIds, setLinkChapterIds] = useState<number[] | null>(null)
  const [editChapterIds, setEditChapterIds] = useState<number[] | null>(null)
  const editChapters = useMemo(() => {
    if (!editChapterIds) return []
    const ids = new Set(editChapterIds)
    return (chapters ?? []).filter((c) => ids.has(c.id))
  }, [chapters, editChapterIds])
  const [relinkOpen, setRelinkOpen] = useState(false)
  const [deleteChaptersModalOpen, setDeleteChaptersModalOpen] = useState(false)
  const [deleteFileIds, setDeleteFileIds] = useState<number[] | null>(null)
  const [deleteSeriesModalOpen, setDeleteSeriesModalOpen] = useState(false)
  const [deleteSeriesFiles, setDeleteSeriesFiles] = useState(false)
  const [archiveModalOpen, setArchiveModalOpen] = useState(false)
  const [archiveRemoveFiles, setArchiveRemoveFiles] = useState(false)
  const [leavingRating, setLeavingRating] = useState<number | null>(null)
  const [restoreModalOpen, setRestoreModalOpen] = useState(false)
  const [removeFilesModalOpen, setRemoveFilesModalOpen] = useState(false)
  const binDays = useRecycleBinDays(deleteChaptersModalOpen || deleteFileIds !== null)
  const [binRefused, setBinRefused] = useState<'chapters' | 'files' | 'series' | 'archive' | 'archiveFiles' | null>(null)
  const onBinRefused = (dialog: 'chapters' | 'files' | 'series' | 'archive' | 'archiveFiles') => (error: unknown) => { if (offersPermanentDelete(error)) setBinRefused(dialog) }
  const { can, me, singleUser } = useAuth()
  const { data: conversionHistory } = useSeriesConversion(seriesId, bundleReady && can('Admin'))
  const [undoConversionOpen, setUndoConversionOpen] = useState(false)
  const canDownload = can('DownloadChapters')
  const canEditMetadata = can('EditMetadata')
  const canDelete = can('DeleteSeries')
  const canArchive = can('ArchiveSeries')
  const pendingProposalId = series?.pendingProposalId ?? null
  const { data: seriesProposals } = useTorrentProposals(seriesId, canDownload && pendingProposalId != null)
  const pendingProposal = seriesProposals?.find((p) => p.id === pendingProposalId) ?? null
  const volumeHold = series?.volumeHold ?? null
  const holdUntil = volumeHold?.until ? formatDateTime(volumeHold.until) : null
  const holdThrough = volumeHold?.through != null ? formatDecimal(volumeHold.through) : null
  const createRequest = useCreateSeriesRequest()
  const canManageSources = can('ManageSources')
  const { data: sourceMappings } = useSourceMappings(seriesId, bundleReady && canManageSources)
  const enabledMappings = (sourceMappings ?? []).filter((m) => m.enabled).length
  const [groupsOpen, setGroupsOpen] = useState(false)
  const hasGroupSource = (sourceMappings ?? []).some((m) => m.enabled && sources?.some((s) => s.name === m.sourceName && s.scanlationGroups))
  const readLanguages = useMemo(() => readLanguagesOf(sourceMappings, sources), [sourceMappings, sources])
  const filters = useMemo<Record<string, (c: ChapterDto) => boolean>>(() => {
    const highWater = finishedHighWater(chapters ?? [], readProgress)
    return {
      ...chapterFilters, unread: (c: ChapterDto) => c.hasFile && !readStateFor(c).read, read: (c: ChapterDto) => (c.hasFile || c.fileRemovedAt != null) && readStateFor(c).read,
      skipped: (c: ChapterDto) => isSkipped(c, highWater, readProgress, readLanguages),
    }
  }, [chapters, readProgress, readStateFor, readLanguages])
  const [pickChapter, setPickChapter] = useState<PickChapter | null>(null)
  const [requestModalOpen, setRequestModalOpen] = useState(false)
  const [requestStart, setRequestStart] = useState<number | ''>('')
  const [requestEnd, setRequestEnd] = useState<number | ''>('')
  const [requestNote, setRequestNote] = useState('')
  const toggleChapterSelected = (id: number) =>
      setSelected((s) => {
        const next = new Set(s)
        if (next.has(id)) next.delete(id)
        else next.add(id)
        return next
      })
  const exitSelectMode = () => { setSelectMode(false); setSelected(new Set()); selectAnchor.current = null }
  const tagListRef = useRef<HTMLDivElement>(null)
  const progress = useMemo(
      () => seriesProgressVisual(series ?? { wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null }, readTracking),
      [series, readTracking],
  )
  const hasSpecials = useMemo(() => (chapters ?? []).some(isSpecial), [chapters])
  const canFilterUnread = readTracking && progress.have > 0
  const rememberedFilterMatchesNothing = useMemo(
      () => chapterFilterPreference !== 'all' && !(chapters ?? []).some(filters[chapterFilterPreference] ?? filters.all),
      [chapters, filters, chapterFilterPreference],
  )
  const chapterFilter: ChapterFilter =
      (chapterFilterPreference === 'main' && !hasSpecials) || (chapterFilterPreference === 'unread' && !canFilterUnread) ||
      (chapterFilterPreference === 'cutoffUnmet' && !cutoffUnmetChipVisible) ||
      (chapterFilterPreference === 'skipped' && !readTracking) ||
      rememberedFilterMatchesNothing
          ? 'all'
          : chapterFilterPreference
  const deferredChapterSearch = useDeferredValue(chapterSearch)
  const chapterFilterNeedsRead = chapterFilter === 'unread' || chapterFilter === 'skipped'
  const readActiveFilter = chapterFilterNeedsRead ? filters[chapterFilter] : null
  const visibleChapters = useMemo(() => {
    const query = deferredChapterSearch.trim().toLocaleLowerCase()
    const numberQuery = query.match(/^(?:ch(?:apter)?\.?\s*)?(\d+(?:\.\d+)?)$/)?.[1]
    const activeFilter = readActiveFilter ?? chapterFilters[chapterFilter] ?? chapterFilters.all
    return sortChapters(chapters ?? [], chapterSort) .filter(activeFilter)
        .filter((chapter) => {
          if (!query) return true
          const number = chapter.number === null ? '' : String(chapter.number)
          if (numberQuery) return number === numberQuery
          return chapterLabel(chapter).toLocaleLowerCase().includes(query) || chapter.title?.toLocaleLowerCase().includes(query)
        })
  }, [chapters, chapterSort, readActiveFilter, chapterFilter, deferredChapterSearch, i18n.locale])
  const visibleSpecials = useMemo(() => visibleChapters.filter(isSpecial), [visibleChapters])
  const visibleMain = useMemo(() => visibleChapters.filter((c) => !isSpecial(c)), [visibleChapters])
  const selectAnchor = useRef<number | null>(null)
  const selectAll = (pick: (c: ChapterDto) => boolean) => { selectAnchor.current = null; setSelected(new Set(visibleChapters.filter(pick).map((c) => c.id))) }
  const clickChapterRow = (id: number, shiftKey: boolean) => {
    const units = rangeUnits
    const anchor = selectAnchor.current
    const from = anchor === null ? -1 : units.findIndex((u) => u.ids.includes(anchor))
    const to = units.findIndex((u) => u.ids.includes(id))
    if (shiftKey && from !== -1 && to !== -1) {
      window.getSelection()?.removeAllRanges()
      const [lo, hi] = from <= to ? [from, to] : [to, from]
      const range = units.slice(lo, hi + 1).flatMap((u) => u.ids)
      setSelected((s) => new Set([...s, ...range]))
      return
    }
    selectAnchor.current = id
    toggleChapterSelected(id)
  }
  const unlinkedFilesOnDisk = filesSummary?.unlinkedOnDisk ?? 0
  const missingWanted = useMemo(
      () => chapters !== undefined ? chapters.filter((c) => c.wanted && !c.hasFile && !c.fileRemovedAt && !queueByChapterId.has(c.id)).length : (chapterSummary?.missingWanted ?? 0),
      [chapters, queueByChapterId, chapterSummary?.missingWanted],
  )
  const allWantedOnDisk = chapters !== undefined ? missingWanted === 0 : chapterSummary != null ? chapterSummary.missingWanted === 0 : false
  const deleteFilesPlan = useMemo(() => {
    if (!deleteFileIds || !chapters) return null
    const named = new Set(deleteFileIds)
    const paths = new Set(chapters.filter((c) => named.has(c.id) && c.hasFile && c.filePath).map((c) => c.filePath!))
    const affected = chapters.filter((c) => c.hasFile && c.filePath && paths.has(c.filePath))
    return { files: paths.size, others: affected.filter((c) => !named.has(c.id)).length }
  }, [deleteFileIds, chapters])
  const animeMarkers = useMemo(() => mergeAnimeMarkers(series?.animeStart, series?.animeEnd), [series?.animeStart, series?.animeEnd])
  const lastChapterNumber = useMemo(() => {
    if (chapters === undefined) return chapterSummary?.lastChapterNumber ?? null
    const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
    return numbered.length === 0 ? null : Math.max(...numbered)
  }, [chapters, chapterSummary?.lastChapterNumber])
  const animeSpans = useMemo(() => {
    if (lastChapterNumber === null || chapterSortedByRelease) return [] as AnimeSpan[]
    return buildAnimeSpans(animeMarkers, lastChapterNumber)
  }, [animeMarkers, lastChapterNumber, chapterSortedByRelease])
  const animeRanges = useMemo(() => (lastChapterNumber === null ? [] : pairAnimeMarkers(animeMarkers, lastChapterNumber)), [animeMarkers, lastChapterNumber])
  const [foldedSpans, setFoldedSpans] = useState<Set<string>>(new Set())
  const foldsSeeded = useRef(false)
  const chaptersInSpan = useCallback((span: AnimeSpan) => (chapters ?? []).filter((c) => c.number !== null && c.number >= span.from && c.number <= span.to), [chapters])
  useEffect(() => {
    if (progressRows === undefined || animeSpans.length === 0) return
    if (foldsSeeded.current) return
    foldsSeeded.current = true
    const folded = new Set<string>()
    for (const span of animeSpans) {
      const downloaded = chaptersInSpan(span).filter((c) => c.hasFile)
      if (downloaded.length > 0 && downloaded.every((c) => readStateFor(c).read)) { folded.add(span.key) }
    }
    setFoldedSpans(folded)
  }, [progressRows, animeSpans, seriesId, chaptersInSpan, readStateFor])
  const refocusSpan = useRef<string | null>(null)
  const toggleSpanFold = useCallback((key: string) => {
    refocusSpan.current = key
    setFoldedSpans((current) => {
      const next = new Set(current)
      if (!next.delete(key)) next.add(key)
      return next
    })
  }, [])
  useEffect(() => {
    const key = refocusSpan.current
    refocusSpan.current = null
    if (key === null || (document.activeElement && document.activeElement !== document.body)) return
    document.querySelector<HTMLElement>(`[data-span-fold="${CSS.escape(key)}"]`)?.focus()
  }, [foldedSpans])
  const spanForMarker = useCallback(
      (num: number, kind: 'start' | 'end', label: string) =>
          animeSpans.find((s) => kind === 'start' ? s.from === num && s.label === label : !s.openEnded && s.to === num && (s.endLabel ?? s.label) === label),
      [animeSpans],
  )
  const markerRefs = useRef(new Map<string, HTMLElement>())
  const setMarkerRef = useCallback((key: string, el: HTMLElement | null) => {
    if (el) markerRefs.current.set(key, el)
    else markerRefs.current.delete(key)
  }, [])
  const [chapterTable, setChapterTable] = useState<HTMLDivElement | null>(null)
  const [chapterTbody, setChapterTbody] = useState<HTMLTableSectionElement | null>(null)
  const chapterPaperRef = useRef<HTMLDivElement | null>(null)
  const [chapterHead, setChapterHead] = useState<HTMLDivElement | null>(null)
  useEffect(() => {
    if (!chapterHead) return
    let lastHeight = -1
    let settleTimer = 0
    const writePaper = (value: string) => {
      chapterPaperRef.current?.style.setProperty('--chapter-sticky-top', value)
      if (chapterTable) { for (const row of chapterTable.querySelectorAll<HTMLElement>('tr.chapter-volume-row')) { row.style.removeProperty('--chapter-sticky-top') } }
    }
    const sync = (immediatePaper = false) => {
      const height = chapterHead.getBoundingClientRect().height
      if (Math.abs(height - lastHeight) < 0.25) return
      lastHeight = height
      const value = `calc(var(--app-shell-header-offset, 0px) + ${height}px)`
      if (immediatePaper) { writePaper(value); return }
      if (chapterTable) { for (const row of chapterTable.querySelectorAll<HTMLElement>('tr.chapter-volume-row')) { row.style.setProperty('--chapter-sticky-top', value) } }
      window.clearTimeout(settleTimer)
      settleTimer = window.setTimeout(() => writePaper(value), 120)
    }
    sync(true)
    const observer = new ResizeObserver(() => sync(false))
    observer.observe(chapterHead)
    return () => { window.clearTimeout(settleTimer); observer.disconnect() }
  }, [chapterHead, chapterTable])
  const [chapterLayoutByWidth, setChapterLayoutByWidth] = useState<ChapterLayout>('full')
  const [markerSlot, setMarkerSlot] = useState(0)
  const hasAnimeMarkers = animeMarkers.size > 0
  const markerRoom = hasAnimeMarkers ? markerSlot + 18 : 0
  useEffect(() => {
    if (!chapterTable) return
    const observer = new ResizeObserver(([entry]) => {
      chapterColumnRoom.current.panel = entry.contentRect.width
      setChapterLayoutByWidth(chapterLayoutFor(entry.contentRect.width, hiddenChapterColumns, markerRoom))
    })
    observer.observe(chapterTable)
    return () => observer.disconnect()
  }, [chapterTable, hiddenChapterColumns, markerRoom])
  const chapterLayout: ChapterLayout = isMobile ? 'list' : chapterLayoutByWidth
  const chapterRowsAsList = chapterLayout === 'list'
  const chapterTableMinWidth = chapterTableMinWidthFor(chapterColumnWidths, chapterLayout, hiddenChapterColumns)
  const shownColumns = shownChapterColumns(chapterLayout, hiddenChapterColumns)
  const volumeNameSpan = 1 + (hiddenChapterColumns.has('title') ? 0 : 1) + (shownColumns.includes('released') ? 1 : 0)
  const volumeProgressSpan = Math.max(chapterRowsAsList ? 1 : 0, shownColumns.filter((key) => key === 'source' || key === 'status').length)
  const chapterColumnCount = 2 + volumeNameSpan + volumeProgressSpan
  useLayoutEffect(() => {
    chapterColumnRoom.current.layout = chapterLayout
    chapterColumnRoom.current.widths = chapterColumnWidths
    chapterColumnRoom.current.hidden = hiddenChapterColumns
  }, [chapterLayout, chapterColumnWidths, hiddenChapterColumns])
  const [spanLines, setSpanLines] = useState< {
    key: string; spanKey: string; label: string; top: number; height: number; left: number; openStart: boolean; openEnded: boolean;
  }[]>([])
  const hasVolumes = useMemo(() => (chapters ?? []).some((c) => volumeOf(c) !== null), [chapters])
  const groupingDefault = useMemo(() => mostHaveVolumes(chapters ?? []), [chapters])
  const groupingChosen = chapterGroupingPref === 'auto' ? groupingDefault : chapterGroupingPref === 'on'
  const groupingBlockedBy = chapterSortedByRelease ? 'release' : null
  const groupingActive = groupingChosen && hasVolumes && groupingBlockedBy === null
  const setChapterGrouping = (on: boolean) => { const next = on ? 'on' : 'off'; setChapterGroupingPref(next); writeStored(CHAPTER_GROUPING_STORAGE_KEY, next) }
  const prevVolumeGroupsRef = useRef(new Map<string, VolumeGroup>())
  const volumeGroups = useMemo(() => {
    if (!groupingActive) return [] as VolumeGroup[]
    const prev = prevVolumeGroupsRef.current
    const nextCache = new Map<string, VolumeGroup>()
    const groups = groupByVolume(visibleChapters, chapterSortDescending).map((group) => {
      const cached = prev.get(group.key)
      if (
        cached && cached.volume === group.volume && cached.chapters.length === group.chapters.length && cached.chapters.every((c, i) => c === group.chapters[i])
      ) { nextCache.set(group.key, cached); return cached }
      nextCache.set(group.key, group)
      return group
    })
    prevVolumeGroupsRef.current = nextCache
    return groups
  }, [visibleChapters, groupingActive, chapterSortDescending])
  const prevVolumeProgressRef = useRef(new Map<string, ReadonlyMap<number, ChapterProgressDto>>())
  const volumeProgressMaps = useMemo(() => {
    const prev = prevVolumeProgressRef.current
    const nextCache = new Map<string, ReadonlyMap<number, ChapterProgressDto>>()
    for (const group of volumeGroups) {
      const cached = prev.get(group.key)
      let same = Boolean(cached)
      if (same && cached) {
        let count = 0
        for (const c of group.chapters) {
          const cur = readProgress.get(c.id)
          if (cur !== undefined) count++
          if (cached.get(c.id) !== cur) { same = false; break }
        }
        if (same && cached.size !== count) same = false
      }
      if (same && cached) { nextCache.set(group.key, cached) } else {
        const slice = new Map<number, ChapterProgressDto>()
        for (const c of group.chapters) {
          const cur = readProgress.get(c.id)
          if (cur !== undefined) slice.set(c.id, cur)
        }
        nextCache.set(group.key, slice)
      }
    }
    prevVolumeProgressRef.current = nextCache
    return nextCache
  }, [volumeGroups, readProgress])
  const prevVolumeQueueRef = useRef(new Map<string, ReadonlyMap<number, VolumeQueueState>>())
  const volumeQueueMaps = useMemo(() => {
    const prev = prevVolumeQueueRef.current
    const nextCache = new Map<string, ReadonlyMap<number, VolumeQueueState>>()
    for (const group of volumeGroups) {
      const cached = prev.get(group.key)
      let same = Boolean(cached)
      if (same && cached) {
        let count = 0
        for (const c of group.chapters) {
          const cur = volumeQueueStates.get(c.id)
          if (cur !== undefined) count++
          if (cached.get(c.id) !== cur) { same = false; break }
        }
        if (same && cached.size !== count) same = false
      }
      if (same && cached) { nextCache.set(group.key, cached) } else {
        const slice = new Map<number, VolumeQueueState>()
        for (const c of group.chapters) {
          const cur = volumeQueueStates.get(c.id)
          if (cur !== undefined) slice.set(c.id, cur)
        }
        nextCache.set(group.key, slice)
      }
    }
    prevVolumeQueueRef.current = nextCache
    return nextCache
  }, [volumeGroups, volumeQueueStates])
  const renderedRows = useMemo(() => {
    if (groupingActive) {
      const rows: RenderedRow[] = []
      const volumeKeys: string[] = []
      for (const group of volumeGroups) {
        const collapsed = collapsedVolumes.has(group.key)
        volumeKeys.push(group.key)
        rows.push({ kind: 'volume', key: `volume:${group.key}`, group, collapsed })
        if (!collapsed) { for (const chapter of group.chapters) { rows.push({ kind: 'chapter', key: `chapter:${chapter.id}`, chapter }) } }
      }
      return { rows, volumeKeys }
    }
    const visibleSpans = animeSpans .map((span) => ({ span, rows: visibleChapters.filter((c) => c.number !== null && c.number >= span.from && c.number <= span.to) }))
        .filter((s) => s.rows.length > 0)
    const foldedNow = visibleSpans.filter((s) => foldedSpans.has(s.span.key))
    const emitted = new Set<string>()
    const swallowed = new Set<number>()
    for (const { rows } of foldedNow) { for (const c of rows) swallowed.add(c.id) }
    const out: RenderedRow[] = []
    for (const c of visibleChapters) {
      if (swallowed.has(c.id)) {
        const owner = foldedNow.find((s) => s.rows.some((r) => r.id === c.id))
        if (owner && !emitted.has(owner.span.key)) { emitted.add(owner.span.key); out.push({ kind: 'span', key: `span:${owner.span.key}`, span: owner.span, rows: owner.rows }) }
        continue
      }
      out.push({ kind: 'chapter', key: `chapter:${c.id}`, chapter: c })
    }
    return { rows: out, volumeKeys: NO_VOLUME_KEYS }
  }, [visibleChapters, animeSpans, foldedSpans, groupingActive, volumeGroups, collapsedVolumes])
  const pruneCollapseRef = useRef({ collapsedVolumes, groupingActive })
  useEffect(() => {
    const prev = pruneCollapseRef.current
    const collapseChanged = prev.collapsedVolumes !== collapsedVolumes || prev.groupingActive !== groupingActive
    pruneCollapseRef.current = { collapsedVolumes, groupingActive }
    const hidden = new Set<number>()
    if (collapseChanged) { for (const group of volumeGroups) { if (collapsedVolumes.has(group.key)) for (const c of group.chapters) hidden.add(c.id) } }
    const shown = new Set<number>()
    for (const c of visibleChapters) if (!hidden.has(c.id)) shown.add(c.id)
    setSelected((s) => pruneSelection(s, shown))
  }, [visibleChapters, volumeGroups, collapsedVolumes, groupingActive])
  const highestReadChapter = useMemo(() => {
    if (chapters === undefined) return chapterSummary?.highestReadChapter ?? null
    let max: number | null = null
    for (const c of chapters) {
      if (c.number === null || !readStateFor(c).read) continue
      if (max === null || c.number > max) max = c.number
    }
    return max
  }, [chapters, readStateFor, chapterSummary?.highestReadChapter])
  const chapterPageSize = chapterPageSizePreference === 'all' ? Math.max(1, renderedRows.rows.length) : Number(chapterPageSizePreference)
  const chapterPages = useMemo(() => {
    const rows = renderedRows.rows
    const pages: RenderedRow[][] = []
    if (!groupingActive) {
      for (let i = 0; i < rows.length; i += chapterPageSize) pages.push(rows.slice(i, i + chapterPageSize))
      return pages
    }
    let current: RenderedRow[] = []
    let header: RenderedRow | null = null
    for (const row of rows) {
      if (current.length >= chapterPageSize) {
        const last = current[current.length - 1]
        const carried = current.length > 1 && last.kind === 'volume' && !last.collapsed ? [current.pop()!] : []
        pages.push(current)
        current = header !== null && carried.length === 0 && row.kind === 'chapter' ? [header] : carried
      }
      if (row.kind === 'volume') header = row
      current.push(row)
    }
    if (current.length > 0) pages.push(current)
    return pages
  }, [renderedRows.rows, chapterPageSize, groupingActive])
  const chapterPageCount = Math.max(1, chapterPages.length)
  const chapterPageLabels = useMemo(() => {
    let offset = 0
    return Array.from({ length: chapterPageCount }, (_, index) => {
      const rows = chapterPages[index] ?? NO_ROWS
      const start = offset + 1
      offset += rows.length
      const numbers = rows.flatMap((row) => {
        const chapters = row.kind === 'chapter' ? [row.chapter] : row.kind === 'span' ? row.rows : row.collapsed ? row.group.chapters : []
        return chapters.flatMap((chapter) => (chapter.number === null ? [] : [chapter.number]))
      })
      if (numbers.length === 0) { const end = offset; return t`Items ${start}–${end}` }
      const first = Math.min(...numbers)
      const last = Math.max(...numbers)
      return first === last ? String(first) : `${first}–${last}`
    })
  }, [chapterPages, chapterPageCount, t, i18n.locale])
  const currentChapterPage = Math.min(chapterPage, chapterPageCount)
  const pagedRows = chapterPages[currentChapterPage - 1] ?? NO_ROWS
  const shownRows = tab === 'chapters' ? pagedRows : NO_ROWS
  const layoutResetKey = `${chapterLayout}|${serializeHiddenColumns(hiddenChapterColumns)}`
  const tableWindowActive = shownRows.length > CHAPTER_WINDOW_THRESHOLD
  const offsetOfRef = useRef<(index: number) => number>(() => 0)
  const scheduleStickyRef = useRef<() => void>(() => {})
  const scheduleSpansRef = useRef<() => void>(() => {})
  const onTableWindowChange = useCallback(() => { scheduleStickyRef.current(); scheduleSpansRef.current() }, [])
  useEffect(() => {
    if (!chapterTable || !groupingActive) return
    let frame = 0
    let cachedStickAt: number | null = null
    const headings = () => [...chapterTable.querySelectorAll<HTMLElement>('tr.chapter-volume-row')]
    const stuckHeading = (rows: HTMLElement[]) => {
      if (rows.length === 0) return null
      cachedStickAt ??= parseFloat(getComputedStyle(rows[0]).top) || 0
      return rows.findLast((row) => row.getBoundingClientRect().top <= cachedStickAt! + 1) ?? null
    }
    const update = () => {
      frame = 0
      const rows = headings()
      if (rows.length <= 1) {
        if (rows.length === 1) rows[0].removeAttribute('data-covered')
        return
      }
      const stuck = stuckHeading(rows)
      const stuckIndex = stuck ? rows.indexOf(stuck) : -1
      rows.forEach((row, i) => row.toggleAttribute('data-covered', i < stuckIndex))
    }
    const schedule = () => { if (frame === 0) frame = requestAnimationFrame(update) }
    scheduleStickyRef.current = schedule
    const onResize = () => { cachedStickAt = null; schedule() }
    const revealFocus = (event: FocusEvent) => {
      const el = event.target
      if (!(el instanceof HTMLElement) || el.closest('tr.chapter-volume-row')) return
      const stuck = stuckHeading(headings())
      if (!stuck) return
      const overlap = stuck.getBoundingClientRect().bottom + 8 - el.getBoundingClientRect().top
      if (overlap <= 0) return
      let scroller: HTMLElement | null = el.parentElement
      while (scroller && !(/(auto|scroll)/.test(getComputedStyle(scroller).overflowY) && scroller.scrollHeight > scroller.clientHeight)) { scroller = scroller.parentElement }
      ;(scroller ?? document.scrollingElement ?? document.documentElement).scrollBy({ top: -overlap })
    }
    document.addEventListener('scroll', schedule, { capture: true, passive: true })
    window.addEventListener('resize', onResize, { passive: true })
    chapterTable.addEventListener('focusin', revealFocus)
    schedule()
    return () => {
      scheduleStickyRef.current = () => {}
      document.removeEventListener('scroll', schedule, { capture: true })
      window.removeEventListener('resize', onResize)
      chapterTable.removeEventListener('focusin', revealFocus)
      cancelAnimationFrame(frame)
    }
  }, [chapterTable, groupingActive, shownRows])
  const chapterRowsLoading = chapters === undefined
  useEffect(() => { setChapterPage(1); selectAnchor.current = null }, [chapterFilter, chapterSort, chapterSearch, chapterPageSizePreference, groupingActive])
  useEffect(() => { if (chapterPage > chapterPageCount) setChapterPage(chapterPageCount) }, [chapterPage, chapterPageCount])
  const [revealChapter, setRevealChapter] = useState<{ id: number | null; phase: 'find' | 'scroll' } | null>(null)
  const showChapterInTable = (chapterId: number | null) => { changeTab('chapters'); setRevealChapter({ id: chapterId, phase: 'find' }) }
  useEffect(() => {
    if (!revealChapter || revealChapter.phase !== 'find' || tab !== 'chapters' || chapters === undefined) return
    if (deferredChapterSearch !== chapterSearch) return
    const id = revealChapter.id
    if (id === null) { setRevealChapter(null); chapterTable?.scrollIntoView({ behavior: scrollBehavior(), block: 'start' }); return }
    const rows = renderedRows.rows
    const key = `chapter:${id}`
    if (!rows.some((r) => r.key === key)) {
      const volume = rows.find((r) => r.kind === 'volume' && r.collapsed && r.group.chapters.some((c) => c.id === id))
      if (volume?.kind === 'volume') return toggleVolume(volume.group.key)
      const span = rows.find((r) => r.kind === 'span' && r.rows.some((c) => c.id === id))
      if (span?.kind === 'span') return toggleSpanFold(span.span.key)
      if (chapterFilter !== 'all' || chapterSearch !== '') { setChapterFilterPreference('all'); setChapterSearch(''); return }
      setRevealChapter(null)
      return
    }
    const page = chapterPages.findIndex((rowsOnPage) => rowsOnPage.some((r) => r.key === key))
    if (page >= 0 && page + 1 !== chapterPage) setChapterPage(page + 1)
    setRevealChapter({ id, phase: 'scroll' })
  }, [revealChapter, tab, chapters, renderedRows, chapterPages, chapterPage, chapterFilter, chapterSearch, deferredChapterSearch, toggleVolume, toggleSpanFold, chapterTable])
  useEffect(() => {
    if (!revealChapter || revealChapter.phase !== 'scroll' || !chapterTbody) return
    const index = shownRows.findIndex((r) => r.key === `chapter:${revealChapter.id}`)
    if (index < 0) return
    setRevealChapter(null)
    if (tableWindowActive) {
      const top = chapterTbody.getBoundingClientRect().top + pageScrollTop() + offsetOfRef.current(index)
      scrollPageTo(Math.max(0, top - pageViewportHeight() / 3))
    }
    requestAnimationFrame(() =>
      requestAnimationFrame(() => {
        const row = chapterTbody.querySelector<HTMLElement>(`tr[data-row-idx="${index}"]`)
        if (!row) return
        row.scrollIntoView({ behavior: scrollBehavior(), block: 'center' })
        row.querySelector<HTMLElement>('a[href], button')?.focus({ preventScroll: true })
        row.setAttribute('data-found', '')
        window.setTimeout(() => row.removeAttribute('data-found'), 1400)
      }),
    )
  }, [revealChapter, shownRows, chapterTbody, tableWindowActive])
  const rangeUnits = useMemo(
      () =>
          shownRows.map((r) =>
              r.kind === 'chapter' ? { ids: [r.chapter.id] } : r.kind === 'span' ? { ids: r.rows.map((c) => c.id) } : { ids: r.collapsed ? r.group.chapters.map((c) => c.id) : [] },
          ),
      [shownRows],
  )
  useEffect(() => { setMarkerSlot(0) }, [animeSpans])
  useLayoutEffect(() => {
    const wrap = chapterTable
    if (!wrap) return
    if (animeSpans.length === 0) { setSpanLines((current) => (current.length === 0 ? current : [])); return }
    let frame = 0
    const measure = () => {
      frame = 0
      if (document.body.classList.contains('column-resizing')) return
      const wrapRect = wrap.getBoundingClientRect()
      if (wrapRect.height === 0) return
      let slot = Math.max(24, markerSlot)
      for (const group of wrap.querySelectorAll<HTMLElement>('.chapter-span-markers')) { slot = Math.max(slot, group.offsetWidth) }
      setMarkerSlot((current) => (current >= slot ? current : slot))
      const next: typeof spanLines = []
      const runs: HTMLElement[][] = [[]]
      for (const row of wrap.querySelectorAll<HTMLElement>('tbody tr')) {
        if (row.classList.contains('chapter-virtual-spacer')) continue
        if (row.classList.contains('chapter-volume-row')) {
          if (runs[runs.length - 1].length > 0) runs.push([])
          continue
        }
        const cell = row.querySelector<HTMLElement>('.chapter-cell[data-chapter-number]')
        if (cell) runs[runs.length - 1].push(cell)
      }
      for (const span of animeSpans) {
        if (span.openEnded || (!groupingActive && foldedSpans.has(span.key))) continue
        const startBadge = markerRefs.current.get(`${span.key}:start`)
        const endBadge = markerRefs.current.get(`${span.key}:end`)
        for (const [run, runCells] of runs.entries()) {
          const cells = runCells.filter((cell) => { const number = Number(cell.dataset.chapterNumber); return number >= span.from && number <= span.to })
          if (cells.length === 0) continue
          const inRun = (el: HTMLElement | undefined) => (el && cells.some((cell) => cell.contains(el)) ? el : undefined)
          const startEl = inRun(startBadge)
          const endEl = inRun(endBadge)
          const topEl = chapterSortDescending ? endEl : startEl
          const bottomEl = chapterSortDescending ? startEl : endEl
          const top = topEl ? topEl.getBoundingClientRect().bottom - wrapRect.top + 2 : cells[0].getBoundingClientRect().top - wrapRect.top
          const bottom = bottomEl ? bottomEl.getBoundingClientRect().top - wrapRect.top - 2 : cells[cells.length - 1].getBoundingClientRect().bottom - wrapRect.top
          if (bottom - top < 4) continue
          const anchor = startEl ?? endEl
          const holder = anchor?.closest('.chapter-span-markers')
          const left = holder
              ? (() => { const holderRect = holder.getBoundingClientRect(); return holderRect.left - wrapRect.left + holderRect.width / 2 })()
              : (() => { const cellRect = cells[0].getBoundingClientRect(); return cellRect.right - wrapRect.left - 8 - slot / 2 })()
          next.push({ key: `${span.key}:${run}`, spanKey: span.key, label: span.label, top, height: bottom - top, left, openStart: !topEl, openEnded: !bottomEl })
        }
      }
      setSpanLines((current) =>
          current.length === next.length &&
          current.every((c, i) =>
              c.key === next[i].key && c.label === next[i].label && c.top === next[i].top && c.height === next[i].height && c.left === next[i].left && c.openStart === next[i].openStart && c.openEnded === next[i].openEnded,
          )
              ? current
              : next,
      )
    }
    const schedule = () => { if (frame === 0) frame = requestAnimationFrame(measure) }
    scheduleSpansRef.current = schedule
    schedule()
    const observer = new ResizeObserver(schedule)
    observer.observe(wrap)
    const table = wrap.querySelector('table')
    if (table) observer.observe(table)
    const viewport = wrap.querySelector<HTMLElement>('[data-scrollarea-viewport], .mantine-ScrollArea-viewport')
    viewport?.addEventListener('scroll', schedule, { passive: true })
    return () => {
      scheduleSpansRef.current = () => {}
      if (frame !== 0) cancelAnimationFrame(frame)
      observer.disconnect()
      viewport?.removeEventListener('scroll', schedule)
    }
  }, [chapterTable, animeSpans, foldedSpans, groupingActive, shownRows, markerSlot, chapterSortDescending, chapterColumnWidths, chapterLayout, hiddenChapterColumns])
  const chapterSearchInput = chapters && chapters.length > 0 && (
      <SearchInput
        className="chapter-search" size={isMobile ? undefined : 'xs'} mt={isMobile ? -8 : undefined} value={chapterSearch}
        onChange={(event) => setChapterSearch(event.currentTarget.value)} onClear={() => setChapterSearch('')}
        placeholder={t`Search by chapter number or title`} aria-label={t`Search chapters`}
      />
  )
  const setChaptersState = useSetChaptersState(seriesId)
  const applyReadState = (chapterIds: number[], state: ChapterReadState, done?: () => void) => {
    if (chapterIds.length === 0) return
    setChaptersState.mutate(
        { chapterIds, state },
        {
          onSuccess: (r) => {
            const message =
                state === 'watched'
                    ? plural(r.updated, { one: 'Marked watched: # chapter', other: 'Marked watched: # chapters' })
                    : state === 'read'
                        ? plural(r.updated, { one: 'Marked read: # chapter', other: 'Marked read: # chapters' })
                        : plural(r.updated, { one: 'Marked unread: # chapter', other: 'Marked unread: # chapters' })
            notify.ok(message)
            done?.()
          },
        },
    )
  }
  const applyWanted = (chapterIds: number[], wanted: boolean) => {
    if (chapterIds.length === 0) return
    setChaptersWanted.mutate(
        { chapterIds, wanted },
        {
          onSuccess: (r) =>
              notify.ok(
                  wanted
                      ? plural(r.updated, { one: 'Want # chapter', other: 'Want # chapters' })
                      : plural(r.updated, { one: 'No longer want # chapter', other: 'No longer want # chapters' }),
              ),
        },
    )
  }
  const chapterRowActions = useStableActions<ChapterRowActions>({
    clickRow: clickChapterRow,
    toggleWanted: (chapterId, wanted) => toggleWanted.mutate({ chapterId, wanted }),
    setRead: (chapterId, read) => setRead.mutate({ chapterId, read }),
    link: (chapterId) => setLinkChapterIds([chapterId]),
    download: (chapterId, chapterLbl) => {
      if (downloadingChapterIds.has(chapterId)) return
      setDownloadingChapterIds((prev) => { const next = new Set(prev); next.add(chapterId); return next })
      void search .mutateAsync(chapterId) .then(() => notify.ok(staticT`Queued ${chapterLbl}`)) .catch(() => {})
        .finally(() => {
          setDownloadingChapterIds((prev) => {
            if (!prev.has(chapterId)) return prev
            const next = new Set(prev)
            next.delete(chapterId)
            return next
          })
        })
    },
    pickChapter: setPickChapter,
    upgradeNow: (chapterId) =>
      upgradeChapterNow.mutate(chapterId, {
        onSuccess: (result) => { setUpgradeNowResult(result); setUpgradeNowModalOpen(true) },
        onError: (error) => { notify.err(error instanceof ApiError && error.status === 409 ? staticT`A scan is already running` : staticT`Couldn't run the scan`,) },
      }),
    setTrusted: (fileId, trusted) => setFileTrusted.mutate({ fileId, trusted }),
    deleteFile: (chapterId) => setDeleteFileIds([chapterId]),
    saveOffline: (chapterId) => void saveChaptersOffline([{ chapterId, seriesId }]),
    removeOffline: (chapterId) => {
      const chapter = chapters?.find((c) => c.id === chapterId)
      const label = chapter ? chapterLabel(chapter) : staticT`Chapter ${chapterId}`
      removeOfflineChapter(chapterId, label, series?.displayTitle ?? '')
    },
    openNotes: (chapterId) => setNotesPanel({ chapterId, open: true }),
    toggleSpanFold,
    setMarkerRef,
  })
  const spanRowActions = useStableActions<ChapterSpanRowActions>({
    applyWanted, applyReadState, selectChapters: (ids) => { setSelectMode(true); selectAnchor.current = null; setSelected(new Set(ids)) }, toggleSpanFold,
  })
  const volumeRowActions = useStableActions<ChapterVolumeRowActions>({
    applyWanted,
    applyReadState,
    download: (chapterIds) => {
      if (archived || chapterIds.length === 0) return
      downloadChapters.mutate(chapterIds, {
        onSuccess: (r) =>
          r.queued > 0
            ? notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
            : notify.info(r.error ?? staticT`Nothing to queue, those chapters are already on disk`),
      })
    },
    selectChapters: (ids) => { setSelectMode(true); selectAnchor.current = null; setSelected(new Set(ids)) },
    toggleVolume,
  })
  const nextChapter = useMemo(
      () => {
        if (chapters) { const next = chapters.find((c) => c.id === continueAt?.chapterId) ?? null; return next ? chapterLabel(next) : null }
        const summaryNext = chapterSummary?.nextChapter
        if (summaryNext && summaryNext.id === continueAt?.chapterId) { return chapterLabel(summaryNext as ChapterDto) }
        return null
      },
      [chapters, chapterSummary?.nextChapter, continueAt?.chapterId, i18n.locale]
  )
  const actionRow = useRef<HTMLDivElement>(null)
  const downloadName = missingWanted > 0 ? t`Download ${missingWanted} wanted` : t`Download all wanted`
  const fold = useRowFold(actionRow, 4, `${nextChapter}|${continueAt?.page ?? -1}|${missingWanted}|${allWantedOnDisk}|${lastPages.available}|${i18n.locale}`, heroBeside)
  const location = useLocation()
  const arrivedLucky = Boolean((location.state as { lucky?: boolean } | null)?.lucky)
  const [lucky, setLucky] = useState(arrivedLucky)
  const { data: library } = useSeries(lucky)
  const luckyPool = useMemo(
    () => activeSeries(library ?? []) .filter((s) => s.id !== seriesId && isUnfinished(s)) .map((s) => ({ key: String(s.id), title: s.displayTitle, coverUrl: s.coverUrl })),
    [library, seriesId],
  )
  const luckyPill = lucky ? (
    <LuckyButton
      variant="pill" candidates={luckyPool} onPick={(next) => { navigate(`/series/${next}`, { state: { lucky: true }, replace: true }) }}
      onDismiss={() => { setLucky(false); navigate({ pathname: location.pathname, search: location.search }, { replace: true, state: null }) }}
    />
  ) : null
  const filterCounts = useMemo(() => {
    if (!chapters) {
      return {
        wanted: 0, missing: 0, fileMissing: chapterSummary?.fileMissingCount ?? 0, downloaded: 0, unread: 0, specials: 0, main: 0, read: 0,
        cutoffUnmet: 0, skipped: 0, delisted: 0, delistedWithFileIds: chapterSummary?.delistedWithFileIds ?? NO_CHAPTER_IDS,
      }
    }
    let wanted = 0
    let missing = 0
    let fileMissing = 0
    let downloaded = 0
    let unread = 0
    let specials = 0
    let main = 0
    let read = 0
    let cutoffUnmet = 0
    let skipped = 0
    let delisted = 0
    const delistedWithFileIds: number[] = []
    for (const c of chapters) {
      if (chapterFilters.wanted(c)) wanted++
      if (chapterFilters.missing(c)) missing++
      if (chapterFilters.fileMissing(c)) fileMissing++
      if (chapterFilters.downloaded(c)) downloaded++
      if (filters.unread(c)) unread++
      if (chapterFilters.specials(c)) specials++
      else main++
      if (filters.read(c)) read++
      if (chapterFilters.cutoffUnmet(c)) cutoffUnmet++
      if (filters.skipped(c)) skipped++
      if (chapterFilters.delisted(c)) {
        delisted++
        if (c.hasFile) delistedWithFileIds.push(c.id)
      }
    }
    return { wanted, missing, fileMissing, downloaded, unread, specials, main, read, cutoffUnmet, skipped, delisted, delistedWithFileIds }
  }, [chapters, filters, chapterSummary?.fileMissingCount, chapterSummary?.delistedWithFileIds])
  if (isLoading) { return <SurfaceFrame width="full" pageStyle="editorial" className="series-page"> <SeriesHeroSkeleton /> {luckyPill} </SurfaceFrame> }
  if (!series && isOfflineUnavailable(seriesError)) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
            art="offline" headingOrder={1} title={t`Not available offline`}
            description={t`This series isn't saved on this device. It opens again as soon as Maki can reach the server.`}
            actionLabel={t`Back to library`} actionTo="/library" actionIcon={<IconArrowLeft size={16} />}
          />
        </SurfaceFrame>
    )
  }
  if (!series) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
            art="missing" headingOrder={1} code={`#${id}`} title={t`Series not found`} actionLabel={t`Back to library`} actionTo="/library" actionIcon={<IconArrowLeft size={16} />}
            secondaryActionLabel={can('AddSeries') ? t`Search MangaBaka` : undefined} secondaryActionTo="/add" secondaryActionIcon={<IconSearch size={16} />}
          />
        </SurfaceFrame>
    )
  }
  const status = seriesStatusVisual(series.status)
  const contentRating = contentRatingVisual(series.contentRating)
  const altTitles = readableTitles(series.altTitles ?? [], i18n.locale)
  const releaseSearchTitles = [series.title, ...otherTitles(altTitles, series.originalTitle, series.title).map((x) => x.title)].slice(0, 6)
  const synopsis = splitSynopsis(cleanSynopsis(series.overview))
  const seriesTagNames = providerTags.length > 0 ? providerTags.map((tag) => tag.name) : series.metadataTags
  const synopsisSource = synopsis.source
  const synopsisExtras = (synopsis.notes.length > 0 || synopsisSource) && (
      <div className="series-synopsis-extras">
        {synopsis.notes.length > 0 && (<ul className="series-synopsis-notes"> {synopsis.notes.map((note, i) => <li key={i}>{note}</li>)} </ul>)}
        {synopsisSource && (<Text size="xs" c="var(--ink-4)"><Trans>Source: {synopsisSource}</Trans></Text>)}
      </div>
  )
  const seriesTitle = series.title
  const scanSeriesForUpgrades = () =>
    runUpgradeScan.mutate(seriesId, {
      onSuccess: () => { notify.ok(staticT`Scan started`) },
      onError: (error) => { notify.err(error instanceof ApiError && error.status === 409 ? staticT`A scan is already running` : staticT`Couldn't start the scan`,) },
    })
  const searchSeriesVolumes = () =>
    runVolumeSearch.mutate(seriesId, {
      onSuccess: (result) => { notify.ok(isVolumeSearchStarted(result) ? staticT`Volume search started` : volumeSearchResultText(renderLabel, result)) },
      onError: (error) => { notify.err(error instanceof ApiError && error.status === 409 ? staticT`A scan is already running` : staticT`Couldn't start the volume search`,) },
    })
  const wantedFilterCount = filterCounts.wanted
  const missingFilterCount = filterCounts.missing
  const fileMissingFilterCount = filterCounts.fileMissing
  const downloadedFilterCount = filterCounts.downloaded
  const unreadFilterCount = filterCounts.unread
  const specialsFilterCount = filterCounts.specials
  const mainFilterCount = filterCounts.main
  const readFilterCount = filterCounts.read
  const cutoffUnmetFilterCount = filterCounts.cutoffUnmet
  const skippedFilterCount = filterCounts.skipped
  const delistedFilterCount = filterCounts.delisted
  const delistedWithFileIds = filterCounts.delistedWithFileIds
  if (delistedWithFileIds.length > 0 && delistedWithFileIds.join() !== alertDelistedIds.join()) { setAlertDelistedIds(delistedWithFileIds) }
  const selectionHasDelisted = selected.size > 0 && (chapters ?? []).some((c) => c.delistedAt && selected.has(c.id))
  const selectedCount = selected.size
  const notesChapter = notesPanel ? chapters?.find((c) => c.id === notesPanel.chapterId) : undefined
  const notesChapterRead = notesChapter ? readStateFor(notesChapter) : null
  const visibleAllCount = visibleChapters.length
  const visibleMainCount = visibleMain.length
  const visibleSpecialsCount = visibleSpecials.length
  const currentPageLabel = chapterPageLabels[currentChapterPage - 1]
  const chapterFilterData = chapters
      ? [
        { value: 'all', label: t`All` }, { value: 'wanted', label: t`Wanted (${wantedFilterCount})` }, { value: 'missing', label: t`Not downloaded (${missingFilterCount})` },
        ...(fileMissingFilterCount > 0 ? [{ value: 'fileMissing', label: t`File missing (${fileMissingFilterCount})` }] : []),
        ...(delistedFilterCount > 0 ? [{ value: 'delisted', label: t`Delisted (${delistedFilterCount})` }] : []),
        { value: 'downloaded', label: t`Downloaded (${downloadedFilterCount})` },
        ...(canFilterUnread ? [{ value: 'unread', label: progressRows ? t`Unread (${unreadFilterCount})` : t`Unread` }] : []),
        ...(hasSpecials ? [{ value: 'main', label: t`Main (${mainFilterCount})` }] : []), { value: 'specials', label: t`Specials (${specialsFilterCount})` },
        ...(cutoffUnmetChipVisible ? [{ value: 'cutoffUnmet', label: t`Cutoff unmet (${cutoffUnmetFilterCount})` }] : []),
        ...(readTracking && skippedFilterCount > 0 ? [{ value: 'skipped', label: t`Skipped (${skippedFilterCount})` }] : []),
      ]
      : []
  const { total: chaptersCounted } = progress
  const chaptersHave = Math.max(0, progress.have - fileMissingFilterCount)
  const readInTotal = readFilterCount
  const wantedColumnTip = t`Switch on for chapters you want. They count toward the series total and can be downloaded. Chapters you already have count either way.`
  const chapterFilterTips: Record<string, string> = {
    wanted: t`Chapters with Wanted switched on, downloaded or not.`, missing: t`Chapters with no file on disk, leaving out files that were deleted on purpose.`,
    fileMissing: t`Chapters whose file the last health scan couldn't find on disk.`,
  }
  const chapterFilterChips = chapterFilterData.map((o) => {
    const active = o.value === chapterFilter
    const chip = (
        <button
          key={o.value} type="button" role="radio" aria-checked={active} tabIndex={active ? 0 : -1} className="tag-chip tnum"
          data-interactive data-active={active || undefined} onClick={() => setChapterFilter(o.value)}
        >
          {o.label}
        </button>
    )
    return chapterFilterTips[o.value] ? (<HoverTooltip key={o.value} label={chapterFilterTips[o.value]} maw={260}>{chip}</HoverTooltip>) : chip
  })
  const queueNext = (count: number) => {
    downloadNext.mutate(
        { seriesId, count },
        {
          onSuccess: (r) => {
            setNextCountOpen(false)
            if (r.queued > 0) notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
            else notify.info(staticT`Nothing left to queue. Every wanted chapter is on disk or already queued.`)
          },
        },
    )
  }
  const queueAllWanted = () =>
      searchMissing.mutate(seriesId, { onSuccess: (r) => notify.ok(plural(r.queued, { one: 'Queued # missing chapter', other: 'Queued # missing chapters' })), })
  const requestQueueAllWanted = () => {
    if (missingWanted >= LARGE_WANTED_DOWNLOAD_THRESHOLD || (canDownload && pendingProposal)) { setDownloadAllConfirmOpen(true); return }
    queueAllWanted()
  }
  const submitRating = (value: number | null) => {
    if (!series) return
    rateSeries.rate(series, value, (soFar, undo) => {
      const rating = value === null ? null : formatRating(value)
      const message = rating === null ? staticT`Rating cleared` : soFar ? staticT`Rated ${rating}/10 so far` : staticT`Rated ${rating}/10`
      if (ratingToast.current) notifications.hide(ratingToast.current)
      if (!undo) { ratingToast.current = null; notify.ok(message); return }
      const id = notifications.show({
        color: 'var(--ok)',
        withAction: true,
        message: (
            <Group gap="xs" wrap="nowrap" justify="space-between">
              <Text size="sm">{message}</Text>
              <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={() => { notifications.hide(id); ratingToast.current = null; undo() }}>
                <Trans>Undo</Trans>
              </Button>
            </Group>
        ),
      })
      ratingToast.current = id
    })
  }
  const keepRating = () =>
      finalizeRating.mutate(
          { seriesId },
          {
            onSuccess: ({ rating: kept }) => {
              if (kept == null) return
              const rating = formatRating(kept)
              notify.ok(staticT`Rated ${rating}/10`)
            },
          },
      )
  const markAnimeWatched = (coveredTo: number) =>
      applyAnimeResume.mutate(
          { markWatched: true, coveredTo },
          {
            onSuccess: (result) => { const to = result.coveredTo; okToast(<Trans>Marked ch. 1 to {to} watched</Trans>) },
          },
      )
  const readFromAnime = () => {
    if (!animeResume) return
    const resumeAt = animeResume.resumeAt
    applyAnimeResume.mutate(
        { markWatched: false },
        {
          onSuccess: (result) => {
            const chapterId = result.resumeChapterId ?? animeResume.resumeChapterId
            if (animeResume.resumeDownloaded && chapterId != null) { navigate(`/read/${chapterId}`) } else {
              changeTab('chapters')
              notify.info(staticT`Chapter ${resumeAt} is not downloaded yet`)
            }
          },
        },
    )
  }
  const dismissAnimeResume = async () => {
    try { await dismissAnimeResumeMutation.mutateAsync({}) } catch (error) { errToast(errorText(error)); return }
    const performUndo = async () => {
      notifications.update({
        id,
        autoClose: false,
        message: (
          <Group gap="xs" wrap="nowrap" justify="space-between">
            <Text size="sm"><Trans>Won't suggest resuming from this anime again.</Trans></Text>
            <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} loading disabled><Trans>Undo</Trans></Button>
          </Group>
        ),
      })
      try { await dismissAnimeResumeMutation.mutateAsync({ undo: true }); notifications.hide(id) } catch (error) {
        const reason = errorText(error)
        notifications.update({
          id,
          color: 'var(--danger)',
          autoClose: false,
          message: (
            <Group gap="xs" wrap="nowrap" justify="space-between">
              <Text size="sm"><Trans>Undo failed: {reason}</Trans></Text>
              <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={performUndo}><Trans>Retry</Trans></Button>
            </Group>
          ),
        })
      }
    }
    const id = notifications.show({
      autoClose: 8000,
      withAction: true,
      message: (
        <Group gap="xs" wrap="nowrap" justify="space-between">
          <Text size="sm"><Trans>Won't suggest resuming from this anime again.</Trans></Text>
          <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={performUndo}><Trans>Undo</Trans></Button>
        </Group>
      ),
    })
  }
  const closeRemoveChapters = () => { setDeleteChaptersModalOpen(false); setBinRefused(null) }
  const removeChapters = (permanent = false) =>
    deleteChapters.mutate(
      { chapterIds: [...selected], permanent },
      {
        onSuccess: (r) => { notify.ok(plural(r.deleted, { one: 'Removed # chapter', other: 'Removed # chapters' })); closeRemoveChapters(); exitSelectMode() },
        onError: onBinRefused('chapters'),
      },
    )
  const closeDeleteFiles = () => { setDeleteFileIds(null); setBinRefused(null) }
  const deleteFilesOf = (permanent = false) =>
    deleteChapterFiles.mutate(
      { chapterIds: deleteFileIds ?? [], permanent },
      {
        onSuccess: (r) => {
          const gone = r.deleted + r.kept
          if (gone > 0) {
            notify.ok(
              permanent
                ? plural(gone, { one: 'Deleted # file', other: 'Deleted # files' })
                : plural(gone, { one: 'Moved # file to the recycle bin', other: 'Moved # files to the recycle bin' }),
            )
          }
          if (r.failed > 0) {
            notify.err(
              plural(r.failed, {
                one: "Couldn't delete # file, check the log",
                other: "Couldn't delete # files, check the log",
              }),
            )
          }
          closeDeleteFiles()
          if (selectMode) exitSelectMode()
        },
        onError: onBinRefused('files'),
      },
    )
  const removeSeries = (permanent = false) =>
    deleteSeries.mutate(
      { id: series.id, deleteFiles: deleteSeriesFiles, permanent },
      {
        onSuccess: () => { notify.ok(staticT`Series removed`); navigate('/library') }, onError: onBinRefused('series'),
      },
    )
  const openArchiveDialog = () => { setArchiveRemoveFiles(false); setLeavingRating(null); setBinRefused(null); setArchiveModalOpen(true) }
  const restoreArchived = (redownloadRemoved: boolean) =>
    restoreSeries.mutate(
      { id: series.id, redownloadRemoved },
      {
        onSuccess: (result) => { setRestoreModalOpen(false); showRestoreResult(result, redownloadRemoved) },
      },
    )
  const restoreFromMenu = () => series.chapterFileCount === 0 && series.removedChapterCount > 0 ? setRestoreModalOpen(true) : restoreArchived(false)
  const removeArchivedSeriesFiles = (permanent = false) =>
    removeArchivedFiles.mutate(
      { id: series.id, permanent },
      {
        onSuccess: () => { setRemoveFilesModalOpen(false); setBinRefused(null); notify.ok(staticT`Files removed`) }, onError: onBinRefused('archiveFiles'),
      },
    )
  const archived = series.archivedAt != null
  const archivedReason = archived ? t`Archived series are not checked against sources. Restore it first.` : null
  const archivedBy = archived && !singleUser && me != null && series.archivedByUserId === me.id ? (me.displayName ?? me.userName) : null
  type ChapterBulkAction =  { key: string; label: ReactNode; icon: ReactNode; run: () => void; loading?: boolean; disabled?: boolean }
  const chapterPrimaryActions: ChapterBulkAction[] = [
    ...(canDownload
      ? [{
          key: 'download',
          label: <Trans>Download</Trans>,
          icon: <IconDownload size={16} />,
          disabled: archived,
          loading: downloadChapters.isPending,
          run: () => {
            if (archived) return
            downloadChapters.mutate([...selected], {
              onSuccess: (r) =>
                r.queued > 0
                  ? notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
                  : notify.info(r.error ?? staticT`Nothing to queue, those chapters are already on disk`),
            })
          },
        }]
      : []),
    ...(readTracking
      ? [{
        key: 'read', label: <Trans>Mark read</Trans>, icon: <IconEyeCheck size={16} />,
        loading: setChaptersState.isPending && setChaptersState.variables?.state === 'read', run: () => applyReadState([...selected], 'read'),
      }]
      : []),
    ...(canEditMetadata
      ? [{
        key: 'want', label: <Trans>Want</Trans>, icon: <IconEye size={16} />,
        loading: setChaptersWanted.isPending && setChaptersWanted.variables?.wanted === true, run: () => applyWanted([...selected], true),
      }]
      : []),
  ]
  const chapterMoreGroups: ChapterBulkAction[][] = [
    readTracking
      ? [
          {
            key: 'unread', label: <Trans>Mark unread</Trans>, icon: <IconEyeOff size={16} />,
            loading: setChaptersState.isPending && setChaptersState.variables?.state === 'unread', run: () => applyReadState([...selected], 'unread'),
          },
          {
            key: 'watched', label: <Trans>Mark watched</Trans>, icon: <IconDeviceTv size={16} />,
            loading: setChaptersState.isPending && setChaptersState.variables?.state === 'watched', run: () => applyReadState([...selected], 'watched'),
          },
        ]
      : [],
    canEditMetadata
      ? [
          {
            key: 'unwant', label: <Trans>Don't want</Trans>, icon: <IconEyeOff size={16} />,
            loading: setChaptersWanted.isPending && setChaptersWanted.variables?.wanted === false, run: () => applyWanted([...selected], false),
          },
        ]
      : [],
    canEditMetadata && selectionHasDelisted
      ? [
          {
            key: 'keepDelisted', label: <Trans>Keep delisted chapters</Trans>, icon: <IconCircleCheck size={16} />,
            loading: clearDelisted.isPending && keepingFrom === 'select', run: () => keepDelisted([...selected], 'select'),
          },
        ]
      : [],
    canEditMetadata
      ? [
          {
            key: 'edit', label: selected.size === 1 ? <Trans>Edit chapter</Trans> : <Trans>Renumber</Trans>, icon: <IconPencil size={16} />,
            run: () => setEditChapterIds([...selected]),
          },
          { key: 'link', label: <Trans>Link to file</Trans>, icon: <IconLink size={16} />, run: () => setLinkChapterIds([...selected]), },
          {
            key: 'unlink',
            label: <Trans>Unlink</Trans>,
            icon: <IconLinkOff size={16} />,
            loading: unlinkChapters.isPending,
            run: () =>
              unlinkChapters.mutate([...selected], {
                onSuccess: (r) => { notify.ok(plural(r.unlinked, { one: 'Unlinked # chapter', other: 'Unlinked # chapters' })); exitSelectMode() },
              }),
          },
        ]
      : [],
  ].filter((g) => g.length > 0)
  const chapterMoreBusy = chapterMoreGroups.some((g) => g.some((a) => a.loading))
  const showArchivedToast = (filesKept: boolean) => {
    const id = notifications.show({
      color: 'var(--ok)',
      autoClose: filesKept ? 8000 : 4000,
      withAction: filesKept,
      message: (
        <Group gap="xs" wrap="nowrap" justify="space-between">
          <Text size="sm"><Trans context="series">Archived</Trans></Text>
          {filesKept && (
            <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={() => { notifications.hide(id); restoreArchived(false) }}>
              <Trans>Undo</Trans>
            </Button>
          )}
        </Group>
      ),
    })
  }
  const archiveCurrent = (permanent = false) =>
    archiveSeries.mutate(
      { id: series.id, removeFiles: archiveRemoveFiles, permanent },
      {
        onSuccess: () => {
          setArchiveModalOpen(false)
          setBinRefused(null)
          showArchivedToast(!archiveRemoveFiles)
          if (leavingRating != null) {
            saveLeavingRating.mutate({ seriesId: series.id, rating: leavingRating }, { onError: () => notify.err(staticT`Archived, but your rating didn't save`) },)
          }
        },
        onError: onBinRefused('archive'),
      },
    )
  const prefetchChaptersTab = () => {
    void queryClient.prefetchQuery({ queryKey: ['chapters', seriesId], queryFn: () => api<ChapterDto[]>(`/chapter?seriesId=${seriesId}`), staleTime: 60_000 })
    void queryClient.prefetchQuery({ queryKey: ['reader-progress', seriesId], queryFn: () => api(`/reader/series/${seriesId}/progress`), staleTime: 60_000 })
    void queryClient.prefetchQuery({ queryKey: noteCountsKey(seriesId), queryFn: () => api(`/series/${seriesId}/notes/counts`), staleTime: 60_000 })
  }
  return (
    <SurfaceFrame width="full" pageStyle="editorial" className="series-page">
      <Tabs
        className="series-detail-surface" data-tab={tab} value={tab} onChange={changeTab} variant="unstyled" keepMounted={false}
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab', panel: 'series-body' }}
      >
        <SeriesHero
          series={series} actionsRef={actionRow} bundlePending={pageBundlePending} map={{ continueAt: continueAt ?? null, onShowChapter: showChapterInTable }}
          strip={
              lastPages.available && continueAt
                ? { id: lastPages.stripId, open: lastPages.open, onClose: lastPages.close, content: <LastPagesPanel state={lastPages} seriesId={seriesId} next={nextChapter} /> }
                : undefined
            }
          onRate={submitRating} onSetReadingStatus={(status) => changeReadingStatus(seriesId, status)} onFinalize={keepRating} readUpTo={highestReadChapter}
          nextChapter={nextChapter} noFileCount={tab === 'chapters' ? 0 : fileMissingFilterCount}
          progressFoot={ <ReadingFootLine firstReadAt={readingStats?.firstReadAt ?? null} estimate={series.readTimeEstimate ?? null} />}
          actions={
              <>
                {continueAt && (() => {
                  const readName = continueAt.page > 0 ? nextChapter ? t`Continue reading ${nextChapter}` : t`Continue reading` : nextChapter ? t`Read ${nextChapter}` : t`Read`
                  const readFolded = fold >= 3 && nextChapter !== null
                  const read = (
                    <Button
                      component={Link} to={`/read/${continueAt.chapterId}`} size="md" radius="md" leftSection={<IconBook size={18} />}
                      aria-label={readFolded ? readName : undefined} data-tip={readFolded ? readName : undefined} data-tip-delay={300}
                    >
                      {readFolded ? nextChapter : readName}
                    </Button>
                  )
                  return lastPages.available ? (<Button.Group className="hero-read-split"> {read} <LastPagesSegment state={lastPages} /> </Button.Group>) : (read)
                })()}
                {bundleReady && <SeriesPausedButton seriesId={seriesId} />}
                {canDownload ? (
                    <>
                      {!allWantedOnDisk && (
                        <Button.Group>
                        <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                        <Button
                          variant="default" size="md" radius="md" leftSection={<IconDownload size={17} />} loading={searchMissing.isPending || downloadNext.isPending}
                          data-disabled={archived || undefined} aria-disabled={archived || undefined} aria-label={fold >= 2 ? downloadName : undefined}
                          data-tip={fold >= 2 && !archived ? downloadName : undefined} data-tip-delay={300} onClick={() => { if (!archived) requestQueueAllWanted() }}
                        >
                          {fold >= 4 ? (missingWanted > 0 ? missingWanted : <Trans>All</Trans>) : fold >= 2 ? (missingWanted > 0 ? <Trans>{missingWanted} wanted</Trans> : <Trans>All wanted</Trans>) : (downloadName)}
                        </Button>
                        </HoverTooltip>
                        {archived ? (
                        <HoverTooltip label={archivedReason} events={TOOLTIP_EVENTS}>
                          <Button variant="default" size="md" radius="md" px={10} aria-label={t`More download options`} data-disabled aria-disabled>
                            <IconChevronDown size={16} />
                          </Button>
                        </HoverTooltip>
                        ) : (
                        <Menu position="bottom-end" withinPortal>
                          <Menu.Target>
                            <Button variant="default" size="md" radius="md" px={10} aria-label={t`More download options`} disabled={searchMissing.isPending || downloadNext.isPending}>
                              <IconChevronDown size={16} />
                            </Button>
                          </Menu.Target>
                          <Menu.Dropdown>
                            <Menu.Label><Trans>Download the next</Trans></Menu.Label>
                            {[10, 25].map((n) => (<Menu.Item key={n} onClick={() => queueNext(n)}><Plural value={n} one="Next # chapter" other="Next # chapters" /></Menu.Item>))}
                            <Menu.Item onClick={() => setNextCountOpen(true)}><Trans>Next...</Trans></Menu.Item>
                            <SeriesPauseMenuItem seriesId={seriesId} />
                          </Menu.Dropdown>
                        </Menu>
                        )}
                        </Button.Group>
                      )}
                      <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                      <Button
                        variant="default" size="md" radius="md" leftSection={<IconSearch size={17} />} className="hero-search-btn"
                        aria-label={fold >= 1 ? t`Search releases` : undefined} data-tip={fold >= 1 && !archived ? t`Search releases` : undefined}
                        data-folded={fold >= 1 || undefined} data-tip-delay={300} data-disabled={archived || undefined} aria-disabled={archived || undefined}
                        onClick={() => { if (!archived) setReleaseModalOpen(true) }}
                      >
                        <Trans>Search releases</Trans>
                      </Button>
                      </HoverTooltip>
                    </>
                ) : (
                    <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                    <Button
                      variant="default" size="md" radius="md" leftSection={<IconSend size={17} />} data-disabled={archived || undefined} aria-disabled={archived || undefined}
                      onClick={() => {
                          if (archived) return
                          setRequestStart('')
                          setRequestEnd('')
                          setRequestNote('')
                          setRequestModalOpen(true)
                        }}
                    >
                      <Trans>Request chapters</Trans>
                    </Button>
                    </HoverTooltip>
                )}
                <SeriesActionsMenu
                  monitorMode={series.monitorNewItems} incognito={series.incognito} notificationMode={series.notificationMode} prepareAhead={series.prepareAhead}
                  onSetPrepareAhead={(chapters) =>
                        setPrepareAhead.mutate(
                            { seriesId, chapters },
                            {
                              onSuccess: () =>
                                notify.ok(
                                  chapters === null
                                    ? staticT`Prepare ahead follows Settings`
                                    : chapters === 0
                                      ? staticT`Prepare ahead is off for this series`
                                      : plural(chapters, {
                                          one: 'Prepare ahead: # chapter',
                                          other: 'Prepare ahead: # chapters',
                                        }),
                                ),
                            },
                        )
                    }
                  upgradeProfileId={series.upgradeProfileId} upgradeProfiles={upgradeProfiles ?? []} readFileCleanup={series.readFileCleanup}
                  readFileCleanupActive={series.readFileCleanupActive}
                  onSetReadFileCleanup={(mode) => setReadFileCleanup.mutate({ seriesId, mode }, { onSuccess: () => notify.ok(staticT`Saved`) }) }
                  pageConversion={series.pageConversion} canSetPageConversion={can('Admin')}
                  onSetPageConversion={(mode) => setSeriesPageConversion.mutate({ seriesId, mode }, { onSuccess: () => notify.ok(staticT`Saved`) }) }
                  onUndoConversion={ conversionHistory && conversionHistory.restorableFiles > 0 ? () => setUndoConversionOpen(true) : undefined } canEdit={canEditMetadata}
                  canCleanUpReadFiles={canDelete} canScanUpgrades={canDownload} scanningUpgrades={runUpgradeScan.isPending || scanning} refreshingChapters={refresh.isPending}
                  refreshingMetadata={refreshMetadata.isPending} rescanning={rescan.isPending}
                  onRefreshChapters={() =>
                        refresh.mutate(seriesId, {
                          onSuccess: (r) =>
                              notify.ok(
                                  plural(r.newChapters, {
                                    one: 'Refreshed, # new chapter',
                                    other: 'Refreshed, # new chapters',
                                  }),
                              ),
                        })
                    }
                  onRefreshMetadata={() => refreshMetadata.mutate(seriesId, { onSuccess: () => notify.ok(staticT`Metadata and poster refreshed`), }) }
                  onRescan={() =>
                        rescan.mutate(seriesId, {
                          onSuccess: (r) => { const { newFiles, relinked, removed } = r; notify.ok(staticT`Rescanned: ${newFiles} new, ${relinked} relinked, ${removed} removed`) },
                        })
                    }
                  onMove={() => { setMoveTarget(null); setMoveFiles(true); setMoveModalOpen(true) }} onRename={() => setRenameModalOpen(true)}
                  onUpdateComicInfo={() => { setReplaceComicInfoTitles(false); setComicInfoModalOpen(true) }} onEditMetadata={() => setEditMetadataOpen(true)}
                  onLinkMetadata={series.mangaBakaId === null ? () => setLinkMetadataOpen(true) : undefined}
                  onSetMonitor={(mode) =>
                        setMonitorMode.mutate(
                            { seriesId, mode },
                            {
                              onSuccess: (r) => { const modeLabel = renderLabel(MONITOR_MODE_LABELS[r.mode] ?? r.mode); notify.ok(staticT`Monitoring: ${modeLabel}`) },
                            },
                        )
                    }
                  onSetUpgradeProfile={(upgradeProfileId) =>
                        setUpgradeProfile.mutate(
                            { seriesId, upgradeProfileId },
                            {
                              onSuccess: () => {
                                const profileName = upgradeProfiles?.find((p) => p.id === upgradeProfileId)?.name
                                notify.ok(profileName ? staticT`Quality profile: ${profileName}` : staticT`Quality profile: Instance default`,)
                              },
                            },
                        )
                    }
                  onSetIncognito={(mode) =>
                        setIncognito.mutate(
                            { seriesId, mode },
                            {
                              onSuccess: (r) => {
                                const incognito = incognitoOptions.find((o) => o.value === r.incognito)?.label ?? r.incognito
                                notify.ok(staticT`Incognito: ${incognito}`)
                              },
                            },
                        )
                    }
                  onSetNotify={(mode) =>
                        setNotificationMode.mutate(
                            { seriesId, mode },
                            {
                              onSuccess: (r) => {
                                const notificationMode = notificationOptions.find((o) => o.value === r.notificationMode)?.label ?? r.notificationMode
                                notify.ok(staticT`Notifications: ${notificationMode}`)
                              },
                            },
                        )
                    }
                  onScanUpgrades={scanSeriesForUpgrades} searchingVolumes={runVolumeSearch.isPending} onSearchVolumes={searchSeriesVolumes} canArchive={canArchive}
                  archived={archived} sourceToolsDisabledReason={archivedReason} onArchive={openArchiveDialog} onRestore={restoreFromMenu} canRemove={can('DeleteSeries')}
                  onRemove={() => { setDeleteSeriesFiles(false); setDeleteSeriesModalOpen(true) }}
                  onScanlationGroups={hasGroupSource && !archived ? () => setGroupsOpen(true) : undefined} offlineSaved={canSaveOffline ? offlineSaved : undefined}
                  onSaveUnreadOffline={() =>
                        void saveUnreadOffline(seriesId).then(
                            (count) =>
                                count > 0
                                    ? notify.ok(
                                        plural(count, {
                                          one: 'Saving # chapter for offline',
                                          other: 'Saving # chapters for offline',
                                        }),
                                    )
                                    : notify.info(staticT`Every unread chapter is already on this device`),
                            (error: unknown) => notify.err(error instanceof Error ? error.message : String(error)),
                        )
                    }
                  onRemoveOffline={() => setRemoveOfflineOpen(true)}
                />
              </>
            }
          tabs={
              <Tabs.List>
                <Tabs.Tab value="details"><Trans>Details</Trans></Tabs.Tab>
                <Tabs.Tab value="chapters" onPointerEnter={prefetchChaptersTab} onFocus={prefetchChaptersTab}>
                  <Trans>Chapters</Trans>
                  <span className="series-tab-count tnum">{series.knownChapterCount}</span>
                </Tabs.Tab>
                <Tabs.Tab value="files" onPointerEnter={LazySeriesFilesSection.preload} onFocus={LazySeriesFilesSection.preload}>
                  <Trans>Files</Trans>
                  <span className="series-tab-count tnum">{filesSummary ? filesSummary.count : "?"}</span>
                </Tabs.Tab>
              </Tabs.List>
            }
        />
        <div className="series-tab-stage" data-tab-switched={tabSwitched || undefined}>
        {series.rateHintEligible ? (
          <RateHint
            soFar={series.provisionalRating ?? null} onRate={submitRating} onKeep={keepRating} onDismiss={() => dismissRateHint.mutate(series.id)}
            panel={{ seriesId: series.id, value: series.rating, finished: true, breakdown: series.ratingBreakdown ?? null, onChange: submitRating }}
          />
        ) : series.ratingCheckpoint ? (
          <RatingCheckpointPrompt
            checkpoint={series.ratingCheckpoint} soFar={series.provisionalRating ?? null}
            onRate={(value) =>
              setSoFar.mutate(
                { seriesId: series.id, rating: value },
                {
                  onSuccess: () => { const rating = formatRating(value); notify.ok(staticT`Rated ${rating}/10 so far`) },
                },
              )
            }
            onDismiss={() => dismissCheckpoint.mutate(series.id)}
          />
        ) : series.completeHintLeftOut != null ? (
          <CompleteHint leftOut={series.completeHintLeftOut} onComplete={() => changeReadingStatus(series.id, 'Completed')} onDismiss={() => dismissCompleteHint.mutate(series.id)} />
        ) : series.archiveHintEligible && series.archivedAt == null && canArchive && (
          <ArchiveHint onArchive={openArchiveDialog} onDismiss={() => dismissArchiveHint.mutate(series.id)} />
        )}
        {series.archivedAt != null && (
          <ArchivedBanner
            archivedAt={series.archivedAt} archivedBy={archivedBy} onRestore={canArchive ? restoreFromMenu : undefined} restoring={restoreSeries.isPending}
            onRemoveFiles={
              canDelete && series.chapterFileCount > 0
                ? () => { setBinRefused(null); setRemoveFilesModalOpen(true) }
                : undefined
            }
          />
        )}
        <SeriesTorrentDownloads items={torrentDownloads} canReview={can('ManageDownloadQueue')} />
        <Tabs.Panel value="details">
          <Stack className="series-detail-overview" gap="lg">
            {animeResume && (
                <AnimeResumeCallout
                  resume={animeResume} variant="library"
                  pending={ applyAnimeResume.isPending ? applyAnimeResume.variables?.markWatched ? 'mark' : 'read' : dismissAnimeResumeMutation.isPending ? 'dismiss' : null }
                  onMarkWatched={markAnimeWatched} onRead={readFromAnime} onDismiss={() => void dismissAnimeResume()}
                />
            )}
            <div className="series-split">
              <Panel className="series-detail-synopsis">
                <PanelTitle order={2} icon={IconFileText}><Trans>Synopsis</Trans>{series.lockedFields.includes('overview') && <MetadataLock />}</PanelTitle>
                {series.overview && isMobile ? (
                    <Spoiler
                      mt="sm" maxHeight={96} showLabel={t`Show more`} hideLabel={t`Show less`} attributes={{ content: { 'aria-label': t`Synopsis` } }}
                      expanded={openSynopsis === series.overview} onExpandedChange={(open) => setOpenSynopsis(open ? series.overview : null)}
                    >
                      <div onFocusCapture={(e) => { if (keyboardFocus(e)) setOpenSynopsis(series.overview) }}>
                        <Text size="sm" c="var(--ink-3)" style={{ lineHeight: 1.66 }}><GlossaryText text={synopsis.body} tags={seriesTagNames} raw={series.overview} /></Text>
                        {synopsisExtras}
                      </div>
                    </Spoiler>
                ) : series.overview ? (
                    <>
                      <Text size="sm" mt="sm" c="var(--ink-3)" style={{ lineHeight: 1.66, maxWidth: '75ch' }}>
                        <GlossaryText text={synopsis.body} tags={seriesTagNames} raw={series.overview} />
                      </Text>
                      {synopsisExtras}
                    </>
                ) : (
                    <Text size="sm" mt="sm" c="var(--ink-3)">
                      {series.mangaBakaId === null ? (<Trans>Edit metadata to add one.</Trans>) : (<Trans>Refresh metadata to fetch one.</Trans>)}
                    </Text>
                )}
                {(series.animeStart || series.animeEnd) && (
                    <>
                      <Divider my="md" color="var(--hairline)" />
                      <PanelTitle><Trans>Anime coverage</Trans></PanelTitle>
                      <AnimeCoverageBar
                        start={series.animeStart} end={series.animeEnd} totalChapters={series.totalChapters ?? lastChapterNumber}
                        readChapter={highestReadChapter} hideResumeHint={Boolean(animeResume)}
                      />
                    </>
                )}
                <Divider my="md" color="var(--hairline)" />
                <Stack gap="md">
                  {series.genres.length > 0 && (
                      <div>
                        <PanelTitle><Trans>Genres</Trans>{series.lockedFields.includes('genres') && <MetadataLock />}</PanelTitle>
                        <div className="tag-chips" style={{ '--bucket': 'var(--neutral)' } as CSSProperties}>
                          {series.genres.map((g) => (<GlossedChip key={g} name={g} options={glossary} />))}
                        </div>
                      </div>
                  )}
                  {belowFoldReady && (providerTags.length > 0 || series.metadataTags.length > 0) && (
                      <div>
                        <Divider my="md" color="var(--hairline)" />
                        <PanelTitle><Trans>Tags</Trans></PanelTitle>
                        <div ref={tagListRef}>
                          {providerTags.length > 0 ? (<TagBuckets tags={providerTags} />) : (
                              <div className="tag-chips">{series.metadataTags.map((t) => (<GlossedChip key={t} name={t} options={glossary} />))}</div>
                          )}
                        </div>
                      </div>
                  )}
                  <Divider mt="sm" color="var(--hairline)" />
                  <SeriesTagsEditor seriesId={series.id} tagIds={series.tagIds} />
                  {((series.links?.length ?? 0) > 0 || communityScore != null || sourceRatings.length > 0) && (
                      <div>
                        <Divider mb="sm" color="var(--hairline)" />
                        <PanelTitle>{communityScore != null || sourceRatings.length > 0 ? (<Trans>Scores and links</Trans>) : (<Trans>Open on</Trans>)}</PanelTitle>
                        <Stack gap="sm" align="flex-start">
                          {communityScore != null && (<ScoreFigure score={communityScore} standing={providerDetail?.scoreStanding} />)}
                          <ScoredSiteChips links={series.links ?? []} sourceRatings={sourceRatings} extra={hasReviewIds(series) && <SeriesReviews ids={series} />} />
                        </Stack>
                      </div>
                  )}
                </Stack>
              </Panel>
              <div className="series-split-row">
                <Panel className="series-detail-source-panel series-machine">
                  <FigureStripReveal shown={delistedWithFileIds.length > 0}>
                    {alertDelistedIds.length > 0 && (
                      <Callout
                        icon={IconLinkOff} style={{ marginBottom: 'var(--mantine-spacing-md)' }}
                        title={plural(alertDelistedIds.length, {
                            one: '# downloaded chapter is no longer listed',
                            other: '# downloaded chapters are no longer listed',
                          })}
                        actions={
                            <>
                          <Button size="xs" variant="light" leftSection={<IconFilter size={16} />} onClick={() => { setChapterFilterPreference('delisted'); changeTab('chapters') }}>
                            <Trans>Show them</Trans>
                          </Button>
                          {canEditMetadata && (
                              <Button
                                size="xs" variant="subtle" leftSection={<IconCheck size={16} />} loading={clearDelisted.isPending && keepingFrom === 'alert'}
                                onClick={() => keepDelisted(alertDelistedIds, 'alert')}
                              >
                                <Trans>Keep them</Trans>
                              </Button>
                          )}
                            </>
                          }
                      >
                        <Text size="sm">
                          <Trans>No source lists them any more. A source may have filed them here by mistake, or dropped them after a licence takedown, so check the files before reading them.</Trans>
                        </Text>
                      </Callout>
                    )}
                  </FigureStripReveal>
                  {canManageSources && bundleReady && (
                    <>
                      <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                        <div style={archived ? { cursor: 'not-allowed' } : undefined}>
                          <div inert={archived} style={archived ? { opacity: 0.55 } : undefined}>
                            <SourceMappingsSection
                              seriesId={seriesId} seriesTitle={series.title} altTitles={series.altTitles} matching={series.sourceMatchPending} numberingClashes={numberingClashes}
                            />
                          </div>
                        </div>
                      </HoverTooltip>
                      <Divider my="md" color="var(--hairline)" />
                    </>
                  )}
                  {bundleReady && (
                  <ReleaseOutlookSummary
                    seriesId={seriesId} divided
                    idleReason={
                        sourceMappings && enabledMappings === 0
                            ? 'noSource'
                            : series.status === 'Completed' && series.totalChapters != null && lastChapterNumber != null && lastChapterNumber >= series.totalChapters
                              ? 'finished'
                              : undefined
                      }
                  />
                  )}
                  <Text size="xs" c="var(--ink-3)">
                    {scanning ? (<Group gap={6} component="span" wrap="nowrap"><Loader size={12} /><Trans>Scanning for upgrades…</Trans></Group>) : series.lastUpgradeScan ? (
                        (() => {
                          const at = formatDate(series.lastUpgradeScan.at)
                          const { probed, queued, checked } = series.lastUpgradeScan
                          return (
                              <>
                                {checked == null ? (
                                    <Trans>
                                      Last upgrade scan: {at}, <Plural value={probed} one="# probed" other="# probed" />
                                      ,{' '}
                                      <Plural value={queued} one="# queued" other="# queued" />
                                    </Trans>
                                ) : (
                                    <Trans>
                                      Last upgrade scan: {at}, <Plural value={checked} one="# chapter checked" other="# chapters checked" />
                                      , <Plural value={probed} one="# probed" other="# probed" />
                                      ,{' '}
                                      <Plural value={queued} one="# queued" other="# queued" />
                                    </Trans>
                                )}
                              </>
                          )
                        })()
                    ) : (<Trans>Never scanned for upgrades</Trans>)}
                  </Text>
                </Panel>
                {readingStats && (<SeriesReadingPanel stats={readingStats} estimate={series.readTimeEstimate ?? null} />)}
                <Panel className="series-detail-metadata-panel series-machine">
                  <Group justify="space-between" align="baseline" mb="sm" wrap="nowrap">
                    <PanelTitle order={2} icon={IconDatabase}><Trans>Metadata</Trans></PanelTitle>
                    <Button variant="default" size="compact-sm" leftSection={<IconHistory size={16} />} onClick={() => setMetadataHistoryOpen(true)}><Trans>History</Trans></Button>
                  </Group>
                  <div className="series-records">
                    {series.originalTitle && (<RecordRow label={t`Original title`}>{series.originalTitle}</RecordRow>)}
                    {series.displayTitle !== series.title && (<RecordRow label={t`Library title`}>{series.title}</RecordRow>)}
                    {altTitles.length > 0 && (<RecordRow label={t`Alt titles`}>{altTitles.map(altTitleLabel).join(', ')}</RecordRow>)}
                    {series.authorStory && sameCreators(series.authorStory, series.authorArt) ? (
                        <RecordRow label={t`Story and art`}><CreatorNames role="author" names={series.authorStory} /></RecordRow>
                    ) : series.authorStory && (<RecordRow label={t`Story`}> <CreatorNames role="author" names={series.authorStory} /> </RecordRow>)}
                    {series.authorArt && !sameCreators(series.authorStory, series.authorArt) && (
                        <RecordRow label={t`Art`}><CreatorNames role="artist" names={series.authorArt} /></RecordRow>
                    )}
                    {series.publisher && (<RecordRow label={t`Publisher`}><CreatorNames role="studio" names={series.publisher} /></RecordRow>)}
                    {series.type && <RecordRow label={t`Type`}>{renderLabel(TYPE_LABELS[series.type] ?? series.type)}</RecordRow>}
                    {series.year && <RecordRow label={t`Year`}>{series.year}</RecordRow>}
                    <RecordRow label={t`Status`}>{renderLabel(status.label)} {series.lockedFields.includes('status') && <>{' '}<MetadataLock /></>}</RecordRow>
                    {contentRating && <RecordRow label={t`Content rating`}>{renderLabel(contentRating.label)}</RecordRow>}
                    {series.totalVolumes != null && (
                        <RecordRow label={t`Volumes`}>{series.totalVolumes} {series.lockedFields.includes('totalVolumes') && <>{' '}<MetadataLock /></>}</RecordRow>
                    )}
                    {series.totalChapters != null && (
                        <RecordRow label={t`Total chapters`}>{series.totalChapters} {series.lockedFields.includes('totalChapters') && <>{' '}<MetadataLock /></>}</RecordRow>
                    )}
                    <RecordRow label={t`Listed`}><ListedChapters known={series.knownChapterCount} specials={series.listedSpecials ?? 0} /></RecordRow>
                    {series.readTimeEstimate && !readingStats && (<RecordRow label={t`Time to finish`}><ReadTimeEstimateText estimate={series.readTimeEstimate} /></RecordRow>)}
                    {series.rootFolderPath && (<RecordRow label={t`Folder`} wide><MonoValue value={series.rootFolderPath} copy wrap c="var(--ink-3)" /></RecordRow>)}
                  </div>
                </Panel>
              </div>
            </div>
            {bundleReady && belowFoldReady && <SeriesScrobbleSection seriesId={seriesId} />}
            {bundleReady && belowFoldReady && <RelatedSeriesSection seriesId={seriesId} />}
            {bundleReady && belowFoldReady && <SimilarSeriesSection seriesId={seriesId} />}
          </Stack>
        </Tabs.Panel>
        <LazyOverlay open={downloadAllConfirmOpen}>{(committed, onExited) => (
        <FormModal opened={committed && downloadAllConfirmOpen} onExitTransitionEnd={onExited} onClose={() => setDownloadAllConfirmOpen(false)} title={plural(missingWanted, {
                    one: 'Download # wanted chapter?',
                    other: 'Download # wanted chapters?',
                  })}>
          {canDownload && pendingProposal && (
                <>
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>A volume release for this series is waiting for your answer. Grabbing it instead may bring these chapters in one download.</Trans>
                  </Text>
                  <TorrentProposalCard proposal={pendingProposal} banner />
                </>
            )}
            <ModalFooter>
              <Button variant="default" onClick={() => setDownloadAllConfirmOpen(false)}><Trans>Cancel</Trans></Button>
              <Button loading={searchMissing.isPending} onClick={() => { setDownloadAllConfirmOpen(false); queueAllWanted() }}>
                {plural(missingWanted, { one: 'Download # chapter', other: 'Download # chapters' })}
              </Button>
            </ModalFooter>
        </FormModal>
        )}</LazyOverlay>
        <LazyOverlay open={nextCountOpen}>{(committed, onExited) => (
        <FormModal opened={committed && nextCountOpen} onExitTransitionEnd={onExited} onClose={() => setNextCountOpen(false)} title={t`Download next chapters`} gap={false}>
          <Stack component="form" gap="sm" onSubmit={(e: FormEvent) => { e.preventDefault(); queueNext(Math.max(1, Number(nextCount) || 1)) }}>
            <NumberInput
              label={t`How many`} description={ <Plural value={missingWanted} one="# wanted chapter is missing" other="# wanted chapters are missing" />}
              min={1} value={nextCount} onChange={setNextCount} data-autofocus
            />
            <ModalFooter>
              <Button variant="default" onClick={() => setNextCountOpen(false)}><Trans>Cancel</Trans></Button>
              <Button type="submit" loading={downloadNext.isPending}><Trans>Download</Trans></Button>
            </ModalFooter>
          </Stack>
        </FormModal>
        )}</LazyOverlay>
        {releaseModalOpen && (
          <Suspense fallback={null}><LazyReleaseSearchModal seriesId={seriesId} titles={releaseSearchTitles} opened onClose={() => setReleaseModalOpen(false)} /></Suspense>
        )}
        {renameModalOpen && (<Suspense fallback={null}> <LazyRenameSeriesModal seriesId={seriesId} opened onClose={() => setRenameModalOpen(false)} /> </Suspense>)}
        <LazyOverlay open={comicInfoModalOpen}>{(committed, onExited) => (
          <FormModal opened={committed && comicInfoModalOpen} onExitTransitionEnd={onExited} onClose={() => { if (!updateComicInfo.isPending) setComicInfoModalOpen(false) }} closeOnClickOutside={!updateComicInfo.isPending} closeOnEscape={!updateComicInfo.isPending} withCloseButton={!updateComicInfo.isPending} title={t`Update ComicInfo`} description={t`Rewrites ComicInfo.xml inside each CBZ of this series. Hardlinked archives are skipped.`} gap={false} actions={<><Button variant="default" disabled={updateComicInfo.isPending} onClick={() => setComicInfoModalOpen(false)}>
                <Trans>Cancel</Trans>
              </Button>
              <Button
                leftSection={<IconFileText size={16} />} loading={updateComicInfo.isPending}
                onClick={() =>
                  updateComicInfo.mutate(
                    { seriesId, replaceTitles: replaceComicInfoTitles },
                    {
                      onSuccess: (r) => {
                        setComicInfoModalOpen(false)
                        const { updated, skippedHardlinks } = r
                        const updatedText = plural(updated, { one: '# file updated', other: '# files updated' })
                        if (skippedHardlinks > 0) {
                          const skippedText = plural(skippedHardlinks, {
                            one: '# hardlinked file skipped',
                            other: '# hardlinked files skipped',
                          })
                          notify.ok(t`${updatedText}, ${skippedText}`)
                        } else { notify.ok(updatedText) }
                      },
                      onError: (err) => { notify.err(errorText(err)) },
                    },
                  )
                }
              >
                <Trans>Update</Trans>
              </Button></>}>
            <Checkbox
              mb="lg" label={t`Replace existing chapter titles`} description={t`Overwrites existing embedded titles with the current chapter title format.`}
              checked={replaceComicInfoTitles} disabled={updateComicInfo.isPending} onChange={(e) => setReplaceComicInfoTitles(e.currentTarget.checked)}
            />
          </FormModal>
        )}</LazyOverlay>
        {metadataHistoryOpen && (<Suspense fallback={null}><LazyMetadataHistoryModal seriesId={seriesId} opened onClose={() => setMetadataHistoryOpen(false)} /></Suspense>)}
        {canEditMetadata && editMetadataOpen && (<Suspense fallback={null}> <LazyEditMetadataModal series={series} opened onClose={() => setEditMetadataOpen(false)} /> </Suspense>)}
        {canEditMetadata && linkMetadataOpen && (
          <Suspense fallback={null}>
            <LazyImportMatchFinder
              name={series.title} initialQuery={series.title} allowPaste={can('ImportLibrary')} picking={linkMetadata.isPending}
              onPick={(match) => {
                const { title } = match
                linkMetadata.mutate(
                  { seriesId, providerId: match.providerId },
                  {
                    onSuccess: () => { setLinkMetadataOpen(false); notify.ok(staticT`Linked to ${title}`) },
                  },
                )
              }}
              onClose={() => setLinkMetadataOpen(false)}
            />
          </Suspense>
        )}
        <LazyOverlay open={moveModalOpen}>{(committed, onExited) => (
        <FormModal opened={committed && moveModalOpen} onExitTransitionEnd={onExited} onClose={() => setMoveModalOpen(false)} title={t`Move series`} description={
                    <>
                      <Trans>Re-triggers a Kavita scan of both locations either way.</Trans>{' '}
                      <Trans>Blocked while a download for this series is in flight, unless Maki isn't touching the files
                        itself.</Trans>
                    </>
                  } gap="md">
          <Select
                label={t`Destination root folder`}
                placeholder={t`Pick a root folder`}
                data={(rootFolders ?? [])
                    .filter((f) => f.id !== series.rootFolderId)
                    .map((f) => ({ value: String(f.id), label: f.path }))}
                value={moveTarget}
                onChange={setMoveTarget}
                comboboxProps={{ withinPortal: true }}
            />
            <Radio.Group label={t`Files`} value={moveFiles ? 'move' : 'already-moved'} onChange={(v) => setMoveFiles(v === 'move')}>
              <Stack gap={6} mt={6}>
                <Radio value="move" label={t`Move the files on disk to the new root folder`} />
                <Radio value="already-moved" label={t`Just point the series at the new root folder, I already moved the files`} />
              </Stack>
            </Radio.Group>
            <ModalFooter>
              <Button variant="default" onClick={() => setMoveModalOpen(false)}><Trans>Cancel</Trans></Button>
              <Button
                loading={moveSeries.isPending} disabled={!moveTarget}
                onClick={() =>
                      moveTarget &&
                      moveSeries.mutate(
                          { seriesId, rootFolderId: Number(moveTarget), moveFiles },
                          {
                            onSuccess: () => { notify.ok(staticT`Series moved`); setMoveModalOpen(false) },
                          },
                      )
                  }
              >
                <Trans>Move</Trans>
              </Button>
            </ModalFooter>
        </FormModal>
        )}</LazyOverlay>
        <Tabs.Panel value="chapters">
          <Stack className="series-detail-chapters" gap="lg">
            <div className="series-detail-chapter-head" data-sticky data-grouped={groupingActive || undefined} ref={setChapterHead}>
              <Stack className="series-detail-chapter-toolbar" gap="sm">
                <SectionHeader
                  icon={IconBook} title={t`Chapters`} count={chapters ? chaptersCounted : undefined}
                  action={chapters && chapters.length > 0 && (
                      isMobile ? (
                          !selectMode && (
                              <ActionIcon size="input-xs" variant="default" aria-label={t`Select`} onClick={() => setSelectMode(true)}><IconListCheck size={16} /></ActionIcon>
                          )
                      ) : (
                          <Group gap="xs" wrap="nowrap">
                            {chapterSearchInput}
                            {!selectMode && (
                                <Button size="xs" variant="default" leftSection={<IconListCheck size={16} />} onClick={() => setSelectMode(true)}><Trans>Select</Trans></Button>
                            )}
                          </Group>
                      )
                    )}
                />
                {!chapters && !chaptersFailed && (series?.knownChapterCount ?? 0) > 0 && (
                    <><Skeleton h={12} w={160} my={5} aria-hidden /><Skeleton h={30} w={640} maw="100%" radius="sm" aria-hidden /></>
                )}
                {chapters && (
                    <Text component="div" size="sm" c="var(--ink-3)" className="tnum">
                      <MetaList
                          items={[
                            <Trans key="have">{chaptersHave}/{chaptersCounted} downloaded</Trans>,
                            readTracking && progress.have > 0 && progressRows && <Trans key="read">{readInTotal} read</Trans>,
                          ]}
                      />
                    </Text>
                )}
                {chapters && chapters.length > 0 && (
                    <Group gap="xs" wrap={isMobile ? 'nowrap' : 'wrap'}>
                      {isMobile ? (
                          <Select
                              size="xs"
                              aria-label={t`Filter chapters`}
                              data={chapterFilterData}
                              value={chapterFilter}
                              onChange={(value) => value && setChapterFilter(value)}
                              allowDeselect={false}
                              style={{ flex: 1, minWidth: 0 }}
                          />
                      ) : (<div className="chapter-filter-chips" role="radiogroup" aria-label={t`Filter chapters`} onKeyDown={onRovingKeyDown}>{chapterFilterChips}</div>)}
                      <HoverTooltip
                        label={ chapterSortedByRelease ? chapterSortDescending ? t`Newest release first` : t`Oldest release first` : chapterSortDescending ? t`Newest first` : t`Oldest first` }
                      >
                        <ActionIcon
                          size="input-xs" variant="default"
                          aria-label={
                              chapterSortedByRelease
                                  ? chapterSortDescending ? t`Sort oldest release first` : t`Sort newest release first`
                                  : chapterSortDescending ? t`Sort oldest first` : t`Sort newest first`
                            }
                          onClick={toggleChapterSort}
                        >
                          {chapterSortedByRelease
                              ? chapterSortDescending ? <IconSortDescending size={16} /> : <IconSortAscending size={16} />
                              : chapterSortDescending ? <IconSortDescendingNumbers size={16} /> : <IconSortAscendingNumbers size={16} />}
                        </ActionIcon>
                      </HoverTooltip>
                      <ChapterViewMenu
                        sortKey={chapterSortedByRelease ? 'released' : 'number'} onSortKey={chooseChapterSortKey} hidden={hiddenChapterColumns} onToggleColumn={toggleChapterColumn}
                        grouping={{
                          checked: groupingChosen && hasVolumes, blockedBy: hasVolumes ? groupingBlockedBy : 'none', onChange: setChapterGrouping, active: groupingActive,
                          onCollapseAll: () => setCollapsedVolumes(new Set(renderedRows.volumeKeys)), onExpandAll: () => setCollapsedVolumes(new Set()),
                        }}
                      />
                      <Select
                          size="xs"
                          aria-label={t`Chapters per page`}
                          data={chapterPageSizeOptions}
                          value={chapterPageSizePreference}
                          onChange={setChapterPageSize}
                          allowDeselect={false}
                          className="page-size-select"
                          style={{ '--label-ch': Math.max(...chapterPageSizeOptions.map((o) => o.label.length)) }}
                      />
                    </Group>
                )}
                {selectionMounted && (
                    <div
                      className="series-detail-chapter-selection-wrap" data-open={selectionOpen || undefined} inert={!selectionOpen || undefined}
                      onTransitionEnd={(e) => { if (e.target === e.currentTarget && e.propertyName === 'grid-template-rows' && !selectMode) { setSelectionMounted(false) } }}
                    >
                      <div className="series-detail-chapter-selection-inner">
                        <div className="series-detail-chapter-selection" role="toolbar" aria-label={t`Selected chapters`}>
                      <Group justify="space-between" wrap="wrap" gap="xs">
                        <Group gap="xs">
                          <ActionIcon hiddenFrom="sm" variant="default" onClick={exitSelectMode} aria-label={t`Done`}><IconX size={16} /></ActionIcon>
                          <Text size="sm" fw={600} c="var(--ink-hi)" className="tnum"><Trans>{selectedCount} selected</Trans></Text>
                          <Menu shadow="md" position="bottom-start" withinPortal>
                            <Menu.Target><Button size="xs" variant="subtle" rightSection={<IconChevronDown size={16} />}><Trans>Select all</Trans></Button></Menu.Target>
                            <Menu.Dropdown>
                              <Menu.Item className="tnum" onClick={() => selectAll(() => true)}><Trans>All ({visibleAllCount})</Trans></Menu.Item>
                              <Menu.Item className="tnum" disabled={visibleMain.length === 0} onClick={() => selectAll((c) => !isSpecial(c))}>
                                <Trans>Main ({visibleMainCount})</Trans>
                              </Menu.Item>
                              <Menu.Item className="tnum" disabled={visibleSpecials.length === 0} onClick={() => selectAll(isSpecial)}>
                                <Trans>Specials ({visibleSpecialsCount})</Trans>
                              </Menu.Item>
                              <Menu.Divider />
                              <Menu.Item disabled={selected.size === 0} onClick={() => { selectAnchor.current = null; setSelected(new Set()) }}>
                                <Trans>Clear</Trans>
                              </Menu.Item>
                            </Menu.Dropdown>
                          </Menu>
                          <Text size="xs" c="var(--ink-3)" visibleFrom="sm"><Trans>Click a row to select, shift-click for a range</Trans></Text>
                        </Group>
                        <Group gap="xs">
                          {chapterPrimaryActions.map((a) => {
                            const button = (
                              <Button
                                key={a.key} visibleFrom="sm" size="xs" variant={a.key === 'download' ? 'filled' : 'default'} leftSection={a.icon} disabled={selected.size === 0}
                                data-disabled={a.disabled || undefined} aria-disabled={a.disabled || undefined} loading={a.loading} onClick={a.run}
                              >
                                {a.label}
                              </Button>
                            )
                            return a.key === 'download' ? (<HoverTooltip key={a.key} label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>{button}</HoverTooltip>) : (button)
                          })}
                          {(chapterPrimaryActions.length > 0 || chapterMoreGroups.length > 0) && (
                              <Menu position="bottom-end" withinPortal>
                                <Menu.Target>
                                  <Button
                                    size="xs" variant="default" rightSection={<IconChevronDown size={16} />} disabled={selected.size === 0}
                                    loading={chapterMoreBusy} className={chapterMoreGroups.length === 0 ? 'library-bulk-more-phone' : undefined}
                                  >
                                    <Text span inherit visibleFrom="sm"><Trans>More</Trans></Text>
                                    <Text span inherit hiddenFrom="sm"><Trans>Actions</Trans></Text>
                                  </Button>
                                </Menu.Target>
                                <Menu.Dropdown>
                                  {chapterPrimaryActions.map((a) => (
                                      <Menu.Item key={a.key} hiddenFrom="sm" leftSection={a.icon} disabled={a.disabled} onClick={a.run}>{a.label}</Menu.Item>
                                  ))}
                                  {chapterMoreGroups.map((group, i) => (
                                      <Fragment key={group[0].key}>
                                        {(i > 0 || chapterPrimaryActions.length > 0) && (<Menu.Divider hiddenFrom={i === 0 ? 'sm' : undefined} />)}
                                        {group.map((a) => (<Menu.Item key={a.key} leftSection={a.icon} onClick={a.run}> {a.label} </Menu.Item>))}
                                      </Fragment>
                                  ))}
                                </Menu.Dropdown>
                              </Menu>
                          )}
                          {canDelete && (
                              <>
                                <Divider orientation="vertical" className="library-bulk-divider" />
                                <Menu position="bottom-end" withinPortal>
                                  <Menu.Target>
                                    <Button
                                      size="xs" variant="light" color="var(--danger)" leftSection={<IconTrash size={16} />}
                                      rightSection={<IconChevronDown size={16} />} disabled={selected.size === 0}
                                    >
                                      <Trans>Delete</Trans>
                                    </Button>
                                  </Menu.Target>
                                  <Menu.Dropdown>
                                    <Menu.Item leftSection={<IconTrash size={16} />} onClick={() => setDeleteFileIds([...selected])}><Trans>Delete files</Trans></Menu.Item>
                                    <Menu.Item leftSection={<IconRowRemove size={16} />} onClick={() => setDeleteChaptersModalOpen(true)}><Trans>Remove chapters</Trans></Menu.Item>
                                  </Menu.Dropdown>
                                </Menu>
                              </>
                          )}
                          <Button visibleFrom="sm" size="xs" variant="default" leftSection={<IconX size={16} />} onClick={exitSelectMode}><Trans>Done</Trans></Button>
                        </Group>
                      </Group>
                        </div>
                      </div>
                    </div>
                )}
              </Stack>
            </div>
            {isMobile && chapterSearchInput}
            {!selectMode && fileMissingFilterCount > 0 && (
                <Callout
                  icon={IconFileUnknown} role="status"
                  actions={canEditMetadata && (
                        <Button size="xs" variant="default" leftSection={<IconWand size={16} />} onClick={() => setRelinkOpen(true)}><Trans>Relink files</Trans></Button>
                    )}
                >
                  <Text size="sm" c="var(--ink-2)" className="tnum">
                    <Plural
                        value={fileMissingFilterCount}
                        one="# chapter has no file on disk."
                        other="# chapters have no file on disk."
                    />{' '}
                    {canEditMetadata && (<Trans>If they are in the folder under other names, Relink files finds them.</Trans>)}
                  </Text>
                </Callout>
            )}
            {!selectMode && canEditMetadata && unlinkedFilesOnDisk > 0 && (
                <Callout
                    icon={IconLink}
                    actions={
                      <>
                        <Button size="xs" variant="default" leftSection={<IconWand size={16} />} onClick={() => setRelinkOpen(true)}><Trans>Relink files</Trans></Button>
                        <Button size="xs" variant="subtle" color="var(--ink-3)" onClick={() => changeTab('files')}><Trans>Link by hand</Trans></Button>
                      </>
                    }
                >
                  <Text size="sm" c="var(--ink-2)">
                    <Plural
                        value={unlinkedFilesOnDisk}
                        one="# file in the series folder isn't linked to any chapter."
                        other="# files in the series folder aren't linked to any chapter."
                    />{' '}
                    <Text span inherit c="var(--ink-3)"><Trans>Anything Relink can't place you can link by hand.</Trans></Text>
                  </Text>
                </Callout>
            )}
            {!selectMode && canDownload && pendingProposal && (<TorrentProposalCard proposal={pendingProposal} banner />)}
            {!selectMode && canDownload && volumeHold && missingWanted > 0 && (
                <Callout
                  icon={IconHourglass}
                  actions={ <Button size="compact-sm" variant="subtle" loading={searchMissing.isPending} onClick={requestQueueAllWanted}><Trans>Download from sources now</Trans></Button>}
                >
                  <Text size="sm" c="var(--ink-2)">
                    {volumeHold.reason === 'searching'
                        ? <Trans>Looking for a volume release before downloading from sources.</Trans>
                        : volumeHold.reason === 'proposal' ? <Trans>A volume release is waiting for your answer.</Trans> : <Trans>A volume release is downloading.</Trans>}{' '}
                    <Text span inherit c="var(--ink-3)">
                      {holdUntil == null
                          ? null
                          : holdThrough == null
                              ? <Trans>Automatic downloads from sources wait for it until {holdUntil}.</Trans>
                              : <Trans>Chapters up to {holdThrough} wait for it until {holdUntil}. Later ones download as usual.</Trans>}
                    </Text>
                  </Text>
                </Callout>
            )}
            <ConfirmDialog
              opened={deleteChaptersModalOpen} onClose={closeRemoveChapters} title={plural(selectedCount, { one: 'Remove # chapter?', other: 'Remove # chapters?' })}
              confirmLabel={<Plural value={selectedCount} one="Remove # chapter" other="Remove # chapters" />} onConfirm={() => removeChapters()} loading={deleteChapters.isPending}
              confirmDisabled={binRefused === 'chapters'}
            >
              <Stack gap="md">
                <Text size="sm">
                  <Plural
                    value={binDays}
                    one="Backing files go to the recycle bin for # day."
                    other="Backing files go to the recycle bin for # days."
                  />{' '}
                  {selectedNoteCount > 0 && (
                    <>
                      <Plural
                        value={selectedNoteCount}
                        one="# note on them is deleted too."
                        other="# notes on them are deleted too."
                      />{' '}
                    </>
                  )}
                  <Trans>Removing the rows and everyone's read history for them can't be undone.</Trans>
                </Text>
                <Text size="sm" c="var(--ink-3)">
                  <Trans>
                    A source that still lists them adds them back on its next refresh, without their history, so
                    fix or remove its mapping first.
                  </Trans>
                </Text>
                {binRefused === 'chapters' && (<PermanentDeleteFallback loading={deleteChapters.isPending} onConfirm={() => removeChapters(true)} />)}
              </Stack>
            </ConfirmDialog>
            <ConfirmDialog
              opened={deleteFileIds !== null} onClose={closeDeleteFiles} title={t`Delete files?`} confirmLabel={<Trans>Delete files</Trans>} onConfirm={() => deleteFilesOf()}
              loading={deleteChapterFiles.isPending} confirmDisabled={!deleteFilesPlan || deleteFilesPlan.files === 0 || binRefused === 'files'}
            >
              <Stack gap="md">
                {!deleteFilesPlan ? (<Stack gap={6} aria-hidden> <Skeleton h={12} w="90%" radius="sm" /> <Skeleton h={12} w="60%" radius="sm" /> </Stack>) : deleteFilesPlan.files === 0 ? (<Text size="sm" c="var(--ink-3)"><Trans>None of these chapters has a file on disk.</Trans></Text>) : (
                    <Text size="sm" c="var(--ink-3)">
                      <Plural
                          value={deleteFilesPlan.files}
                          one="Moves # file to the recycle bin."
                          other="Moves # files to the recycle bin."
                      />{' '}
                      <Plural
                          value={binDays}
                          one="It can be restored from Settings for # day."
                          other="It can be restored from Settings for # days."
                      />{' '}
                      <Trans>The chapters stay in the list with their read history, and Maki won't download
                        them again unless you ask.</Trans>
                    </Text>
                )}
                {deleteFilesPlan && deleteFilesPlan.others > 0 && (
                    <Text size="sm" c="var(--warn)">
                      <Plural
                          value={deleteFilesPlan.others}
                          one="# more chapter is in the same volume file and loses it too."
                          other="# more chapters are in the same volume files and lose them too."
                      />
                    </Text>
                )}
                {binRefused === 'files' && (<PermanentDeleteFallback loading={deleteChapterFiles.isPending} onConfirm={() => deleteFilesOf(true)} />)}
              </Stack>
            </ConfirmDialog>
            {relinkOpen && (<Suspense fallback={null}> <LazyRelinkFilesModal seriesId={seriesId} opened onClose={() => setRelinkOpen(false)} /> </Suspense>)}
            <EditChaptersModal
              chapters={editChapters} seriesChapters={chapters ?? []} opened={editChapterIds !== null}
              onClose={() => {
                  setEditChapterIds(null)
                  if (selectMode) exitSelectMode()
                }}
            />
            {linkChapterIds !== null && (
              <Suspense fallback={null}>
                <LazyLinkChaptersModal
                  seriesId={seriesId} chapterIds={linkChapterIds} opened
                  onClose={() => {
                    setLinkChapterIds(null)
                    if (selectMode) exitSelectMode()
                  }}
                />
              </Suspense>
            )}
            {chapters === undefined && chaptersFailed ? (
                isOfflineUnavailable(chaptersError) ? (<EmptyState compact framed title={t`Not available offline`} />) : (<ListError title={t`Couldn't load the chapters`} error={chaptersError} onRetry={refetchChapters} />)
            ) : chapters?.length === 0 ? (<EmptyState compact framed mood="asking" title={t`No chapters known.`} description={t`Link a source and refresh.`} />) : chapters !== undefined && renderedRows.rows.length === 0 ? (
                <EmptyState compact framed mood="asleep" title={t`No chapters match this search and filter.`} />
            ) : (
                <Stack gap="sm">
                  <Paper
                    ref={chapterPaperRef}
                    className={['series-detail-chapter-table', `chapter-rows-${chapterLayout}`, ...[...hiddenChapterColumns].map((column) => `chapter-hide-${column}`)].join(' ')}
                    withBorder radius="lg" style={{ overflow: 'clip' } as React.CSSProperties}
                  >
                    <Box pos="relative" ref={setChapterTable} style={{ '--chapter-marker-slot': `${markerSlot}px` } as React.CSSProperties}>
                      <Table.ScrollContainer type="native" minWidth={chapterRowsAsList ? 0 : chapterTableMinWidth} style={groupingActive ? { overflow: 'clip' } : { overflowX: 'auto' }}>
                        <Table className="chapter-table" highlightOnHover verticalSpacing={6} aria-busy={chapterRowsLoading || undefined}>
                          <Table.Thead>
                            <Table.Tr>
                              <Table.Th w={CHAPTER_WANTED_COLUMN_WIDTH}><HintLabel tip={wantedColumnTip} maw={280}><Trans>Wanted</Trans></HintLabel></Table.Th>
                              <Table.Th w={chapterColumnWidths.chapter}>
                                <Trans>Chapter</Trans>
                                {!chapterRowsAsList && (<div {...chapterColumnHandle('chapter')} aria-label={t`Resize Chapter column`} />)}
                              </Table.Th>
                              <Table.Th w={chapterColumnWidths.released} className="chapter-released">
                                <Trans>Released</Trans>
                                {!chapterRowsAsList && (<div {...chapterColumnHandle('released')} aria-label={t`Resize Released column`} />)}
                              </Table.Th>
                              <Table.Th><Box miw={CHAPTER_TITLE_MIN_WIDTH - 32}><Trans>Title</Trans></Box></Table.Th>
                              <Table.Th w={chapterColumnWidths.source}>
                                <Trans>Source</Trans>
                                {!chapterRowsAsList && (<div {...chapterColumnHandle('source', 'start')} aria-label={t`Resize Source column`} />)}
                              </Table.Th>
                              <Table.Th w={chapterColumnWidths.status}>
                                <Trans>Status</Trans>
                                {!chapterRowsAsList && (<div {...chapterColumnHandle('status', 'start')} aria-label={t`Resize Status column`} />)}
                              </Table.Th>
                              <Table.Th w={CHAPTER_ACTIONS_COLUMN_WIDTH}><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                            </Table.Tr>
                          </Table.Thead>
                          <ChapterTableBody
                            shownRows={shownRows} chapterTbody={chapterTbody} setChapterTbody={setChapterTbody} groupingActive={groupingActive}
                            chapterRowsAsList={chapterRowsAsList} layoutResetKey={layoutResetKey} chapterColumnCount={chapterColumnCount} chapterRowsLoading={chapterRowsLoading}
                            pagedRowsCount={pagedRows.length} offsetOfRef={offsetOfRef} onWindowChange={onTableWindowChange} readProgress={readProgress}
                            volumeProgressMaps={volumeProgressMaps} volumeQueueMaps={volumeQueueMaps} volumeQueueStates={volumeQueueStates} animeRanges={animeRanges}
                            readTracking={readTracking} volumeNameSpan={volumeNameSpan} volumeProgressSpan={volumeProgressSpan} canEditMetadata={canEditMetadata}
                            canDownload={canDownload} archived={archived} wantedPending={setChaptersWanted.isPending} downloadPending={downloadChapters.isPending}
                            volumeRowActions={volumeRowActions} hasAnimeMarkers={hasAnimeMarkers} spanRowActions={spanRowActions} animeMarkers={animeMarkers}
                            noteCounts={noteCounts} queueByChapterId={queueByChapterId} selectMode={selectMode} selected={selected} foldedSpans={foldedSpans}
                            spanForMarker={spanForMarker} enabledMappings={enabledMappings} archivedReason={archivedReason} canDelete={canDelete} canSaveOffline={canSaveOffline}
                            offlineRecords={offlineRecords} offlineProgress={offlineProgress} downloadingChapterIds={downloadingChapterIds}
                            upgradePending={upgradeChapterNow.isPending} upgradingChapterId={upgradeChapterNow.variables} fileOrigin={fileOrigin} renderLabel={renderLabel}
                            chapterRowActions={chapterRowActions}
                          />
                        </Table>
                      </Table.ScrollContainer>
                      <div className="chapter-span-overlay" aria-hidden={spanLines.length === 0}>
                        {spanLines.map((line) => {
                          const { label: lineLabel } = line
                          if (groupingActive) {
                            return (
                                <span
                                  key={line.key} className="chapter-span-line" data-static="" style={{ top: line.top, height: line.height, left: line.left }}
                                  data-open-start={line.openStart ? '' : undefined} data-open-ended={line.openEnded ? '' : undefined}
                                />
                            )
                          }
                          return (
                            <button
                              key={line.key} type="button" className="chapter-span-line" style={{ top: line.top, height: line.height, left: line.left }}
                              data-open-start={line.openStart ? '' : undefined} data-open-ended={line.openEnded ? '' : undefined}
                              title={t`${lineLabel}. Click to collapse.`} aria-label={t`Collapse ${lineLabel}`} onClick={() => toggleSpanFold(line.spanKey)}
                            />
                          )
                        })}
                      </div>
                    </Box>
                  </Paper>
                  {chapterPageCount > 1 && (
                      <Group justify="space-between" gap="xs" wrap="wrap">
                        <Text size="xs" c="var(--ink-3)" className="tnum"><Trans>Chapters {currentPageLabel} of {visibleAllCount} matching</Trans></Text>
                        <Pagination
                          size="sm" value={currentChapterPage} total={chapterPageCount} siblings={isMobile ? 0 : 1} boundaries={1}
                          getItemProps={(page) => { const range = chapterPageLabels[page - 1]; return { children: range, 'aria-label': t`Chapters ${range}` } }}
                          onChange={(page) => { setChapterPage(page); selectAnchor.current = null; chapterTable?.scrollIntoView({ behavior: scrollBehavior(), block: 'start' }) }}
                        />
                      </Group>
                  )}
                </Stack>
            )}
          </Stack>
        </Tabs.Panel>
        <Tabs.Panel value="files">
          <div className="series-detail-files">{tab === 'files' && (<Suspense fallback={null}> <LazySeriesFilesSection seriesId={seriesId} /> </Suspense>)}</div>
        </Tabs.Panel>
        </div>
        {archiveModalOpen && (
          <Suspense fallback={null}>
            <LazyArchiveSeriesDialog
              opened onClose={() => { setArchiveModalOpen(false); setBinRefused(null) }} title={seriesTitle} seriesId={series.id}
              removeFiles={archiveRemoveFiles} onRemoveFilesChange={setArchiveRemoveFiles} canRemoveFiles={canDelete} loading={archiveSeries.isPending}
              onConfirm={() => archiveCurrent()} onConfirmPermanent={binRefused === 'archive' ? () => archiveCurrent(true) : undefined}
              leavingRating={
                ratesProvisionally(series)
                  ? { value: leavingRating, soFar: series.provisionalRating ?? null, onChange: setLeavingRating, breakdown: series.ratingBreakdown ?? null }
                  : undefined
              }
            />
          </Suspense>
        )}
        {removeFilesModalOpen && (
          <Suspense fallback={null}>
            <LazyRemoveArchivedFilesDialog
              opened onClose={() => { setRemoveFilesModalOpen(false); setBinRefused(null) }} title={t`Remove the files of ${seriesTitle}?`} loading={removeArchivedFiles.isPending}
              onConfirm={() => removeArchivedSeriesFiles()} onConfirmPermanent={binRefused === 'archiveFiles' ? () => removeArchivedSeriesFiles(true) : undefined}
            />
          </Suspense>
        )}
        {restoreModalOpen && (
          <Suspense fallback={null}>
            <LazyRestoreSeriesDialog
              opened onClose={() => setRestoreModalOpen(false)} seriesId={series.id} canDownload={canDownload} loading={restoreSeries.isPending} onRestore={restoreArchived}
            />
          </Suspense>
        )}
        <RemoveOfflineSeriesDialog
          opened={removeOfflineOpen} onClose={() => setRemoveOfflineOpen(false)} seriesTitle={series.displayTitle} chapterCount={offlineSaved}
          bytes={offlineBytes} onConfirm={() => { setRemoveOfflineOpen(false); void removeSeriesOffline(seriesId).catch(() => {}) }}
        />
        {deleteSeriesModalOpen && (
          <Suspense fallback={null}>
            <LazyRemoveSeriesDialog
              opened onClose={() => { setDeleteSeriesModalOpen(false); setBinRefused(null) }} title={t`Remove ${seriesTitle}?`} deleteFiles={deleteSeriesFiles}
              onDeleteFilesChange={setDeleteSeriesFiles} loading={deleteSeries.isPending} onConfirm={() => removeSeries()}
              onConfirmPermanent={binRefused === 'series' ? () => removeSeries(true) : undefined}
            >
              <Trans>Its chapters go with it, and Maki stops monitoring it.</Trans>
            </LazyRemoveSeriesDialog>
          </Suspense>
        )}
        {hasGroupSource && groupsOpen && (
          <Suspense fallback={null}>
            <LazySeriesScanlationGroupsModal
              seriesId={seriesId} opened onClose={() => setGroupsOpen(false)}
              onSaved={() => { notify.ok(staticT`Saved. Refreshing chapters to pick up the change.`); refresh.mutate(seriesId) }}
            />
          </Suspense>
        )}
        {conversionHistory && undoConversionOpen && (
          <Suspense fallback={null}><LazyUndoConversionModal opened onClose={() => setUndoConversionOpen(false)} seriesId={seriesId} history={conversionHistory} /></Suspense>
        )}
        <LazyOverlay open={requestModalOpen}>{(committed, onExited) => (
        <FormModal opened={committed && requestModalOpen} onExitTransitionEnd={onExited} onClose={() => setRequestModalOpen(false)} title={t`Request chapters of ${seriesTitle}`} gap={false}>
          <RequestForm
            chapterStart={requestStart} chapterEnd={requestEnd} note={requestNote} onChapterStart={setRequestStart} onChapterEnd={setRequestEnd}
            onNote={setRequestNote} pending={createRequest.isPending} label={t`Send request`} onCancel={() => setRequestModalOpen(false)}
            onSubmit={() =>
                  createRequest.mutate(
                      {
                        kind: 'Chapters', seriesId, chapterStart: requestStart === '' ? null : requestStart,
                        chapterEnd: requestEnd === '' ? null : requestEnd, note: requestNote.trim() || null,
                      },
                      {
                        onSuccess: () => { setRequestModalOpen(false); notify.ok(staticT`Requested, an admin will see it on the Requests page`) },
                      },
                  )
              }
          />
        </FormModal>
        )}</LazyOverlay>
        {pickChapter && (
          <Suspense fallback={null}>
            <LazySourceCompareModal key={pickChapter.id} seriesId={seriesId} mode="pick" chapter={pickChapter} opened onClose={() => setPickChapter(null)} />
          </Suspense>
        )}
        {notesPanel && notesChapter && (
          <Suspense fallback={null}>
            <LazyNotesPanel
              key={notesChapter.id} opened={notesPanel.open} onClose={() => setNotesPanel({ ...notesPanel, open: false })} chapterId={notesChapter.id}
              seriesId={seriesId} chapterLabel={chapterLabel(notesChapter)} spoilerGuard={!(notesChapterRead?.read || notesChapterRead?.watched)}
            />
          </Suspense>
        )}
        {upgradeNowModalOpen && (<Suspense fallback={null}><LazyUpgradeNowResultModal opened result={upgradeNowResult} onClose={() => setUpgradeNowModalOpen(false)} /></Suspense>)}
      </Tabs>
      {luckyPill}
    </SurfaceFrame>
  )
}

function ReadTimeEstimateText({ estimate }: { estimate: ReadTimeEstimate }) {
  const { seconds, style, remainingChapters, sampleChapters, seriesSpecific } = estimate
  const readingTime = formatReadingTime(seconds)
  const chaptersLeft = plural(remainingChapters, { one: '# chapter left', other: '# chapters left' })
  const basis = seriesSpecific
    ? plural(sampleChapters, {
        one: 'based on # chapter from this series',
        other: 'based on # chapters from this series',
      })
    : plural(sampleChapters, { one: 'based on # similar read', other: 'based on # similar reads' })
  return (
      <Stack gap={1}>
        <Text size="sm" fw={650} className="tnum"><Trans>About {readingTime}</Trans></Text>
        <Text size="xs" c="var(--ink-3)">
          {style === 'scrolling' ? (<Trans>{chaptersLeft} at your scrolling pace, {basis}.</Trans>) : (<Trans>{chaptersLeft} at your paged pace, {basis}.</Trans>)}
        </Text>
      </Stack>
  )
}
const creatorKey = (names: string | null | undefined) => (names ?? '').split(',').map((n) => n.trim().toLowerCase()).filter(Boolean).sort().join('|')

function sameCreators(story: string | null | undefined, art: string | null | undefined) { const key = creatorKey(story); return key !== '' && key === creatorKey(art) }

function CreatorNames({ role, names }:  { role: 'author' | 'artist' | 'studio'; names: string }) {
  const values = names.split(',').map((n) => n.trim()).filter(Boolean)
  return (
      <Text size="sm" c="var(--ink-2)">
        {values.map((value, i) => (
            <span key={`${i}:${value}`}>
          {i > 0 && ', '}
              <Anchor component={Link} to={`/creator/${encodeURIComponent(value)}?role=${role}`} inherit underline="hover"> {value} </Anchor>
        </span>
        ))}
      </Text>
  )
}

function ListedChapters({ known, specials }: { known: number; specials: number }) {
  const main = Math.max(0, known - specials)
  if (specials === 0) return <Plural value={known} one="# chapter" other="# chapters" />
  return (
      <Trans>
        <Plural value={main} one="# chapter" other="# chapters" />,{' '}
        <Plural value={specials} one="# extra" other="# extras" />
      </Trans>
  )
}

function RecordRow({ label, wide, children }: { label: string; wide?: boolean; children: ReactNode }) {
  return (
      <div className="series-record" data-wide={wide || undefined}>
        <Text size="xs" c="var(--ink-3)"> {label} </Text>
        <Text size="sm" c="var(--ink-2)" component="div"> {children} </Text>
      </div>
  )
}
