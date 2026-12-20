import { onChk, onVal } from '@/lib/events'
import { Muted, Hint, DefBtn, XsBtn } from '@/components/ui/Text'
import { pruneSelection } from '@/lib/pruneSelection'
import { SearchInput } from '@/components/ui/SearchInput'
import { errorText } from '@/api/errorText'
import { type FormEvent, Fragment, type ReactNode, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { retryableLazy } from '@/lib/retryableLazy'
import { LazyBoundary, LazyOverlay } from '@/components/LazyOverlay'
import { useKeptValue } from '@/lib/useKeptValue'
import { SectionErrorBoundary } from '@/components/SectionErrorBoundary'
import { hasPageState, usePageState, usePageStateMap } from '@/lib/pageState'
import { paramsToSpec, specToParams, VIEW_PARAM, viewFromParams } from '@/lib/libraryUrl'
import { onPageScroll, pageScrollTop, scrollPageTo } from '@/lib/pageScroll'
import { afterPaint } from '@/lib/afterPaint'
import { onRovingKeyDown } from '@/lib/rovingFocus'
import { shownRating } from '@/lib/rating'
import { fuzzyFilter, titleIndex } from '@/lib/fuzzySearch'
import { useStableActions } from '@/lib/useStableActions'
import { ActionIcon, Box, Button, UnstyledButton, Checkbox, Divider, Group, Menu, Modal, MultiSelect, Radio, SegmentedControl, Select, SimpleGrid, Stack, Text, TextInput } from '@mantine/core'
import {
  IconArchive, IconArchiveOff, IconBook, IconBookmark, IconCheck, IconChevronDown, IconDeviceFloppy, IconDeviceMobileCheck, IconEye,
  IconEyeOff, IconRanking, IconFileOff, IconFileText, IconFilter, IconFolderDown, IconFolderSymlink, IconListCheck, IconPencil, IconPhoto,
  IconPhotoCog, IconPlus, IconRefresh, IconScan, IconSearch, IconSettings, IconTable, IconListTree, IconBell, IconChevronLeft,
  IconChevronRight, IconColumns, IconArrowUp, IconArrowDown, IconStar, IconTag, IconTrash, IconTrashX, IconWand, IconX,
} from '@/lib/icons'
import { OverflowButton } from '@/components/ui/OverflowButton'
import { useIncognitoOptions } from '@/components/ui/incognito'
import { INCOGNITO_HELP } from '@/components/series/SeriesActionsMenu'
import { PAGE_CONVERSION_STOPS } from '@/api/pageConversion'
import { STOP_HINTS, STOP_LABELS } from '@/components/pageconversion/labels'
import { notifications, errToast, okToast } from '@/lib/toast'
import { useSeriesNotificationHelp, useSeriesNotificationOptions, type SeriesNotificationMode } from '@/components/ui/seriesNotifications'
import { useDebouncedValue } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { apiDelete, apiPost } from '@/api/client'
import { invalidateAll } from '@/api/queryHelpers'
import { runSeriesBulk, type SeriesBulkRequest } from '@/api/seriesBulk'
import {
  allowedContentRatings, CONTENT_RATING_LABELS, missingCount, useAutoMatchSources, useBulkArchiveSeries, useBulkSetReadingStatus,
  useBulkSetSeriesNotificationMode, useBulkSetUpgradeProfile, useBulkTag, useDeleteSavedFilter, useReorderSavedFilters,
  useSetDefaultSavedFilter, useDeleteSeries, useLibraryStats, useRemoveArchivedFiles, useRestoreSeries, useRootFolders, useSavedFilters,
  useSaveFilter, useRestoreSavedFilter, useSeries, useRateSeries, useTags, invalidateActivityVisibility,
} from '@/api/hooks'
import { useLibraryBundle } from '@/api/bundles'
import { useRatingFormat } from '@/api/ratings'
import { offersPermanentDelete } from '@/api/recycleBin'
import { affectedKeys } from '@/api/recommendationFeedback'
import { useUpgradeProfiles } from '@/api/upgrades'
import { useReadTracking } from '@/api/reader'
import { useAuth } from '@/auth/AuthProvider'
import { useLabel } from '@/i18n-context'
import { useSourceLabel } from '@/sourceLabels'
import { useLingui } from '@lingui/react'
import { Trans, Plural, useLingui as useLinguiMacro } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { LibraryFilterSpec, RestoreSeriesResponse, SavedFilterDto, SeriesDto } from '@/api/types'
import { PosterSkeletons } from '@/components/PosterSkeletons'
import { TableSkeleton } from '@/components/ui/TableSkeleton'
import { TYPE_LABELS, TYPE_OPTIONS } from '@/components/CatalogueFilters'
import { CoverCard, type OfflineAvailability } from '@/components/ui/CoverCard'
import { ModalFooter, ModalHeading } from '@/components/ui/ModalShell'
import { MODAL_SIZE } from '@/components/ui/modalSizes'
import { SeriesRow } from '@/components/ui/SeriesRow'
import { EmptyState } from '@/components/ui/EmptyState'
import { DrillChoices } from '@/components/ui/DrillPanel'
import { useActiveFilterChips, type FilterOption, type LibraryFilterOptions, type LibraryFilterValues } from '@/components/library/libraryFilterChips'
import { PageHeader } from '@/components/ui/PageHeader'
import { Panel } from '@/components/ui/Panel'
import { FigureStrip } from '@/components/ui/FigureStrip'
import { TagChip } from '@/components/ui/TagChip'
import { CountIndicator } from '@/components/ui/CountIndicator'
import { FilterMenuButton, SortControl } from '@/components/ListControls'
import { SurfaceFrame } from '@/components/ui/SurfaceFrame'
import { LuckyButton } from '@/components/LuckyButton'
import { isUnfinished } from '@/lib/lucky'
import { WINDOW_MIN_ITEMS } from '@/components/ui/useWindowedRows'
import { ArchivedSeriesCard, type ArchivedCardAction } from '@/components/series/ArchivedSeriesCard'
import { ArchivedList } from '@/components/library/ArchivedList'
import { GROUP_BY_LABELS, GROUP_BY_VALUES, groupSeries, STATUS_ORDER, useCollapsedGroups, type GroupBy } from '@/components/library/libraryGroups'
import { LibraryGroupHeader, WindowedItems } from '@/components/library/LibraryGroupHeader'
import { DEFAULT_LIBRARY_COLUMNS, LIBRARY_COLUMN_LABELS, LIBRARY_COLUMNS, readLibraryColumns, writeLibraryColumns, type LibraryColumn } from '@/components/library/libraryColumns'
import { showBulkRestoreQueued, showRestoreResult } from '@/components/series/restoreToast'
import { DensityMenuItems, POSTER_COLS_BY_DENSITY, readStored, ToolbarMenuButton, ViewModeToggle, writeStored } from '@/components/ui/viewPrefs'
import { READING_STATUSES, readingStatusVisual, seriesProgressVisual, seriesStatusVisual, type ReadingStatus } from '@/components/ui/status'
import { formatNumber } from '@/format'
import { useOfflineAvailableSeriesIds, useOfflineSeriesIds } from '@/pwa/offlineChapters'
import { useConnectivity } from '@/lib/connectivity'
import { Tooltip } from '@/components/ui/Tooltip'
import { FormModal } from '@/components/FormModal'

const LazyLibraryFilterPanel = retryableLazy(() => import('@/components/library/LibraryFilterPanel').then((m) => ({ default: m.LibraryFilterPanel })))
const LazyTagManagerModal = retryableLazy(() => import('@/components/TagManagerModal').then((m) => ({ default: m.TagManagerModal })))
const LazyRemoveSeriesDialog = retryableLazy(() => import('@/components/series/RemoveSeriesDialog').then((m) => ({ default: m.RemoveSeriesDialog })))
const LazyArchiveSeriesDialog = retryableLazy(() => import('@/components/series/ArchiveSeriesDialog').then((m) => ({ default: m.ArchiveSeriesDialog })))
const LazyRestoreSeriesDialog = retryableLazy(() => import('@/components/series/RestoreSeriesDialog').then((m) => ({ default: m.RestoreSeriesDialog })))
const LazyRemoveArchivedFilesDialog = retryableLazy(() => import('@/components/series/RemoveArchivedFilesDialog').then((m) => ({ default: m.RemoveArchivedFilesDialog })))
const loadLibraryTable = () => import('@/components/library/LibraryTable')
const LazyLibraryTableFrame = retryableLazy(() => loadLibraryTable().then((m) => ({ default: m.LibraryTableFrame })))
const LazyLibraryTableHeader = retryableLazy(() => loadLibraryTable().then((m) => ({ default: m.LibraryTableHeader })))
const LazyLibraryTableBody = retryableLazy(() => loadLibraryTable().then((m) => ({ default: m.LibraryTableBody })))
const LazyLibraryTableRow = retryableLazy(() => loadLibraryTable().then((m) => ({ default: m.LibraryTableRow })))
const EMPTY_FACET_OPTIONS: FilterOption[] = []
const SORT_VALUES = ['added', 'title', 'incomplete', 'status', 'read', 'rating', 'downloaded', 'year', 'score', 'unread', 'released', 'chapters', 'author', 'archived'] as const
type LibraryScope = 'library' | 'archived'
const SCOPE_SORTS: Record<LibraryScope, readonly string[]> = {
  library: SORT_VALUES.filter((v) => v !== 'archived'), archived: ['archived', 'title', 'rating', 'read', 'year', 'score', 'chapters', 'author'],
}
const SORT_LABELS: Record<string, MessageDescriptor> = {
  added: msg`Recently added`, title: msg`Title`, incomplete: msg`Most missing`, status: msg`Status`, read: msg`Recently read`, rating: msg`My rating`,
  downloaded: msg`Last downloaded`, year: msg`Year`, score: msg`Community score`, unread: msg`Most unread`, released: msg`Latest chapter released`,
  chapters: msg`Chapter count`, author: msg`Author`, archived: msg({ message: 'Recently archived', context: 'series' }),
}
type SortDir = 'asc' | 'desc'
const SORT_DEFAULT_DIR: Record<string, SortDir> = {
  added: 'desc', title: 'asc', incomplete: 'desc', status: 'asc', read: 'desc', rating: 'desc', downloaded: 'desc', year: 'desc',
  score: 'desc', unread: 'desc', released: 'desc', chapters: 'desc', author: 'asc', archived: 'desc',
}
const toTime = (iso: string | null | undefined): number | null => {
  if (!iso) return null
  const t = Date.parse(iso)
  return Number.isNaN(t) ? null : t
}
const statusRank = (status: string) => { const i = STATUS_ORDER.indexOf(status); return i === -1 ? STATUS_ORDER.length : i }
const unreadCount = (s: SeriesDto) => Math.max(0, s.chapterFileCount - (s.readChapterCount ?? 0))
const authorOf = (s: SeriesDto) => (s.authorStory || s.authorArt || '').trim().toLowerCase() || null
const needsRedownloadChoice = (s: SeriesDto | undefined) => s != null && s.chapterFileCount === 0 && s.removedChapterCount > 0
const readPercent = (s: SeriesDto, readTracking: boolean) => Math.round(seriesProgressVisual(s, readTracking).readPct ?? 0)
const chapterCount = (s: SeriesDto, mode: string) => mode === 'total' ? s.wantedChapterCount || s.knownChapterCount || 0 : s.chapterFileCount
const matches = <T,>(wanted: T[], has: T[] | undefined, mode: string) => {
  const owned = has ?? []
  return mode === 'all' ? wanted.every((w) => owned.includes(w)) : wanted.some((w) => owned.includes(w))
}

function titleSortKey(s: SeriesDto): string {
  if (s.displayTitle === s.title) return s.sortTitle
  const lowered = s.displayTitle.toLowerCase()
  const article = ['the ', 'a ', 'an '].find((a) => lowered.startsWith(a))
  return article ? lowered.slice(article.length) : lowered
}

function sortSeriesList(list: SeriesDto[], sort: string, dir: SortDir): void {
  const sign = dir === 'asc' ? 1 : -1
  const cmpNull = <T,>(x: T | null, y: T | null, cmp: (a: T, b: T) => number) => x == null || y == null ? (x == null ? (y == null ? 0 : 1) : -1) : cmp(x, y) * sign
  const sortByTime = (pick: (s: SeriesDto) => string | null | undefined, nonNull = false) => {
    const times = new Map(list.map((s) => [s.id, toTime(pick(s))]))
    list.sort(nonNull ? (a, b) => ((times.get(a.id) ?? 0) - (times.get(b.id) ?? 0)) * sign : (a, b) => cmpNull(times.get(a.id) ?? null, times.get(b.id) ?? null, (x, y) => x - y))
  }
  const sortNum = (pick: (s: SeriesDto) => number | null) => list.sort((a, b) => cmpNull(pick(a), pick(b), (x, y) => x - y))
  switch (sort) {
    case 'title': list.sort((a, b) => titleSortKey(a).localeCompare(titleSortKey(b)) * sign); return
    case 'incomplete': list.sort((a, b) => (missingCount(a) - missingCount(b)) * sign); return
    case 'status': list.sort((a, b) => (statusRank(a.status) - statusRank(b.status)) * sign); return
    case 'read': sortByTime((s) => s.lastReadAt); return
    case 'rating': sortNum(shownRating); return
    case 'downloaded': sortByTime((s) => s.lastDownloadedAt); return
    case 'year': sortNum((s) => s.year); return
    case 'score': sortNum((s) => s.communityRating ?? null); return
    case 'unread': list.sort((a, b) => (unreadCount(a) - unreadCount(b)) * sign); return
    case 'released': sortByTime((s) => s.latestChapterAt); return
    case 'chapters': list.sort((a, b) => (chapterCount(a, 'total') - chapterCount(b, 'total')) * sign); return
    case 'author': list.sort((a, b) => cmpNull(authorOf(a), authorOf(b), (x, y) => x.localeCompare(y))); return
    case 'archived': sortByTime((s) => s.archivedAt); return
    default: sortByTime((s) => s.added, true)
  }
}

function creditsOf(s: SeriesDto): string[] {
  const names = new Set<string>()
  for (const credit of [s.authorStory, s.authorArt]) {
    for (const name of (credit ?? '').split(',')) {
      const trimmed = name.trim()
      if (trimmed) names.add(trimmed)
    }
  }
  return [...names]
}
const OVERRIDE_VALUES = ['readCleanup', 'pageConversion'] as const
const OVERRIDE_LABELS: Record<string, MessageDescriptor> = { readCleanup: msg`Read file cleanup`, pageConversion: msg`Page conversion`, }
const DAY_MS = 86_400_000
type ViewMode = 'grid' | 'list' | 'table'
const VIEW_MODES: readonly ViewMode[] = ['grid', 'list', 'table']
type Density = 'compact' | 'default' | 'comfortable'
const MEM_BY_SCOPE: Record<LibraryScope, string> = { library: 'library', archived: 'library:archived' }
const LS_VIEW = 'library-view'
const LS_DENSITY = 'library-density'

function facetOptions(series: SeriesDto[] | undefined, pick: (s: SeriesDto) => string[] | undefined, label: (value: string) => string = (v) => v) {
  const counts = new Map<string, number>()
  for (const s of series ?? []) { for (const value of pick(s) ?? []) counts.set(value, (counts.get(value) ?? 0) + 1) }
  return [...counts.entries()] .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])) .map(([value, count]) => ({ value, name: label(value), label: `${label(value)} (${count})` }))
}
const FILTER_KEYS: { [K in keyof LibraryFilterValues]: string } = {
  status: 'status', types: 'types', tags: 'tags', tagMatch: 'tag-match', excludeTags: 'exclude-tags', untaggedOnly: 'untagged',
  genres: 'genres', excludeGenres: 'exclude-genres', genreMatch: 'genre-match', metaTags: 'meta-tags', metaTagMatch: 'meta-tag-match',
  contentRatings: 'content-ratings', readingStatuses: 'reading-statuses', readRange: 'read-range', ratingState: 'rating-state',
  ratingRange: 'rating-range', communityRange: 'community-rating-range', chapterMin: 'chapter-min', chapterMax: 'chapter-max',
  chapterMode: 'chapter-mode', monitored: 'monitored', completeness: 'completeness', sources: 'sources', sourceMatch: 'source-match',
  sourceState: 'source-state', fileSources: 'file-sources', fileSourceMatch: 'file-source-match', qualityProfile: 'quality-profile',
  yearMin: 'year-min', yearMax: 'year-max', credits: 'credits', publishers: 'publishers', rootFolders: 'root-folders',
  incognito: 'incognito', muted: 'muted', anime: 'anime', clash: 'numbering-clash', overrides: 'overrides', addedWithin: 'added-within',
}
const FILTER_DEFAULTS: LibraryFilterValues = {
  status: 'all', types: [], tags: [], tagMatch: 'any', excludeTags: [], untaggedOnly: false, genres: [], excludeGenres: [], genreMatch: 'any',
  metaTags: [], metaTagMatch: 'any', contentRatings: [], readingStatuses: [], readRange: [0, 100], ratingState: 'all', ratingRange: [1, 10],
  communityRange: [0, 10], chapterMin: null, chapterMax: null, chapterMode: 'downloaded', monitored: 'all', completeness: 'all', sources: [],
  sourceMatch: 'any', sourceState: 'all', fileSources: [], fileSourceMatch: 'any', qualityProfile: 'all', yearMin: null, yearMax: null,
  credits: [], publishers: [], rootFolders: [], incognito: 'all', muted: 'all', anime: 'all', clash: 'all', overrides: [], addedWithin: null,
}
const DEFAULT_SPEC: LibraryFilterSpec = {
  query: '', status: 'all', types: [], tagIds: [], tagMatch: 'any', monitored: 'all', completeness: 'all', sort: 'added', sortDir: '', excludeTagIds: [], excludeGenres: [],
  untaggedOnly: false, genres: [], genreMatch: 'any', metadataTags: [], metadataTagMatch: 'any', readMin: 0, readMax: 100, chapterMin: null, chapterMax: null,
  chapterMode: 'downloaded', contentRatings: [], sources: [], sourceMatch: 'any', sourceState: 'all', fileSources: [], fileSourceMatch: 'any', qualityProfile: 'all',
  ratingState: 'all', ratingMin: 1, ratingMax: 10, communityRatingMin: 0, communityRatingMax: 10, readingStatuses: [], yearMin: null, yearMax: null, credits: [], publishers: [],
  rootFolderIds: [], incognito: 'all', muted: 'all', anime: 'all', numberingClash: 'all', overrides: [], addedWithinDays: null, groupBy: 'none',
}
type FilterGroup = 'series' | 'tags' | 'ratings' | 'monitoring'
const DEFAULT_PROFILE_FILTER = 'default'
const SOURCE_STATE_VALUES = ['all', 'none', 'hasDisabled', 'noneEnabled', 'hasEnabled'] as const
const SOURCE_STATE_LABELS: Record<string, MessageDescriptor> = {
  all: msg`Any`, none: msg`No sources linked`, hasDisabled: msg`Has a disabled source`, noneEnabled: msg`Linked, but nothing enabled`, hasEnabled: msg`At least one enabled`,
}

function matchesSourceState(s: SeriesDto, state: string): boolean {
  const linked = s.sources ?? []
  const enabled = s.enabledSources ?? []
  if (state === 'none') return linked.length === 0
  if (state === 'hasDisabled') return linked.length > enabled.length
  if (state === 'noneEnabled') return linked.length > 0 && enabled.length === 0
  if (state === 'hasEnabled') return enabled.length > 0
  return true
}
const CHAPTER_MODE_VALUES = ['downloaded', 'total'] as const
const CHAPTER_MODE_LABELS: Record<string, MessageDescriptor> = { downloaded: msg`Downloaded`, total: msg`Total` }
const RATING_STATE_VALUES = ['all', 'rated', 'unrated'] as const
const RATING_STATE_LABELS: Record<string, MessageDescriptor> = { all: msg`Any`, rated: msg`Rated`, unrated: msg`Unrated` }
const MATCH_MODE_VALUES = ['any', 'all'] as const
const MATCH_MODE_LABELS: Record<string, MessageDescriptor> = { any: msg`Any`, all: msg`All` }
const BULK_ACTION_LABELS: Record<string, MessageDescriptor> = {
  'Search missing': msg`Search missing`, Refresh: msg`Refresh`, Metadata: msg`Metadata`, Remove: msg`Remove`, 'Set monitoring': msg`Set monitoring`,
  'Quality profile': msg`Quality profile`, Move: msg`Move`, Rescan: msg`Rescan files`, Rename: msg`Rename files`, 'Mark read': msg`Mark read`, 'Mark unread': msg`Mark unread`,
  Incognito: msg`Incognito`, 'Read file cleanup': msg`Clean up read files`, 'Page conversion': msg`Page conversion`, Archive: msg({ message: 'Archive', context: 'series' }),
  Restore: msg({ message: 'Restore', context: 'series' }), 'Remove files': msg`Remove files`, Delete: msg`Delete`,
}
type BulkSetting = 'Incognito' | 'Read file cleanup' | 'Page conversion'
const BULK_SETTING_ENDPOINTS: Record<BulkSetting, string> = { Incognito: 'incognito', 'Read file cleanup': 'readcleanup', 'Page conversion': 'pageconversion' }
const BULK_SETTING_FIRST: Record<BulkSetting, string> = { Incognito: 'Off', 'Read file cleanup': 'Default', 'Page conversion': 'Default' }
type SimpleModal =
  | 'tagManager' | 'saveFilter' | 'tag' | 'autoMatch' | 'rename' | 'comicInfo'
  | 'readState' | 'delete' | 'archive' | 'monitor' | 'profile' | 'readingStatus'
  | 'notify' | 'move' | 'columns'

function ActionModal({ open, onClose, size = MODAL_SIZE.default, title, description, children }:  { open: boolean; onClose: () => void; size?: string | number; title: ReactNode; description?: ReactNode; children: ReactNode }) {
  return (
    <LazyOverlay open={open}>
      {(committed, onExited) => (
        <Modal
          opened={committed && open} onExitTransitionEnd={onExited} onClose={onClose} size={size}
          title={title ? <ModalHeading title={title} description={description} /> : undefined}
        >
          {children}
        </Modal>
      )}
    </LazyOverlay>
  )
}

export default function LibraryPage({ scope = 'library' }: { scope?: LibraryScope }) { return <LibraryBody key={scope} scope={scope} /> }

function LibraryBody({ scope }: { scope: LibraryScope }) {
  const archivedScope = scope === 'archived'
  const MEM = MEM_BY_SCOPE[scope]
  const renderLabel = useLabel()
  const { i18n, _ } = useLingui()
  const { t } = useLinguiMacro()
  const notificationOptions = useSeriesNotificationOptions()
  const [searchParams, setSearchParams] = useSearchParams()
  const [viewMode, setViewMode] = useState<ViewMode>(() => viewFromParams(searchParams, VIEW_MODES) ?? readStored(LS_VIEW, VIEW_MODES, 'grid'))
  const shownView: ViewMode = archivedScope && viewMode === 'table' ? 'list' : viewMode
  const contentRef = useRef<HTMLDivElement>(null)
  const viewAnchorRef = useRef<{ seriesId: number; offset: number } | null>(null)
  const captureViewAnchor = () => {
    if (pageScrollTop() <= 8) { viewAnchorRef.current = null; return }
    const container = contentRef.current
    if (!container) return
    const anchorLine = Math.max(0, indexRef.current?.getBoundingClientRect().bottom ?? 0) + 8
    for (const el of container.querySelectorAll<HTMLElement>('[data-series-id]')) {
      const rect = el.getBoundingClientRect()
      if (rect.bottom > anchorLine) {
        const seriesId = Number(el.dataset.seriesId)
        if (!Number.isNaN(seriesId)) viewAnchorRef.current = { seriesId, offset: Math.max(0, rect.top - anchorLine) }
        return
      }
    }
    viewAnchorRef.current = null
  }
  const chooseView = (mode: ViewMode) => {
    if ((archivedScope && mode === 'table' ? 'list' : mode) !== shownView) captureViewAnchor()
    setViewMode(mode)
    writeStored(LS_VIEW, mode)
  }
  const [tableColumns, setTableColumns] = useState<LibraryColumn[]>(readLibraryColumns)
  const changeColumns = (next: LibraryColumn[]) => { setTableColumns(next); writeLibraryColumns(next) }
  const [density, setDensity] = useState<Density>(() => readStored(LS_DENSITY, ['compact', 'default', 'comfortable'], 'default'))
  const libraryBundlePending = useLibraryBundle(true)
  const { data: allSeries, isLoading: seriesLoading, error, refetch: refetchSeries, isRefetching: isRefetchingSeries } = useSeries(!libraryBundlePending)
  const isLoading = seriesLoading || libraryBundlePending
  const series = useMemo(() => allSeries?.filter((s) => (s.archivedAt != null) === archivedScope), [allSeries, archivedScope])
  const archivedCount = useMemo(() => (allSeries ?? []).reduce((n, s) => (s.archivedAt != null ? n + 1 : n), 0), [allSeries])
  const { me, can } = useAuth()
  const { data: rootFolders } = useRootFolders()
  const { data: tags } = useTags(!libraryBundlePending)
  const { data: savedFilters } = useSavedFilters(!libraryBundlePending)
  const shownSavedFilters = archivedScope ? [] : (savedFilters ?? [])
  const sourceLabel = useSourceLabel(!libraryBundlePending)
  const saveFilter = useSaveFilter()
  const deleteSavedFilter = useDeleteSavedFilter()
  const restoreSavedFilter = useRestoreSavedFilter()
  const reorderSavedFilters = useReorderSavedFilters()
  const setDefaultSavedFilter = useSetDefaultSavedFilter()
  const bulkTag = useBulkTag()
  const bulkNotifications = useBulkSetSeriesNotificationMode()
  const bulkReadingStatus = useBulkSetReadingStatus()
  const bulkUpgradeProfile = useBulkSetUpgradeProfile()
  const { data: upgradeProfiles } = useUpgradeProfiles(!libraryBundlePending)
  const autoMatch = useAutoMatchSources()
  const readTracking = useReadTracking()
  const stats = useLibraryStats(!libraryBundlePending)
  const bulkArchive = useBulkArchiveSeries()
  const restoreSeries = useRestoreSeries()
  const removeArchivedFiles = useRemoveArchivedFiles()
  const deleteSeries = useDeleteSeries()
  const rateSeries = useRateSeries()
  const { format: formatRating } = useRatingFormat(!libraryBundlePending)
  const canArchive = can('ArchiveSeries')
  const canDelete = can('DeleteSeries')
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const luckyPool = useMemo(() => (series ?? []).filter(isUnfinished).map((s) => ({ key: String(s.id), title: s.displayTitle, coverUrl: s.coverUrl })), [series])
  const [query, setQuery] = usePageState(`${MEM}:query`, '')
  const [debouncedQuery] = useDebouncedValue(query, 200)
  const scopeSorts = SCOPE_SORTS[scope]
  const defaultSort = scopeSorts[0]
  const [storedSort, setSort] = usePageState(`${MEM}:sort`, defaultSort)
  const sort = scopeSorts.includes(storedSort) ? storedSort : defaultSort
  const [sortDirOverride, setSortDirOverride] = usePageState<SortDir | ''>(`${MEM}:sort-dir`, '')
  const sortDir: SortDir = sortDirOverride || SORT_DEFAULT_DIR[sort] || 'desc'
  const [f, filterSetters, patchFilters] = usePageStateMap<LibraryFilterValues>(MEM, FILTER_KEYS, FILTER_DEFAULTS)
  const [storedGroupBy, setGroupBy] = usePageState<string>(`${MEM}:group-by`, 'none')
  const groupBy: GroupBy = (GROUP_BY_VALUES as readonly string[]).includes(storedGroupBy) ? (storedGroupBy as GroupBy) : 'none'
  const collapsedGroups = useCollapsedGroups(groupBy)
  const [activeFilterId, setActiveFilterId] = usePageState<number | null>(`${MEM}:saved-filter`, null)
  const [filtersOpen, setFiltersOpen] = usePageState(`${MEM}:filters-open`, false)
  const [onDeviceOnly, setOnDeviceOnly] = usePageState(`${MEM}:on-device`, false)
  const offlineSeries = useOfflineSeriesIds()
  const onDevice = onDeviceOnly && offlineSeries.size > 0
  const isOffline = useConnectivity() === 'offline'
  const availableOffline = useOfflineAvailableSeriesIds(isOffline)
  const offlineOf = (id: number): OfflineAvailability | undefined => !isOffline ? undefined : availableOffline.has(id) ? 'saved' : 'unavailable'
  const [urlSpec] = useState(() => paramsToSpec(searchParams, SCOPE_SORTS[scope]))
  const [urlHydrated, setUrlHydrated] = useState(urlSpec === null)
  const [freshView] = useState(() => urlSpec === null && scope === 'library' && !hasPageState(`${MEM}:sort`))
  const defaultApplied = useRef(false)
  const [modal, setModal] = useState<SimpleModal | null>(null)
  const closeModal = () => setModal(null)
  const [renameTarget, setRenameTarget] = useState<SavedFilterDto | null>(null)
  const [renameValue, setRenameValue] = useState('')
  const [filterName, setFilterName] = useState('')
  const [tagsToAdd, setTagsToAdd] = useState<string[]>([])
  const [tagsToRemove, setTagsToRemove] = useState<string[]>([])
  const [selectMode, setSelectMode] = useState(false)
  const [selected, setSelected] = useState<Set<number>>(new Set())
  const [busy, setBusy] = useState<string | null>(null)
  const [deleteFiles, setDeleteFiles] = useState(false)
  const [bulkProfile, setBulkProfile] = useState<string>(DEFAULT_PROFILE_FILTER)
  const [monitorMode, setMonitorMode] = useState('All')
  const [bulkReadingStatusValue, setBulkReadingStatusValue] = useState<ReadingStatus>('Reading')
  const [notifyMode, setNotifyMode] = useState<SeriesNotificationMode>('Default')
  const notificationHelp = useSeriesNotificationHelp(notifyMode)
  const [moveTarget, setMoveTarget] = useState<string | null>(null)
  const [moveFiles, setMoveFiles] = useState(true)
  const [replaceComicInfoTitles, setReplaceComicInfoTitles] = useState(false)
  const [settingModal, setSettingModal] = useState<BulkSetting | null>(null)
  const shownSetting = useKeptValue(settingModal)
  const [settingValue, setSettingValue] = useState('')
  const incognitoOptions = useIncognitoOptions()
  const [archiveRemoveFiles, setArchiveRemoveFiles] = useState(false)
  const [archiveBinRefused, setArchiveBinRefused] = useState<number[]>([])
  const [restoreAsk, setRestoreAsk] = useState<{ series: SeriesDto | null; removed: number } | null>(null)
  const [removeFilesAsk, setRemoveFilesAsk] = useState<{ series: SeriesDto | null; binRefused: boolean } | null>(null)
  const [deleteOne, setDeleteOne] = useState<{ series: SeriesDto; binRefused: boolean } | null>(null)
  const [deleteOneFiles, setDeleteOneFiles] = useState(false)
  const hasQuery = debouncedQuery.trim().length > 0
  const titlesOf = useMemo(() => hasQuery ? titleIndex(series ?? [], (s) => [s.title, s.displayTitle, s.originalTitle, ...(s.altTitleNames ?? [])]) : null, [series, hasQuery])
  const visible = useMemo(() => {
    const wantedTags = !f.untaggedOnly && f.tags.length > 0 ? f.tags.map(Number) : null
    const excludedTags = !f.untaggedOnly && f.excludeTags.length > 0 ? f.excludeTags.map(Number) : null
    const addedCutoff = f.addedWithin != null ? Date.now() - f.addedWithin * DAY_MS : null
    const checkCommunity = f.communityRange[0] > 0 || f.communityRange[1] < 10
    const checkRead = f.readRange[0] > 0 || f.readRange[1] < 100
    let list = (series ?? []).filter((s) => {
      if (onDevice && !offlineSeries.has(s.id)) return false
      if (f.status !== 'all' && s.status !== f.status) return false
      if (f.types.length > 0 && (s.type == null || !f.types.includes(s.type))) return false
      if (f.readingStatuses.length > 0 && !f.readingStatuses.includes(s.readingStatus)) return false
      if (f.untaggedOnly && (s.tagIds ?? []).length > 0) return false
      if (wantedTags && !matches(wantedTags, s.tagIds, f.tagMatch)) return false
      if (excludedTags && excludedTags.some((id) => (s.tagIds ?? []).includes(id))) return false
      if (f.genres.length > 0 && !matches(f.genres, s.genres, f.genreMatch)) return false
      if (f.excludeGenres.length > 0 && f.excludeGenres.some((g) => (s.genres ?? []).includes(g))) return false
      if (f.metaTags.length > 0 && !matches(f.metaTags, s.metadataTags, f.metaTagMatch)) return false
      if (f.contentRatings.length > 0 && (s.contentRating == null || !f.contentRatings.includes(s.contentRating))) return false
      if (f.ratingState === 'unrated' && shownRating(s) != null) return false
      if (f.ratingState === 'rated') {
        const r = shownRating(s)
        if (r == null || r < f.ratingRange[0] || r > f.ratingRange[1]) return false
      }
      if (checkCommunity && (s.communityRating == null || s.communityRating < f.communityRange[0] || s.communityRating > f.communityRange[1])) return false
      if (f.monitored !== 'all' && s.monitored !== (f.monitored === 'monitored')) return false
      if (f.qualityProfile !== 'all' && (f.qualityProfile === DEFAULT_PROFILE_FILTER ? s.upgradeProfileId != null : String(s.upgradeProfileId) !== f.qualityProfile)) return false
      if (f.completeness !== 'all' && (f.completeness === 'behind' ? missingCount(s) <= 0 : missingCount(s) > 0)) return false
      if ((f.yearMin != null || f.yearMax != null) && (s.year == null || (f.yearMin != null && s.year < f.yearMin) || (f.yearMax != null && s.year > f.yearMax))) return false
      if (f.credits.length > 0 && !creditsOf(s).some((name) => f.credits.includes(name))) return false
      if (f.publishers.length > 0 && (s.publisher == null || !f.publishers.includes(s.publisher))) return false
      if (f.rootFolders.length > 0 && !f.rootFolders.includes(String(s.rootFolderId))) return false
      if (f.incognito !== 'all' && (s.incognito !== 'Off') !== (f.incognito === 'on')) return false
      if (f.muted !== 'all' && (s.notificationMode === 'Muted') !== (f.muted === 'muted')) return false
      if (f.anime !== 'all' && s.hasAnime !== (f.anime === 'has')) return false
      if (f.clash !== 'all' && (s.numberingClash != null) !== (f.clash === 'clash')) return false
      if (f.overrides.length > 0 && !(
        (f.overrides.includes('readCleanup') && s.readFileCleanup !== 'Default') || (f.overrides.includes('pageConversion') && s.pageConversion !== 'Default')
      )) return false
      if (addedCutoff != null && (toTime(s.added) ?? 0) < addedCutoff) return false
      if (f.sourceState !== 'all' && !matchesSourceState(s, f.sourceState)) return false
      if (f.sources.length > 0 && !matches(f.sources, s.sources, f.sourceMatch)) return false
      if (f.fileSources.length > 0 && !matches(f.fileSources, s.fileSources, f.fileSourceMatch)) return false
      if (f.chapterMin != null || f.chapterMax != null) {
        const n = chapterCount(s, f.chapterMode)
        if ((f.chapterMin != null && n < f.chapterMin) || (f.chapterMax != null && n > f.chapterMax)) return false
      }
      if (checkRead) {
        const pct = readPercent(s, readTracking)
        if (pct < f.readRange[0] || pct > f.readRange[1]) return false
      }
      return true
    })
    sortSeriesList(list, sort, sortDir)
    if (titlesOf) list = fuzzyFilter(list, debouncedQuery, titlesOf)
    if (isOffline) list = [...list.filter((s) => availableOffline.has(s.id)), ...list.filter((s) => !availableOffline.has(s.id))]
    return list
  }, [series, titlesOf, debouncedQuery, f, readTracking, sort, sortDir, onDevice, offlineSeries, isOffline, availableOffline])
  const groups = useMemo(() => groupSeries(visible, groupBy, { tags: tags ?? [], rootFolders: rootFolders ?? [] }), [visible, groupBy, tags, rootFolders])
  const hasCommunityRatings = useMemo(() => (series ?? []).some((s) => s.communityRating != null) || f.communityRange[0] > 0 || f.communityRange[1] < 10, [series, f.communityRange])
  const statusOptions = useMemo(() => ['all', ...[...new Set((series ?? []).map((s) => s.status))].sort()], [series])
  const typeOptions = useMemo(() => {
    const present = new Set((series ?? []).map((s) => s.type))
    return TYPE_OPTIONS.filter((v) => present.has(v)).map((v) => ({ value: v, label: renderLabel(TYPE_LABELS[v]) }))
  }, [series, renderLabel, i18n.locale])
  const tagOptions = useMemo(() => (tags ?? []).map((t) => ({ value: String(t.id), name: t.label, label: `${t.label} (${t.seriesCount})` })), [tags])
  useEffect(() => {
    if (tags == null) return
    const known = new Set(tagOptions.map((o) => o.value))
    const dropStale = (cur: string[]) => { const next = cur.filter((id) => known.has(id)); return next.length === cur.length ? cur : next }
    filterSetters.tags(dropStale)
    filterSetters.excludeTags(dropStale)
  }, [tags, tagOptions, filterSetters])
  const creditOptions = useMemo(() => (filtersOpen || f.credits.length > 0 ? facetOptions(series, creditsOf) : EMPTY_FACET_OPTIONS), [series, filtersOpen, f.credits.length])
  const publisherOptions = useMemo(() => (filtersOpen || f.publishers.length > 0 ? facetOptions(series, (s) => (s.publisher ? [s.publisher] : undefined)) : EMPTY_FACET_OPTIONS), [series, filtersOpen, f.publishers.length])
  const rootFolderOptions = useMemo(() => (rootFolders ?? []).map((rf) => ({ value: String(rf.id), label: rf.path })), [rootFolders])
  const showRootFolderFilter = rootFolderOptions.length > 1 || f.rootFolders.length > 0
  const genreOptions = useMemo(() => (filtersOpen || f.genres.length > 0 || f.excludeGenres.length > 0 ? facetOptions(series, (s) => s.genres) : EMPTY_FACET_OPTIONS), [series, filtersOpen, f.genres.length, f.excludeGenres.length])
  const metaTagOptions = useMemo(() => (filtersOpen || f.metaTags.length > 0 ? facetOptions(series, (s) => s.metadataTags) : EMPTY_FACET_OPTIONS), [series, filtersOpen, f.metaTags.length])
  const sourceOptions = useMemo(() => (filtersOpen || f.sources.length > 0 ? facetOptions(series, (s) => s.sources, sourceLabel) : EMPTY_FACET_OPTIONS), [series, sourceLabel, filtersOpen, f.sources.length])
  const fileSourceOptions = useMemo(() => (filtersOpen || f.fileSources.length > 0 ? facetOptions(series, (s) => s.fileSources, sourceLabel) : EMPTY_FACET_OPTIONS), [series, sourceLabel, filtersOpen, f.fileSources.length])
  const contentRatingOptions = useMemo(
    () => allowedContentRatings(me?.maxContentRating).map((v) => ({ value: v, label: renderLabel(CONTENT_RATING_LABELS[v]) })),
    [me?.maxContentRating, renderLabel, i18n.locale],
  )
  const readingStatusOptions = useMemo(() => READING_STATUSES.map((v) => ({ value: v, label: renderLabel(readingStatusVisual(v).label) })), [renderLabel, i18n.locale])
  const { overrideOptions, groupByOptions, sortOptions, sourceStateOptions, chapterModeOptions, ratingStateOptions, matchModeOptions } = useMemo(() => {
    const mapOpts = (vals: readonly string[], labels: Record<string, MessageDescriptor>) => vals.map((value) => ({ value, label: _(labels[value]) }))
    return {
      overrideOptions: mapOpts(OVERRIDE_VALUES, OVERRIDE_LABELS),
      groupByOptions: mapOpts(GROUP_BY_VALUES.filter((v) => v !== 'rootFolder' || (rootFolders ?? []).length > 1 || groupBy === 'rootFolder'), GROUP_BY_LABELS),
      sortOptions: mapOpts(scopeSorts, SORT_LABELS), sourceStateOptions: mapOpts(SOURCE_STATE_VALUES, SOURCE_STATE_LABELS),
      chapterModeOptions: mapOpts(CHAPTER_MODE_VALUES, CHAPTER_MODE_LABELS),
      ratingStateOptions: mapOpts(RATING_STATE_VALUES, RATING_STATE_LABELS), matchModeOptions: mapOpts(MATCH_MODE_VALUES, MATCH_MODE_LABELS),
    }
  }, [rootFolders, groupBy, scopeSorts, _, i18n.locale])
  const filterValues = f
  const filterOptions: LibraryFilterOptions = {
    statuses: statusOptions.filter((s) => s !== 'all').map((s) => ({ value: s, label: renderLabel(seriesStatusVisual(s).label) })),
    types: typeOptions, contentRatings: contentRatingOptions, readingStatuses: readingStatusOptions,
    credits: creditOptions, publishers: publisherOptions, tags: tagOptions, genres: genreOptions,
    metaTags: metaTagOptions, sources: sourceOptions, fileSources: fileSourceOptions, rootFolders: rootFolderOptions,
    overrides: overrideOptions,
    qualityProfiles: [
      { value: 'all', label: t`Any` }, { value: DEFAULT_PROFILE_FILTER, label: t`Instance default` },
      ...(upgradeProfiles ?? []).map((p) => ({ value: String(p.id), label: p.name })),
    ],
    sourceStates: sourceStateOptions, chapterModes: chapterModeOptions, ratingStates: ratingStateOptions, matchModes: matchModeOptions,
  }
  const currentSpec = (): LibraryFilterSpec => ({
    query, status: f.status, types: f.types, tagIds: f.untaggedOnly ? [] : f.tags.map(Number), tagMatch: f.tagMatch, monitored: f.monitored, completeness: f.completeness, sort,
    sortDir: sortDirOverride, genres: f.genres, excludeTagIds: f.untaggedOnly ? [] : f.excludeTags.map(Number), excludeGenres: f.excludeGenres, untaggedOnly: f.untaggedOnly, genreMatch: f.genreMatch,
    metadataTags: f.metaTags, metadataTagMatch: f.metaTagMatch, readMin: f.readRange[0], readMax: f.readRange[1], chapterMin: f.chapterMin, chapterMax: f.chapterMax, chapterMode: f.chapterMode,
    contentRatings: f.contentRatings, readingStatuses: f.readingStatuses, sources: f.sources, sourceMatch: f.sourceMatch, sourceState: f.sourceState, fileSources: f.fileSources, fileSourceMatch: f.fileSourceMatch,
    qualityProfile: f.qualityProfile, ratingState: f.ratingState, ratingMin: f.ratingRange[0], ratingMax: f.ratingRange[1], communityRatingMin: f.communityRange[0],
    communityRatingMax: f.communityRange[1], yearMin: f.yearMin, yearMax: f.yearMax, credits: f.credits, publishers: f.publishers, rootFolderIds: f.rootFolders.map(Number),
    incognito: f.incognito, muted: f.muted, anime: f.anime, numberingClash: f.clash, overrides: f.overrides, addedWithinDays: f.addedWithin, groupBy,
  })
  const applySpec = (spec: LibraryFilterSpec, id: number | null) => {
    const m = { ...DEFAULT_SPEC, ...spec }
    const allowed: string[] = allowedContentRatings(me?.maxContentRating)
    setQuery(m.query ?? '')
    patchFilters({
      status: m.status, types: m.types ?? [], tags: (m.tagIds ?? []).map(String), tagMatch: m.tagMatch, genres: m.genres ?? [],
      excludeTags: (m.excludeTagIds ?? []).map(String), excludeGenres: m.excludeGenres ?? [], untaggedOnly: m.untaggedOnly ?? false, genreMatch: m.genreMatch,
      metaTags: m.metadataTags ?? [], metaTagMatch: m.metadataTagMatch, readRange: [m.readMin, m.readMax], chapterMin: m.chapterMin ?? null,
      chapterMax: m.chapterMax ?? null, chapterMode: m.chapterMode, contentRatings: (m.contentRatings ?? []).filter((r) => allowed.includes(r)),
      readingStatuses: m.readingStatuses ?? [], monitored: m.monitored, completeness: m.completeness, sources: m.sources ?? [], sourceMatch: m.sourceMatch,
      sourceState: m.sourceState, fileSources: m.fileSources ?? [], fileSourceMatch: m.fileSourceMatch, qualityProfile: m.qualityProfile ?? 'all',
      ratingState: m.ratingState ?? 'all', ratingRange: [m.ratingMin ?? 1, m.ratingMax ?? 10], communityRange: [m.communityRatingMin ?? 0, m.communityRatingMax ?? 10],
      yearMin: m.yearMin ?? null, yearMax: m.yearMax ?? null, credits: m.credits ?? [], publishers: m.publishers ?? [], rootFolders: (m.rootFolderIds ?? []).map(String),
      incognito: m.incognito ?? 'all', muted: m.muted ?? 'all', anime: m.anime ?? 'all', clash: m.numberingClash ?? 'all', overrides: m.overrides ?? [],
      addedWithin: m.addedWithinDays ?? null,
    })
    setGroupBy(m.groupBy ?? 'none'); setSort(m.sort)
    setSortDirOverride(m.sortDir === 'asc' || m.sortDir === 'desc' ? m.sortDir : '')
    setActiveFilterId(id)
  }
  const countTrue = (...flags: boolean[]) => flags.filter(Boolean).length
  const groupCounts: Record<FilterGroup, number> = {
    series: countTrue(f.status !== 'all', f.types.length > 0, f.contentRatings.length > 0, f.readingStatuses.length > 0, f.chapterMin != null || f.chapterMax != null, f.yearMin != null || f.yearMax != null, f.credits.length > 0, f.publishers.length > 0, f.anime !== 'all', f.clash !== 'all', f.addedWithin != null),
    tags: countTrue(!f.untaggedOnly && f.tags.length > 0, !f.untaggedOnly && f.excludeTags.length > 0, f.untaggedOnly, f.genres.length > 0, f.excludeGenres.length > 0, f.metaTags.length > 0),
    ratings: countTrue(f.ratingState !== 'all', f.communityRange[0] > 0 || f.communityRange[1] < 10, f.readRange[0] > 0 || f.readRange[1] < 100),
    monitoring: countTrue(f.monitored !== 'all', f.completeness !== 'all', f.qualityProfile !== 'all', f.sourceState !== 'all', f.sources.length > 0, f.fileSources.length > 0, f.rootFolders.length > 0, f.incognito !== 'all', f.muted !== 'all', f.overrides.length > 0),
  }
  const activeFilterCount = groupCounts.series + groupCounts.tags + groupCounts.ratings + groupCounts.monitoring
  const activeChips = useActiveFilterChips(filterValues, filterSetters, filterOptions)
  const specActive = query.trim() !== '' || activeFilterCount > 0
  const defaultFilter = (savedFilters ?? []).find((f) => f.isDefault)
  useEffect(() => {
    if (!freshView || defaultApplied.current || savedFilters == null) return
    defaultApplied.current = true
    if (defaultFilter && !specActive && activeFilterId === null) applySpec(defaultFilter.spec, defaultFilter.id)
  }, [freshView, savedFilters])
  useLayoutEffect(() => {
    if (urlHydrated || urlSpec === null) return
    applySpec({ ...DEFAULT_SPEC, ...urlSpec }, null)
    setUrlHydrated(true)
  }, [])
  const viewParams = (() => {
    const params = specToParams({ ...currentSpec(), query }, { ...DEFAULT_SPEC, sort: defaultSort })
    if (shownView !== 'grid') params.set(VIEW_PARAM, shownView)
    return params.toString()
  })()
  useEffect(() => {
    if (!urlHydrated || query !== debouncedQuery) return
    if (viewParams !== searchParams.toString()) setSearchParams(new URLSearchParams(viewParams), { replace: true })
  }, [viewParams, urlHydrated, query, debouncedQuery, setSearchParams])
  const moveSavedFilter = (f: SavedFilterDto, by: -1 | 1) => {
    const ids = (savedFilters ?? []).map((x) => x.id)
    const from = ids.indexOf(f.id)
    const to = from + by
    if (from === -1 || to < 0 || to >= ids.length) return;[ids[from], ids[to]] = [ids[to], ids[from]]
    reorderSavedFilters.mutate(ids)
  }
  const filtersActive = specActive || onDevice
  const visibleRef = useRef(visible)
  const displayOrder = useMemo(() => (groups ?? []).filter((g) => !collapsedGroups.isCollapsed(g.key)).flatMap((g) => g.items), [groups, collapsedGroups.isCollapsed])
  useEffect(() => { visibleRef.current = groups == null ? visible : displayOrder }, [visible, groups, displayOrder])
  const selectAnchor = useRef<number | null>(null)
  const toggle = useCallback((id: number, shiftKey = false) => {
    const ids = visibleRef.current.map((s) => s.id)
    const from = selectAnchor.current === null ? -1 : ids.indexOf(selectAnchor.current)
    const to = ids.indexOf(id)
    if (shiftKey && from !== -1 && to !== -1) {
      window.getSelection()?.removeAllRanges()
      const [lo, hi] = from <= to ? [from, to] : [to, from]
      setSelected((s) => new Set([...s, ...ids.slice(lo, hi + 1)]))
      return
    }
    selectAnchor.current = id
    setSelected((s) => { const next = new Set(s); if (next.has(id)) next.delete(id); else next.add(id); return next })
  }, [])
  const selectBtnRef = useRef<HTMLButtonElement>(null)
  const restoreSelectFocusRef = useRef(false)
  const exitSelectMode = useCallback((restoreFocus = false) => {
    selectAnchor.current = null
    if (restoreFocus) restoreSelectFocusRef.current = true
    setSelectMode(false)
    setSelected(new Set())
  }, [])
  useEffect(() => {
    if (selectMode || !restoreSelectFocusRef.current) return
    restoreSelectFocusRef.current = false
    const active = document.activeElement
    if (!active || active === document.body) selectBtnRef.current?.focus({ preventScroll: true })
  }, [selectMode])
  const anyOverlayOpen = filtersOpen || modal != null || renameTarget != null || settingModal != null || restoreAsk != null || removeFilesAsk != null || deleteOne != null
  useEffect(() => {
    if (!selectMode || anyOverlayOpen || busy !== null) return
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented) return
      const target = e.target as HTMLElement | null
      if (target && (target.matches('input, textarea, select, [contenteditable="true"]') || target.closest('[role="dialog"], [role="menu"], [role="listbox"], .mantine-Popover-dropdown'))) return
      if (document.querySelector('[role="dialog"], [role="menu"], [role="listbox"], .mantine-Popover-dropdown')) return
      exitSelectMode(Boolean(target?.closest('.library-selection-bar')))
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [selectMode, anyOverlayOpen, busy, exitSelectMode])
  const removeSavedFilter = (f: SavedFilterDto) => {
    deleteSavedFilter.mutate(f.id, {
      onSuccess: () => {
        const { name } = f
        const toastId = notifications.show({
          autoClose: 8000,
          withAction: true,
          message: (
            <Group gap="xs" wrap="nowrap" justify="space-between">
              <Text size="sm"><Trans>Deleted saved filter {name}.</Trans></Text>
              <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={() => {
                notifications.hide(toastId)
                restoreSavedFilter.mutate(f, { onError: (err) => errToast(now`Failed to restore filter: ${errorText(err)}`), })
              }}>
                <Trans>Undo</Trans>
              </Button>
            </Group>
          ),
        })
      },
    })
    if (activeFilterId === f.id) setActiveFilterId(null)
  }
  const runBulk = async (action: string, fn: ((id: number) => Promise<unknown>) | SeriesBulkRequest) => {
    const ids = [...selected]
    const total = ids.length
    const name = BULK_ACTION_LABELS[action] ? _(BULK_ACTION_LABELS[action]) : action
    setBusy(action)
    const stop = new AbortController()
    let ok = 0, failed = 0, done = 0
    let firstFailure: string | null = null
    const progress = () => (
      <Group gap="xs" wrap="nowrap" justify="space-between">
        <Text size="sm">{`${name}: ${done}/${total}`}</Text>
        <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} disabled={stop.signal.aborted} onClick={() => { stop.abort(); update() }}>
          {stop.signal.aborted ? <Trans>Stopping</Trans> : <Trans>Stop</Trans>}
        </Button>
      </Group>
    )
    const update = () => notifications.update({ id: 'bulk-action', loading: true, message: progress(), autoClose: false, withCloseButton: false })
    notifications.show({ id: 'bulk-action', loading: true, message: progress(), autoClose: false, withCloseButton: false })
    if (typeof fn === 'function') {
      for (const id of ids) {
        if (stop.signal.aborted) break
        try { await fn(id); ok++ } catch (err) { failed++; firstFailure ??= errorText(err) }
        done = ok + failed
        update()
      }
    } else {
      try {
        await runSeriesBulk(fn, ids, (count, result) => {
          ok = result.succeeded
          failed = count - result.succeeded
          firstFailure = result.firstError ?? (result.skipped > 0 ? now`Series not found` : null)
          done = count
          update()
        }, stop.signal)
      } catch (err) { failed = total - ok; firstFailure ??= errorText(err) }
    }
    const stoppedEarly = stop.signal.aborted && ok + failed < total
    const firstError = firstFailure ?? ''
    notifications.update({
      id: 'bulk-action',
      loading: false,
      color: failed ? 'var(--warn)' : 'var(--ok)',
      message: failed
        ? stoppedEarly ? now`${name}: stopped, ${ok}/${total} succeeded, first error: ${firstError}` : now`${name}: ${ok}/${total} succeeded, first error: ${firstError}`
        : stoppedEarly ? now`${name}: stopped after ${ok}/${total}` : now`${name}: ${ok}/${total} succeeded`,
      autoClose: 8000,
      withCloseButton: true,
    })
    setBusy(null)
    invalidateAll(queryClient, [['series'], ['chapters']])
  }
  const invalidateArchiveSide = () => invalidateAll(queryClient, [['recycle-bin'], ['series-files'], ...affectedKeys.map((k) => [k])])
  const seriesById = (id: number) => allSeries?.find((s) => s.id === id)
  const { mutate: restoreMutate } = restoreSeries
  const restoreOne = useCallback(
    (id: number, redownloadRemoved: boolean) =>
      restoreMutate({ id, redownloadRemoved }, { onSuccess: (result) => { setRestoreAsk(null); showRestoreResult(result, redownloadRemoved) } }),
    [restoreMutate],
  )
  const runRestoreBulk = (redownload: boolean) => {
    setRestoreAsk(null)
    let queued = 0
    let queueError: string | null = null
    void runBulk('Restore', async (id) => {
      const result = await apiPost<RestoreSeriesResponse>(`/series/${id}/restore`, { redownloadRemoved: redownload && needsRedownloadChoice(seriesById(id)) })
      queued += result.queued
      queueError ??= result.queueError
    }).then(() => {
      if (redownload || queueError) showBulkRestoreQueued(queued, queueError)
      invalidateArchiveSide()
      exitSelectMode()
    })
  }
  const restoreSelected = () => {
    const removed = [...selected].map(seriesById).reduce((n, s) => (s && needsRedownloadChoice(s) ? n + s.removedChapterCount : n), 0)
    if (removed > 0) setRestoreAsk({ series: null, removed })
    else runRestoreBulk(false)
  }
  const { onRate } = useStableActions({
    onRate: (seriesId: number, value: number | null) => {
      const target = seriesById(seriesId)
      if (!target) return
      rateSeries.rate(target, value, (soFar) => {
        const rating = value === null ? null : formatRating(value)
        okToast(rating === null ? now`Rating cleared` : soFar ? now`Rated ${rating}/10 so far` : now`Rated ${rating}/10`)
      })
    },
  })
  const onCardAction = useCallback((action: ArchivedCardAction, s: SeriesDto) => {
    if (action === 'restore') {
      if (needsRedownloadChoice(s)) setRestoreAsk({ series: s, removed: s.removedChapterCount })
      else restoreOne(s.id, false)
    } else if (action === 'removeFiles') { setRemoveFilesAsk({ series: s, binRefused: false }) } else { setDeleteOneFiles(false); setDeleteOne({ series: s, binRefused: false }) }
  }, [restoreOne])
  const removeFilesOne = (s: SeriesDto, permanent: boolean) =>
    removeArchivedFiles.mutate({ id: s.id, permanent }, {
      onSuccess: () => { setRemoveFilesAsk(null); okToast(now`Files removed`) },
      onError: (err) => { if (offersPermanentDelete(err)) setRemoveFilesAsk({ series: s, binRefused: true }) },
    })
  const removeFilesSelected = () => {
    setRemoveFilesAsk(null)
    void runBulk('Remove files', (id) => (seriesById(id)?.chapterFileCount ?? 0) > 0 ? apiPost(`/series/${id}/archive/removefiles`, { permanent: false }) : Promise.resolve()).then(invalidateArchiveSide)
  }
  const deleteOneNow = (permanent: boolean) => {
    if (!deleteOne) return
    const target = deleteOne.series
    deleteSeries.mutate({ id: target.id, deleteFiles: deleteOneFiles, permanent }, {
      onSuccess: () => { setDeleteOne(null); okToast(now`Series removed`) },
      onError: (err) => { if (offersPermanentDelete(err)) setDeleteOne({ series: target, binRefused: true }) },
    })
  }
  const undoArchive = async (ids: number[]) => {
    try { for (const id of ids) await apiPost(`/series/${id}/restore`, { redownloadRemoved: false }) } catch (err) { errToast(errorText(err)) }
    invalidateAll(queryClient, [['series'], ['chapters']])
    invalidateArchiveSide()
  }
  const archiveSelected = (permanent = false) => {
    const ids = permanent ? archiveBinRefused : [...selected]
    const removeFiles = archiveRemoveFiles && canDelete
    bulkArchive.mutate({ seriesIds: ids, removeFiles, permanent }, {
      onSuccess: ({ results }) => {
        const archived = results.filter((r) => r.ok).map((r) => r.seriesId)
        const binRefused = results.filter((r) => !r.ok && r.permanentDeleteAvailable).map((r) => r.seriesId)
        const refused = results.filter((r) => !r.ok && !r.permanentDeleteAvailable)
        setArchiveBinRefused(binRefused)
        if (binRefused.length === 0) { closeModal(); exitSelectMode() } else setSelected(new Set(binRefused))
        const name = _(BULK_ACTION_LABELS.Archive)
        const ok = archived.length
        const total = ids.length
        const firstError = refused[0]?.error ?? refused[0]?.code ?? ''
        if (refused.length > 0) { notifications.show({ color: 'var(--warn)', autoClose: 8000, message: now`${name}: ${ok}/${total} succeeded, first error: ${firstError}` }) } else if (ok > 0) {
          const toastId = notifications.show({
            color: 'var(--ok)',
            autoClose: removeFiles ? 4000 : 8000,
            withAction: !removeFiles,
            message: (
              <Group gap="xs" wrap="nowrap" justify="space-between">
                <Text size="sm"><Plural value={ok} one="Archived # series" other="Archived # series" /></Text>
                {!removeFiles && (
                  <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={() => { notifications.hide(toastId); void undoArchive(archived) }}>
                    <Trans>Undo</Trans>
                  </Button>
                )}
              </Group>
            ),
          })
        }
      },
    })
  }
  const openSetting = (setting: BulkSetting) => { setSettingValue(BULK_SETTING_FIRST[setting]); setSettingModal(setting) }
  const runReadState = (state: 'read' | 'unread') => {
    closeModal()
    void runBulk(state === 'read' ? 'Mark read' : 'Mark unread', (id) => apiPost(`/reader/series/${id}/state`, { state }))
      .then(() => invalidateAll(queryClient, [['reader-progress'], ['reader-continue'], ['home'], ['progress']]))
  }
  const settingOptions: Record<BulkSetting, { value: string; label: ReactNode; hint?: ReactNode }[]> = {
    Incognito: incognitoOptions.map((o) => ({ value: o.value, label: o.label, hint: INCOGNITO_HELP[o.value] && _(INCOGNITO_HELP[o.value]) })),
    'Read file cleanup': [
      { value: 'Default', label: <Trans>Use the Downloads setting</Trans> },
      { value: 'On', label: <Trans>On</Trans>, hint: <Trans>Each chapter's file is deleted for good some days after everyone has read it.</Trans> },
      { value: 'Off', label: <Trans>Off</Trans>, hint: <Trans>Read files stay on disk.</Trans> },
    ],
    'Page conversion': [
      { value: 'Default', label: <Trans>Follow the rules</Trans>, hint: <Trans>The page conversion rules in Settings decide.</Trans> },
      { value: 'Never', label: <Trans>Never</Trans>, hint: <Trans>Pages stay as they were downloaded.</Trans> },
      ...PAGE_CONVERSION_STOPS.map((stop) => ({ value: stop.charAt(0).toUpperCase() + stop.slice(1), label: _(STOP_LABELS[stop]), hint: _(STOP_HINTS[stop]) })),
    ],
  }
  const settingTitles: Record<BulkSetting, string> = {
    Incognito: plural(selected.size, { one: 'Set incognito for # series', other: 'Set incognito for # series' }),
    'Read file cleanup': plural(selected.size, { one: 'Clean up read files for # series', other: 'Clean up read files for # series' }),
    'Page conversion': plural(selected.size, { one: 'Set page conversion for # series', other: 'Set page conversion for # series' }),
  }
  type BulkAction = { key: string; label: ReactNode; icon: ReactNode; run: () => void }
  const rawBulkActions: (BulkAction | false | undefined)[] = archivedScope
    ? [
        canArchive && { key: 'Restore', label: <Trans context="series">Restore</Trans>, icon: <IconArchiveOff />, run: restoreSelected },
        canDelete && { key: 'Remove files', label: <Trans>Remove files</Trans>, icon: <IconFileOff />, run: () => setRemoveFilesAsk({ series: null, binRefused: false }) },
      ]
    : [
        can('DownloadChapters') && { key: 'Search missing', label: <Trans>Search missing</Trans>, icon: <IconSearch />, run: () => runBulk('Search missing', { path: '/series/searchmissing/bulk' }) },
        can('EditMetadata') && { key: 'Monitoring', label: <Trans>Monitoring</Trans>, icon: <IconEye />, run: () => setModal('monitor') },
        can('ManageTags') && { key: 'Tags', label: <Trans>Tags</Trans>, icon: <IconTag />, run: () => { setTagsToAdd([]); setTagsToRemove([]); setModal('tag') } },
        can('EditMetadata') && { key: 'Refresh', label: <Trans>Refresh</Trans>, icon: <IconRefresh />, run: () => runBulk('Refresh', { path: '/series/refresh/bulk' }) },
        can('EditMetadata') && { key: 'Metadata', label: <Trans>Metadata</Trans>, icon: <IconPhoto />, run: () => runBulk('Metadata', { path: '/series/refreshmetadata/bulk' }) },
        can('EditMetadata') && { key: 'Rescan', label: <Trans>Rescan files</Trans>, icon: <IconScan />, run: () => runBulk('Rescan', { path: '/series/rescan/bulk' }) },
        can('ManageSources') && { key: 'Auto-match', label: <Trans>Auto-match</Trans>, icon: <IconWand />, run: () => setModal('autoMatch') },
        can('EditMetadata') && { key: 'Quality profile', label: <Trans>Quality profile</Trans>, icon: <IconRanking />, run: () => { setBulkProfile(DEFAULT_PROFILE_FILTER); setModal('profile') } },
        { key: 'Reading status', label: <Trans>Reading status</Trans>, icon: <IconBookmark />, run: () => setModal('readingStatus') },
        { key: 'Notifications', label: <Trans>Notifications</Trans>, icon: <IconBell />, run: () => setModal('notify') },
        { key: 'Read state', label: <Trans>Mark read or unread</Trans>, icon: <IconBook />, run: () => setModal('readState') },
        can('EditMetadata') && { key: 'Incognito', label: <Trans>Incognito</Trans>, icon: <IconEyeOff />, run: () => openSetting('Incognito') },
        can('EditMetadata') && { key: 'ComicInfo', label: 'ComicInfo', icon: <IconFileText />, run: () => { setReplaceComicInfoTitles(false); setModal('comicInfo') } },
        can('EditMetadata') && { key: 'Move', label: <Trans>Move</Trans>, icon: <IconFolderSymlink />, run: () => { setMoveTarget(null); setMoveFiles(true); setModal('move') } },
        can('EditMetadata') && { key: 'Rename', label: <Trans>Rename files</Trans>, icon: <IconPencil />, run: () => setModal('rename') },
        canDelete && { key: 'Read file cleanup', label: <Trans>Clean up read files</Trans>, icon: <IconTrashX />, run: () => openSetting('Read file cleanup') },
        can('Admin') && { key: 'Page conversion', label: <Trans>Page conversion</Trans>, icon: <IconPhotoCog />, run: () => openSetting('Page conversion') },
      ]
  const bulkActions = rawBulkActions.filter((a): a is BulkAction => Boolean(a))
  const removeKey = archivedScope ? 'Delete' : 'Remove'
  const bulkArchiveOffered = !archivedScope && canArchive
  const openArchive = () => { setArchiveRemoveFiles(false); setArchiveBinRefused([]); setModal('archive') }
  const primaryActions = bulkActions.slice(0, 4)
  const moreActions = bulkActions.slice(4)
  const bulkDisabled = (key: string) => selected.size === 0 || (busy !== null && busy !== key)
  const selectable = groups == null ? visible : displayOrder
  useEffect(() => { const shownIds = new Set(selectable.map((s) => s.id)); setSelected((prev) => pruneSelection(prev, shownIds)) }, [selectable])
  const allSelected = selectable.length > 0 && selectable.every((s) => selected.has(s.id))
  const selectedCount = selected.size
  const windowOn = visible.length >= WINDOW_MIN_ITEMS
  const visibleCount = formatNumber(visible.length)
  const totalCount = formatNumber(series?.length ?? 0)
  const totalSeries = series?.length ?? 0
  const shownCount = visible.length
  const loadErrorMessage = error ? (error instanceof Error ? error.message : String(error)) : null
  const showChrome = isLoading || error != null || (series != null && series.length > 0)
  const indexRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const panel = indexRef.current
    const strip = panel?.querySelector<HTMLElement>('.library-index-metrics')
    if (!panel || !strip || typeof ResizeObserver === 'undefined') return
    let last = -1
    const observer = new ResizeObserver(([entry]) => {
      if (!entry) return
      const h = Math.round(entry.borderBoxSize?.[0]?.blockSize ?? entry.contentRect.height)
      if (h !== last) { last = h; panel.style.setProperty('--library-strip-h', `${h}px`) }
    })
    observer.observe(strip)
    return () => observer.disconnect()
  }, [showChrome])
  useEffect(() => {
    const panel = indexRef.current
    if (!panel) return
    let frame = 0
    const check = () => {
      frame = 0
      const stuck = panel.getBoundingClientRect().top <= (parseFloat(getComputedStyle(panel).top) || 0) + 0.5
      if (stuck && !Object.prototype.hasOwnProperty.call(panel.dataset, 'stuck')) panel.dataset.stuck = ''
      else if (!stuck && Object.prototype.hasOwnProperty.call(panel.dataset, 'stuck')) delete panel.dataset.stuck
    }
    const schedule = () => { if (!frame) frame = requestAnimationFrame(check) }
    const cancelInitial = afterPaint(check)
    const stop = onPageScroll(schedule)
    window.addEventListener('resize', schedule)
    return () => { cancelInitial(); cancelAnimationFrame(frame); stop(); window.removeEventListener('resize', schedule) }
  }, [showChrome])
  useLayoutEffect(() => {
    const anchor = viewAnchorRef.current
    if (!anchor) return
    const container = contentRef.current
    if (!container) { viewAnchorRef.current = null; return }
    let cancelled = false, estimates = 0, raf = 0, renderedAttempts = 0
    const startedAt = performance.now()
    const scrollKeys = new Set(['PageDown', 'PageUp', 'ArrowDown', 'ArrowUp', 'Home', 'End', ' '])
    const stop = () => {
      cancelled = true
      cancelAnimationFrame(raf)
      window.removeEventListener('wheel', stop)
      window.removeEventListener('touchstart', stop)
      window.removeEventListener('pointerdown', stop)
      window.removeEventListener('keydown', onScrollKey)
    }
    const onScrollKey = (e: KeyboardEvent) => { if (scrollKeys.has(e.key)) stop() }
    window.addEventListener('wheel', stop, { passive: true })
    window.addEventListener('touchstart', stop, { passive: true })
    window.addEventListener('pointerdown', stop, { passive: true })
    window.addEventListener('keydown', onScrollKey)
    const tryRestore = () => {
      if (cancelled || viewAnchorRef.current !== anchor) return
      const anchorLine = Math.max(0, indexRef.current?.getBoundingClientRect().bottom ?? 0) + 8
      const target = container.querySelector<HTMLElement>(`[data-series-id="${anchor.seriesId}"]`)
      if (target) {
        const delta = target.getBoundingClientRect().top - (anchorLine + anchor.offset)
        if (Math.abs(delta) > 1) scrollPageTo(Math.max(0, pageScrollTop() + delta))
        viewAnchorRef.current = null
        stop()
        return
      }
      const firstEl = container.querySelector<HTMLElement>('[data-series-id]')
      if (windowOn && estimates < 2 && firstEl) {
        const itemBox = firstEl.closest<HTMLElement>('.library-card, .archived-card') ?? firstEl
        const parent = itemBox.parentElement
        if (parent) {
          const style = getComputedStyle(parent)
          const perRow = style.display === 'grid' ? Math.max(1, style.gridTemplateColumns.split(' ').filter(Boolean).length) : 1
          const stride = itemBox.offsetHeight + (parseFloat(style.rowGap) || 0)
          if (stride > 0) {
            let estimatedTop: number | null = null
            if (groups == null) {
              const idx = visibleRef.current.findIndex((s) => s.id === anchor.seriesId)
              if (idx >= 0) estimatedTop = container.getBoundingClientRect().top + pageScrollTop() + Math.floor(idx / perRow) * stride - (anchorLine + anchor.offset)
            } else {
              const groupEls = container.querySelectorAll<HTMLElement>('.library-group')
              groups.forEach((g, gi) => {
                if (estimatedTop != null) return
                const idx = g.items.findIndex((s) => s.id === anchor.seriesId)
                const headerEl = idx >= 0 ? groupEls[gi] : undefined
                if (headerEl) estimatedTop = headerEl.getBoundingClientRect().bottom + pageScrollTop() + Math.floor(idx / perRow) * stride - (anchorLine + anchor.offset)
              })
            }
            if (estimatedTop != null) { estimates++; scrollPageTo(Math.max(0, estimatedTop)) }
          }
        }
      }
      if (firstEl) renderedAttempts++
      if (renderedAttempts < 45 && performance.now() - startedAt < 5000) raf = requestAnimationFrame(tryRestore)
      else { viewAnchorRef.current = null; stop() }
    }
    tryRestore()
    return stop
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shownView])
  const reverseSort = () => { const next: SortDir = sortDir === 'asc' ? 'desc' : 'asc'; setSortDirOverride(next === SORT_DEFAULT_DIR[sort] ? '' : next) }
  const sortByColumn = (value: string) => {
    if (value === sort) return reverseSort()
    setSort(value)
    setSortDirOverride('')
  }
  const tagsById = useMemo(() => new Map((tags ?? []).map((tag) => [tag.id, tag])), [tags])
  const profileNames = useMemo(() => new Map((upgradeProfiles ?? []).map((p) => [p.id, p.name])), [upgradeProfiles])
  const archiveCount = archiveBinRefused.length || selectedCount
  const seriesTitle = deleteOne?.series.displayTitle ?? ''
  const removeFilesTitle = removeFilesAsk?.series?.displayTitle ?? ''
  const { archivedFilesRemoved, archivedFilesKept } = useMemo(() => {
    if (!archivedScope || !series) return { archivedFilesRemoved: 0, archivedFilesKept: 0 }
    let removed = 0, kept = 0
    for (const s of series) { if (needsRedownloadChoice(s)) removed++; if (s.chapterFileCount > 0) kept++ }
    return { archivedFilesRemoved: removed, archivedFilesKept: kept }
  }, [archivedScope, series])
  const archivedFigures = [
    { label: t({ message: 'Archived', context: 'series' }), value: series?.length ?? 0 },
    { label: t`Files kept`, value: archivedFilesKept, tone: 'ok' as const }, { label: t`Files removed`, value: archivedFilesRemoved },
  ]
  const showScopeSwitch = (archivedScope || archivedCount > 0) && !selectMode
  const scopeSwitch = (phone: boolean) => (
    <div
      role="radiogroup" aria-label={t`Library view`} data-phone={phone || undefined}
      className={`library-scope-switch ${phone ? 'mantine-hidden-from-sm' : 'mantine-visible-from-sm'}`} onKeyDown={onRovingKeyDown}
    >
      <button type="button" role="radio" aria-checked={scope === 'library'} tabIndex={scope === 'library' ? 0 : -1} className="library-scope-option" data-active={scope === 'library' || undefined} onClick={() => navigate('/library')}>
        {t`Library`}
      </button>
      <button type="button" role="radio" aria-checked={scope === 'archived'} tabIndex={scope === 'archived' ? 0 : -1} className="library-scope-option" data-active={scope === 'archived' || undefined} onClick={() => navigate('/library/archived')}>
        <Plural value={archivedCount} one="Archived (#)" other="Archived (#)" context="series" />
      </button>
    </div>
  )
  const renderItems = (items: SeriesDto[], innerRef: (el: HTMLDivElement | null) => void, last: boolean) => {
    if (shownView === 'table') {
      return (
        <LazyLibraryTableBody innerRef={innerRef}>
          {items.map((s) => (
            <LazyLibraryTableRow
              key={s.id} series={s} columns={tableColumns} selectMode={selectMode} selected={selected.has(s.id)} readTracking={readTracking}
              onToggle={toggle} offline={offlineOf(s.id)} tagsById={tagsById} profileNames={profileNames} sourceLabel={sourceLabel}
            />
          ))}
        </LazyLibraryTableBody>
      )
    }
    if (shownView === 'list') {
      return archivedScope ? (
        <ArchivedList ref={innerRef} series={items} selectMode={selectMode} selectedIds={selected} readTracking={readTracking} onToggle={toggle} canRestore={canArchive} canRemoveFiles={canDelete} canDelete={canDelete} onRate={onRate} onAction={onCardAction} />
      ) : (
        <Stack ref={innerRef} gap="xs">
          {items.map((s) => (
            <SeriesRow key={s.id} series={s} selectMode={selectMode} selected={selected.has(s.id)} readTracking={readTracking} density={density} onToggle={toggle} offline={offlineOf(s.id)} />
          ))}
        </Stack>
      )
    }
    return (
      <SimpleGrid ref={innerRef} cols={POSTER_COLS_BY_DENSITY[density]} spacing="md">
        {items.map((s, idx) =>
          archivedScope ? (
            <ArchivedSeriesCard key={s.id} series={s} selectMode={selectMode} selected={selected.has(s.id)} readTracking={readTracking} onToggle={toggle} offline={offlineOf(s.id)} canRestore={canArchive} canRemoveFiles={canDelete} canDelete={canDelete} onRate={onRate} onAction={onCardAction} />
          ) : (
            <CoverCard key={s.id} series={s} selectMode={selectMode} selected={selected.has(s.id)} readTracking={readTracking} onToggle={toggle} offline={offlineOf(s.id)} menu eager={idx < 8} />
          ),
        )}
        {last && !archivedScope && !selectMode && (series?.length ?? 0) < 12 && (
          <Link to="/add" className="library-add-cell" aria-label={can('AddSeries') ? t`Add a series` : t`Request series`}><IconPlus size={24} aria-hidden /></Link>
        )}
      </SimpleGrid>
    )
  }
  const itemsBody =
    groups == null ? (<WindowedItems items={visible} enabled={windowOn}>{(slice, innerRef) => renderItems(slice, innerRef, true)}</WindowedItems>) : (
      <div className="library-groups" data-view={shownView}>
        {groups.map((group, i) => {
          const folded = collapsedGroups.isCollapsed(group.key)
          return (
            <Fragment key={group.key}>
              <LibraryGroupHeader group={group} collapsed={folded} onToggle={() => collapsedGroups.toggle(group.key)} asRow={shownView === 'table'} />
              {!folded && (<WindowedItems items={group.items} enabled={windowOn}>{(slice, innerRef) => renderItems(slice, innerRef, i === groups.length - 1)}</WindowedItems>)}
            </Fragment>
          )
        })}
      </div>
    )
  return (
    <SurfaceFrame width="full" pageStyle="editorial">
      <PageHeader
        className="library-page-header" title={t`Library`}
        actions={
          showChrome && !selectMode ? (
            <>
              {showScopeSwitch && scopeSwitch(false)}
              <Button ref={selectBtnRef} variant="default" className="library-select-button" aria-label={t`Select`} leftSection={<IconListCheck />} onClick={() => setSelectMode(true)}>
                <Trans>Select</Trans>
              </Button>
              {!archivedScope && (
                <Button component={Link} to="/add" className="library-add-button" aria-label={can('AddSeries') ? t`Add series` : t`Request series`} leftSection={<IconPlus />}>
                  {can('AddSeries') ? <Trans>Add series</Trans> : <Trans>Request series</Trans>}
                </Button>
              )}
            </>
          ) : showScopeSwitch ? scopeSwitch(false) : undefined
        }
      />
      {showScopeSwitch && scopeSwitch(true)}
      {showChrome && (
        <Panel ref={indexRef} p={0} className="library-index layer-sunken">
          <FigureStrip
            flush loading={isLoading} className="library-index-metrics"
            figures={archivedScope ? archivedFigures : [
              { label: t`Series`, value: stats.total }, { label: t`Monitored`, value: stats.monitored, tip: t`Series Maki keeps checking for new chapters.` },
              { label: t`On disk`, value: stats.downloaded, tone: 'ok' },
              { label: t`Missing`, value: stats.missing, tone: 'warn', tip: t`Chapters you want that aren't on disk yet.` },
              ...(stats.inQueue > 0 ? [{ label: t`In queue`, value: stats.inQueue, tone: 'info' as const }] : []),
            ]}
          />
          {selectMode ? (
            <Group className="library-selection-bar" justify="space-between" wrap="wrap" gap="xs">
              <Group gap="xs" wrap="nowrap">
                <ActionIcon hiddenFrom="sm" variant="default" disabled={busy !== null} onClick={() => exitSelectMode(true)} aria-label={t`Done`}><IconX /></ActionIcon>
                <Muted className="tnum" style={{ whiteSpace: 'nowrap' }}><Plural value={selectedCount} one="# selected" other="# selected" /></Muted>
                <Button size="xs" variant="subtle" onClick={() => { selectAnchor.current = null; setSelected(allSelected ? new Set() : new Set(selectable.map((s) => s.id))) }}>
                  {allSelected ? <Trans>Clear all</Trans> : filtersActive ? <Trans>Select filtered</Trans> : <Trans>Select all</Trans>}
                </Button>
                <Hint className="tnum" style={{ whiteSpace: 'nowrap' }}>
                  {filtersActive
                    ? plural(totalCount, { one: `${visibleCount} of # series match`, other: `${visibleCount} of # series match` })
                    : <Plural value={totalSeries} one="# series" other="# series" />}
                </Hint>
              </Group>
              <Group className="library-selection-actions" gap={6} wrap="wrap">
                {primaryActions.map((a) => (
                  <Button key={a.key} visibleFrom="sm" size="xs" variant="light" leftSection={a.icon} disabled={bulkDisabled(a.key)} loading={busy === a.key} onClick={a.run}>
                    {a.label}
                  </Button>
                ))}
                <Menu position="bottom-end" withinPortal>
                  <Menu.Target>
                    <XsBtn rightSection={<IconChevronDown />}
                      disabled={selected.size === 0 || (busy !== null && !moreActions.some((a) => a.key === busy))}
                      loading={moreActions.some((a) => a.key === busy)} className={moreActions.length === 0 ? 'library-bulk-more-phone' : undefined}
                    >
                      <Text span inherit visibleFrom="sm"><Trans>More</Trans></Text>
                      <Text span inherit hiddenFrom="sm"><Trans>Actions</Trans></Text>
                    </XsBtn>
                  </Menu.Target>
                  <Menu.Dropdown>
                    {primaryActions.map((a) => <Menu.Item key={a.key} hiddenFrom="sm" leftSection={a.icon} onClick={a.run}>{a.label}</Menu.Item>)}
                    {primaryActions.length > 0 && moreActions.length > 0 && <Menu.Divider hiddenFrom="sm" />}
                    {moreActions.map((a) => <Menu.Item key={a.key} leftSection={a.icon} onClick={a.run}>{a.label}</Menu.Item>)}
                    {bulkArchiveOffered && (
                      <>
                        <Menu.Divider hiddenFrom="sm" />
                        <Menu.Item hiddenFrom="sm" leftSection={<IconArchive />} onClick={openArchive}><Trans context="series">Archive</Trans></Menu.Item>
                      </>
                    )}
                  </Menu.Dropdown>
                </Menu>
                {(canDelete || bulkArchiveOffered) && <Divider orientation="vertical" className="library-bulk-divider" />}
                {bulkArchiveOffered && (
                  <Button visibleFrom="sm" size="xs" variant="light" leftSection={<IconArchive />} disabled={bulkDisabled('Archive')} loading={bulkArchive.isPending} onClick={openArchive}>
                    <Trans context="series">Archive</Trans>
                  </Button>
                )}
                {canDelete && (
                  <Button size="xs" variant="light" color="var(--danger)" leftSection={<IconTrash />} disabled={bulkDisabled(removeKey)} loading={busy === removeKey} onClick={() => { setDeleteFiles(false); setModal('delete') }}>
                    {archivedScope ? <Trans>Delete</Trans> : <Trans>Remove</Trans>}
                  </Button>
                )}
                <XsBtn visibleFrom="sm" leftSection={<IconX />} disabled={busy !== null} onClick={() => exitSelectMode(true)}>
                  <Trans>Done</Trans>
                </XsBtn>
              </Group>
            </Group>
          ) : (
            <Stack className="library-toolbar" gap="sm">
              <Group className="library-toolbar-row" gap="sm" wrap="wrap">
                <SearchInput aria-label={t`Filter library…`} className="library-search" placeholder={t`Filter library…`} value={query} onClear={() => setQuery('')} onChange={onVal(setQuery)} />
                <UnstyledButton visibleFrom="sm" className="filter-bar-button" data-active={activeFilterCount > 0 || undefined} onClick={() => setFiltersOpen(true)}>
                  <IconFilter aria-hidden className="filter-bar-button-icon" />
                  <Trans>Filters</Trans>
                </UnstyledButton>
                <CountIndicator hiddenFrom="sm" count={activeFilterCount}>
                  <ActionIcon size={36} variant={activeFilterCount > 0 ? 'light' : 'default'} onClick={() => setFiltersOpen(true)} aria-label={activeFilterCount > 0 ? plural(activeFilterCount, { one: 'Filters, # active', other: 'Filters, # active' }) : t`Filters`}>
                    <IconFilter />
                  </ActionIcon>
                </CountIndicator>
                <SortControl className="library-sort-control" value={sort} options={sortOptions} direction={sortDir} onChange={(v) => { setSort(v); setSortDirOverride('') }} onReverse={reverseSort} />
                <FilterMenuButton className="library-group-by" icon={IconListTree} label={t`Group by`} anyLabel={_(GROUP_BY_LABELS.none)} value={groupBy === 'none' ? null : groupBy} options={groupByOptions.filter((o) => o.value !== 'none')} onChange={(v) => setGroupBy(v ?? 'none')} />
                {filtersActive && !isLoading && (<Muted className="tnum library-toolbar-count">{t`${visibleCount} of ${totalCount}`}</Muted>)}
                <Group className="library-view-controls" gap="sm" wrap="nowrap">
                  <Box visibleFrom="sm"><ViewModeToggle value={shownView} withTable={!archivedScope} onChange={chooseView} /></Box>
                  {shownView === 'table' && (
                    <Tooltip label={t`Columns`}>
                      <ActionIcon visibleFrom="sm" variant="default" size="input-sm" aria-label={t`Columns`} onClick={() => setModal('columns')}><IconColumns /></ActionIcon>
                    </Tooltip>
                  )}
                  {!archivedScope && <LuckyButton candidates={luckyPool} onPick={(id) => navigate(`/series/${id}`, { state: { lucky: true } })} />}
                  <Menu position="bottom-end" withinPortal>
                    <Menu.Target><ToolbarMenuButton /></Menu.Target>
                    <Menu.Dropdown>
                      <Menu.Item leftSection={<IconSettings />} onClick={() => setModal('tagManager')}><Trans>Manage tags</Trans></Menu.Item>
                      <Box hiddenFrom="sm">
                        <Menu.Divider />
                        <Menu.Label>{t`View`}</Menu.Label>
                        {VIEW_MODES.filter((mode) => mode !== 'table' || !archivedScope).map((mode) => (
                          <Menu.Item key={mode} onClick={() => chooseView(mode)} rightSection={shownView === mode ? <IconCheck /> : undefined}>
                            {mode === 'grid' ? t`Grid view` : mode === 'list' ? t`List view` : t`Table view`}
                          </Menu.Item>
                        ))}
                        {shownView === 'table' && <Menu.Item leftSection={<IconTable />} onClick={() => setModal('columns')}>{t`Columns`}</Menu.Item>}
                        <Menu.Divider />
                        <Menu.Label>{t`Sort by`}</Menu.Label>
                        {sortOptions.map((o) => (
                          <Menu.Item key={o.value} onClick={() => { setSort(o.value); setSortDirOverride('') }} rightSection={sort === o.value ? <IconCheck /> : undefined}>{o.label}</Menu.Item>
                        ))}
                        <Menu.Item onClick={reverseSort} rightSection={<Hint>{sortDir === 'asc' ? t`Ascending` : t`Descending`}</Hint>}>
                          {t`Reverse sort order`}
                        </Menu.Item>
                        <Menu.Divider />
                        <Menu.Label>{t`Group by`}</Menu.Label>
                        {groupByOptions.map((o) => (
                          <Menu.Item key={o.value} onClick={() => setGroupBy(o.value)} rightSection={groupBy === o.value ? <IconCheck /> : undefined}>{o.label}</Menu.Item>
                        ))}
                      </Box>
                      <Menu.Divider />
                      <DensityMenuItems value={density} onChange={(d) => { setDensity(d); writeStored(LS_DENSITY, d) }} />
                    </Menu.Dropdown>
                  </Menu>
                </Group>
              </Group>
            </Stack>
          )}
        </Panel>
      )}
      {showChrome && (shownSavedFilters.length > 0 || filtersActive || offlineSeries.size > 0) && (
        <Group className="library-saved-filters" data-select-muted={selectMode || undefined} inert={selectMode} gap="xs" wrap="wrap">
          {offlineSeries.size > 0 && (
            <TagChip active={onDevice} aria-pressed={onDevice} onClick={() => setOnDeviceOnly(!onDeviceOnly)}>
              <Group gap={4} wrap="nowrap" component="span"><IconDeviceMobileCheck size={13} /><Trans>Saved on this device</Trans></Group>
            </TagChip>
          )}
          {activeChips.map(({ key, label: filterLabel, onRemove }) => (
            <TagChip key={key} active aria-pressed={undefined} aria-label={t`Remove filter: ${filterLabel}`} onClick={onRemove}>{filterLabel}<IconX size={12} aria-hidden /></TagChip>
          ))}
          {filtersActive && (
            <Button size="compact-xs" variant="subtle" color="var(--neutral)" leftSection={<IconX />} onClick={() => { applySpec(DEFAULT_SPEC, null); setOnDeviceOnly(false) }}>
              <Trans>Clear</Trans>
            </Button>
          )}
          {shownSavedFilters.length > 0 && (<span className="library-saved-label"><IconBookmark /><Trans>Saved filters</Trans></span>)}
          {shownSavedFilters.map((f, index, all) => {
            const { name } = f
            return (
              <Group key={f.id} gap={2}>
                <TagChip active={activeFilterId === f.id} onClick={() => applySpec(f.spec, f.id)}>
                  <Group gap={4} wrap="nowrap" component="span">{f.isDefault && <IconStar size={13} aria-label={t`Opens by default`} />} {f.name}</Group>
                </TagChip>
                <Menu position="bottom-end" withinPortal>
                  <Menu.Target><OverflowButton size={24} aria-label={t`Options for ${name}`} /></Menu.Target>
                  <Menu.Dropdown>
                    <Menu.Item leftSection={<IconPencil />} onClick={() => { setRenameValue(f.name); setRenameTarget(f) }}><Trans>Rename</Trans></Menu.Item>
                    <Menu.Item leftSection={<IconStar />} onClick={() => setDefaultSavedFilter.mutate({ id: f.id, isDefault: !f.isDefault })}>
                      {f.isDefault ? <Trans>Stop opening the Library with this</Trans> : <Trans>Open the Library with this</Trans>}
                    </Menu.Item>
                    <Menu.Item leftSection={<IconChevronLeft />} disabled={index === 0} onClick={() => moveSavedFilter(f, -1)}><Trans>Move earlier</Trans></Menu.Item>
                    <Menu.Item leftSection={<IconChevronRight />} disabled={index === all.length - 1} onClick={() => moveSavedFilter(f, 1)}><Trans>Move later</Trans></Menu.Item>
                    <Menu.Divider />
                    <Menu.Item color="var(--danger)" leftSection={<IconTrash />} onClick={() => removeSavedFilter(f)}><Trans>Delete</Trans></Menu.Item>
                  </Menu.Dropdown>
                </Menu>
              </Group>
            )
          })}
          {specActive && !archivedScope && (
            <Button size="compact-xs" variant="subtle" leftSection={<IconDeviceFloppy />} onClick={() => {
              const active = (savedFilters ?? []).find((f) => f.id === activeFilterId)
              setFilterName(active?.name ?? '')
              setModal('saveFilter')
            }}>
              <Trans>Save filter</Trans>
            </Button>
          )}
        </Group>
      )}
      {filtersOpen && (
        <LazyBoundary onError={() => setFiltersOpen(false)}>
          <Suspense fallback={null}>
            <LazyLibraryFilterPanel
              opened onClose={() => setFiltersOpen(false)} values={filterValues} set={filterSetters} options={filterOptions} hasCommunityRatings={hasCommunityRatings}
              readTracking={readTracking} showRootFolder={showRootFolderFilter} shownCount={shownCount} activeCount={activeFilterCount}
              onReset={() => applySpec(DEFAULT_SPEC, null)} onManageTags={() => { setFiltersOpen(false); setModal('tagManager') }}
            />
          </Suspense>
        </LazyBoundary>
      )}
      {modal === 'tagManager' && <Suspense fallback={null}><LazyTagManagerModal opened onClose={closeModal} /></Suspense>}
      <ActionModal
        open={modal === 'saveFilter'} onClose={closeModal} title={t`Save this filter`}
        description={<><Trans>Includes the search, sort and every filter.</Trans>{' '}<Trans>Reusing the name of the active preset overwrites it.</Trans></>}
      >
        <Stack component="form" gap="md" onSubmit={(e: FormEvent) => {
          e.preventDefault()
          if (!filterName.trim()) return
          const active = (savedFilters ?? []).find((f) => f.id === activeFilterId)
          saveFilter.mutate(
            { id: active && active.name === filterName.trim() ? active.id : undefined, name: filterName.trim(), spec: currentSpec() },
            {
              onSuccess: (saved) => { setActiveFilterId(saved.id); closeModal() },
              onError: (err) => { const detail = errorText(err); errToast(now`Failed to save filter: ${detail}`) },
            },
          )
        }}>
          <TextInput label={t`Name`} placeholder={t`e.g. Ongoing & behind`} value={filterName} onChange={onVal(setFilterName)} data-autofocus />
          <ModalFooter>
            <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
            <Button type="submit" disabled={!filterName.trim()} loading={saveFilter.isPending}><Trans>Save</Trans></Button>
          </ModalFooter>
        </Stack>
      </ActionModal>
      <ActionModal open={renameTarget != null} onClose={() => setRenameTarget(null)} size={MODAL_SIZE.narrow} title={t`Rename saved filter`}>
        <Stack component="form" gap="md" onSubmit={(e: FormEvent) => {
          e.preventDefault()
          const target = renameTarget
          const name = renameValue.trim()
          if (!target || !name) return
          saveFilter.mutate({ id: target.id, name, spec: target.spec }, {
            onSuccess: () => setRenameTarget(null), onError: (err) => { const detail = errorText(err); errToast(now`Failed to rename filter: ${detail}`) },
          })
        }}>
          <TextInput label={t`Name`} value={renameValue} onChange={onVal(setRenameValue)} data-autofocus />
          <ModalFooter>
            <DefBtn onClick={() => setRenameTarget(null)}><Trans>Cancel</Trans></DefBtn>
            <Button type="submit" disabled={!renameValue.trim()} loading={saveFilter.isPending}><Trans>Save</Trans></Button>
          </ModalFooter>
        </Stack>
      </ActionModal>
      <ActionModal open={modal === 'tag'} onClose={closeModal} title={plural(selectedCount, { one: 'Tag # series', other: 'Tag # series' })}>
        <Stack gap="md">
          <MultiSelect label={t`Add`} data={tagOptions} value={tagsToAdd} onChange={setTagsToAdd} searchable clearable comboboxProps={{ withinPortal: true }} />
          <MultiSelect label={t`Remove`} data={tagOptions} value={tagsToRemove} onChange={setTagsToRemove} searchable clearable comboboxProps={{ withinPortal: true }} />
          <ModalFooter>
            <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
            <Button disabled={tagsToAdd.length === 0 && tagsToRemove.length === 0} loading={bulkTag.isPending} onClick={() =>
              bulkTag.mutate({ seriesIds: [...selected], add: tagsToAdd.map(Number), remove: tagsToRemove.map(Number) }, {
                onSuccess: ({ updated }) => { closeModal(); okToast(plural(updated, { one: 'Tagged # series', other: 'Tagged # series' })) },
                onError: (err) => { const detail = errorText(err); errToast(now`Failed to tag: ${detail}`) },
              })
            }><Trans>Apply</Trans></Button>
          </ModalFooter>
        </Stack>
      </ActionModal>
      <ActionModal
        open={modal === 'autoMatch'} onClose={closeModal} size={MODAL_SIZE.narrow}
        title={plural(selectedCount, { one: 'Auto-match sources for # series', other: 'Auto-match sources for # series' })}
        description={<Trans>Only sources that aren't linked yet are searched.</Trans>}
      >
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button leftSection={<IconWand />} loading={autoMatch.isPending} onClick={() =>
            autoMatch.mutate([...selected], {
              onSuccess: ({ queued }) => {
                closeModal()
                exitSelectMode()
                notifications.show({
                  color: queued > 0 ? 'var(--ok)' : undefined,
                  message: queued > 0
                    ? plural(queued, { one: 'Auto-matching # series in the background.', other: 'Auto-matching # series in the background.' })
                    : now`Those series are already being matched.`,
                })
              },
            })
          }><Trans>Auto-match</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'rename'} onClose={closeModal} size={MODAL_SIZE.narrow}
        title={plural(selectedCount, { one: 'Rename files of # series', other: 'Rename files of # series' })}
        description={<Trans>Renames each series folder and its chapter files to match the naming formats in Settings.</Trans>}
      >
        <Muted mb="lg"><Trans>A series with a download in progress, or with two chapters that would get the same name, is skipped.</Trans></Muted>
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button leftSection={<IconPencil />} onClick={() => { closeModal(); void runBulk('Rename', { path: '/series/rename/bulk' }) }}>
            <Trans>Rename</Trans>
          </Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'comicInfo'} onClose={closeModal} size={MODAL_SIZE.narrow}
        title={plural(selectedCount, { one: 'Update ComicInfo for # series', other: 'Update ComicInfo for # series' })}
        description={<Trans>Rewrites ComicInfo.xml inside each CBZ. Hardlinked archives are skipped.</Trans>}
      >
        <Checkbox mb="lg" label={t`Replace existing chapter titles`} description={t`Overwrites existing embedded titles with the current chapter title format.`} checked={replaceComicInfoTitles} onChange={onChk(setReplaceComicInfoTitles)} />
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button leftSection={<IconFileText />} onClick={() => {
            const replaceTitles = replaceComicInfoTitles
            let updatedFiles = 0, skippedHardlinks = 0
            closeModal()
            void runBulk('ComicInfo', async (id) => {
              const res = await apiPost<{ updated: number; total: number; skippedHardlinks: number }>(`/series/${id}/updatecomicinfo`, { replaceTitles })
              updatedFiles += res.updated
              skippedHardlinks += res.skippedHardlinks
            }).then(() => {
              if (skippedHardlinks > 0) {
                const updatedText = plural(updatedFiles, { one: '# file updated', other: '# files updated' })
                const skippedText = plural(skippedHardlinks, { one: '# hardlinked file skipped', other: '# hardlinked files skipped' })
                notifications.show({ message: now`ComicInfo: ${updatedText}, ${skippedText}`, color: 'var(--info)' })
              }
            })
          }}><Trans>Update</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'readState'} onClose={closeModal} size={MODAL_SIZE.narrow}
        title={plural(selectedCount, { one: 'Mark # series read or unread', other: 'Mark # series read or unread' })}
        description={<Trans>Read marks every chapter that has a file. It isn't logged as reading, so Rewind and your reading days stay as they are.</Trans>}
      >
        <Muted mb="lg"><Trans>Unread clears your progress and resume position in every chapter.</Trans></Muted>
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button variant="light" onClick={() => runReadState('unread')}><Trans>Mark unread</Trans></Button>
          <Button leftSection={<IconCheck />} onClick={() => runReadState('read')}><Trans>Mark read</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={settingModal != null} onClose={() => setSettingModal(null)} title={shownSetting ? settingTitles[shownSetting] : undefined}
        description={shownSetting === 'Page conversion' ? <Trans>Files already converted stay as they are.</Trans> : undefined}
      >
        <Radio.Group value={settingValue} onChange={setSettingValue} aria-label={shownSetting ? _(BULK_ACTION_LABELS[shownSetting]) : undefined} mb="lg">
          <Stack gap="sm">{shownSetting && settingOptions[shownSetting].map((o) => <Radio key={o.value} value={o.value} label={o.label} description={o.hint} />)}</Stack>
        </Radio.Group>
        <ModalFooter>
          <DefBtn onClick={() => setSettingModal(null)}><Trans>Cancel</Trans></DefBtn>
          <Button onClick={() => {
            if (!settingModal) return
            const setting = settingModal
            const mode = settingValue
            setSettingModal(null)
            void runBulk(setting, (id) => apiPost(`/series/${id}/${BULK_SETTING_ENDPOINTS[setting]}`, { mode }))
              .then(() => { if (setting === 'Incognito') invalidateActivityVisibility(queryClient) })
          }}><Trans>Apply</Trans></Button>
        </ModalFooter>
      </ActionModal>
      {modal === 'delete' && (
        <Suspense fallback={null}>
          <LazyRemoveSeriesDialog
            opened onClose={closeModal} title={plural(selectedCount, { one: 'Remove # series?', other: 'Remove # series?' })}
            confirmLabel={<Plural value={selectedCount} one="Remove # series" other="Remove # series" />} deleteFiles={deleteFiles} onDeleteFilesChange={setDeleteFiles}
            onConfirm={() => { closeModal(); void runBulk(removeKey, (id) => apiDelete(`/series/${id}?deleteFiles=${deleteFiles}`)).then(() => exitSelectMode()) }}
          >
            <Trans>Their chapters go with them, and Maki stops monitoring them.</Trans>
          </LazyRemoveSeriesDialog>
        </Suspense>
      )}
      {modal === 'archive' && (
        <Suspense fallback={null}>
          <LazyArchiveSeriesDialog
            opened onClose={() => { closeModal(); setArchiveBinRefused([]) }} title={plural(archiveCount, { one: '# series', other: '# series' })}
            removeFiles={archiveRemoveFiles} onRemoveFilesChange={setArchiveRemoveFiles} canRemoveFiles={canDelete} loading={bulkArchive.isPending}
            onConfirm={() => archiveSelected()} onConfirmPermanent={archiveBinRefused.length > 0 ? () => archiveSelected(true) : undefined}
          />
        </Suspense>
      )}
      {restoreAsk != null && (
        <Suspense fallback={null}>
          <LazyRestoreSeriesDialog
            opened onClose={() => setRestoreAsk(null)} seriesId={restoreAsk.series?.id ?? null} removedCount={restoreAsk.removed} canDownload={can('DownloadChapters')}
            loading={restoreSeries.isPending} onRestore={(redownload) => { if (restoreAsk.series) restoreOne(restoreAsk.series.id, redownload); else runRestoreBulk(redownload) }}
          />
        </Suspense>
      )}
      {removeFilesAsk != null && (
        <Suspense fallback={null}>
          <LazyRemoveArchivedFilesDialog
            opened onClose={() => setRemoveFilesAsk(null)}
            title={removeFilesAsk.series ? t`Remove the files of ${removeFilesTitle}?` : plural(selectedCount, { one: 'Remove the files of # series?', other: 'Remove the files of # series?' })}
            loading={removeArchivedFiles.isPending} onConfirm={() => { if (removeFilesAsk.series) removeFilesOne(removeFilesAsk.series, false); else removeFilesSelected() }}
            onConfirmPermanent={removeFilesAsk.series && removeFilesAsk.binRefused ? () => removeFilesAsk.series && removeFilesOne(removeFilesAsk.series, true) : undefined}
          />
        </Suspense>
      )}
      {deleteOne != null && (
        <Suspense fallback={null}>
          <LazyRemoveSeriesDialog
            opened onClose={() => setDeleteOne(null)} title={t`Remove ${seriesTitle}?`} deleteFiles={deleteOneFiles} onDeleteFilesChange={setDeleteOneFiles}
            loading={deleteSeries.isPending} onConfirm={() => deleteOneNow(false)} onConfirmPermanent={deleteOne.binRefused ? () => deleteOneNow(true) : undefined}
          >
            <Trans>Its chapters go with it, and Maki stops monitoring it.</Trans>
          </LazyRemoveSeriesDialog>
        </Suspense>
      )}
      <ActionModal
        open={modal === 'monitor'} onClose={closeModal} title={plural(selectedCount, { one: 'Set monitoring for # series', other: 'Set monitoring for # series' })}
        description={
          <>
            <Trans>Applies to chapters released later.</Trans>{' '}
            <Trans>Chapters already listed keep their own setting.</Trans>{' '}
            <Trans>"Main" skips specials (decimal chapters like 10.5); "Smart" downloads a few at a time as you read.</Trans>
          </>
        }
      >
        <SegmentedControl aria-label={t`Monitoring`} fullWidth value={monitorMode} onChange={setMonitorMode} data={[
          { value: 'All', label: t`All` }, { value: 'Smart', label: t`Smart` }, { value: 'MainOnly', label: t`Main only` }, { value: 'None', label: t`None` },
        ]} mb="lg" />
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button onClick={() => { closeModal(); void runBulk('Set monitoring', { path: '/series/monitormode/bulk', body: { mode: monitorMode } }) }}><Trans>Apply</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'profile'} onClose={closeModal} title={plural(selectedCount, { one: 'Set quality profile for # series', other: 'Set quality profile for # series' })}
        description={<Trans>Instance default clears each series' own choice.</Trans>}
      >
        <div className="library-profile-choices">
          <DrillChoices
            label={t`Quality profile`} value={bulkProfile} onPick={setBulkProfile}
            options={[
              { value: DEFAULT_PROFILE_FILTER, label: t`Instance default`, hint: t`Follows the default profile set in Settings.` },
              ...(upgradeProfiles ?? []).map((p) => ({ value: String(p.id), label: p.name, hint: p.description ?? undefined })),
            ]}
          />
        </div>
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button loading={bulkUpgradeProfile.isPending} onClick={() =>
            bulkUpgradeProfile.mutate({ seriesIds: [...selected], upgradeProfileId: bulkProfile === DEFAULT_PROFILE_FILTER ? null : Number(bulkProfile) }, {
              onSuccess: ({ updated }) => { closeModal(); okToast(plural(updated, { one: 'Quality profile set for # series', other: 'Quality profile set for # series' })) },
              onError: (err) => { const detail = errorText(err); errToast(now`Failed to set the quality profile: ${detail}`) },
            })
          }><Trans>Apply</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'readingStatus'} onClose={closeModal} title={plural(selectedCount, { one: 'Set reading status for # series', other: 'Set reading status for # series' })}
        description={<Trans>Trackers you have connected are updated too.</Trans>}
      >
        <SegmentedControl aria-label={t`Reading status`} fullWidth orientation="vertical" value={bulkReadingStatusValue} onChange={(v) => setBulkReadingStatusValue(v as ReadingStatus)} data={readingStatusOptions} mb="lg" />
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button loading={bulkReadingStatus.isPending} onClick={() =>
            bulkReadingStatus.mutate({ seriesIds: [...selected], status: bulkReadingStatusValue }, {
              onSuccess: ({ updated }) => { closeModal(); okToast(plural(updated, { one: 'Reading status updated for # series', other: 'Reading status updated for # series' })) },
              onError: (err) => { const detail = errorText(err); errToast(now`Failed to update reading status: ${detail}`) },
            })
          }><Trans>Apply</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'notify'} onClose={closeModal} title={plural(selectedCount, { one: 'Set notifications for # series', other: 'Set notifications for # series' })}
        description={<Trans>This only changes your own bell.</Trans>}
      >
        <SegmentedControl aria-label={t`Notifications`} fullWidth value={notifyMode} onChange={(v) => setNotifyMode(v as SeriesNotificationMode)} data={notificationOptions} mb="xs" />
        <Hint mb="lg">{notificationHelp}</Hint>
        <ModalFooter>
          <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
          <Button loading={bulkNotifications.isPending} onClick={() =>
            bulkNotifications.mutate({ seriesIds: [...selected], mode: notifyMode }, {
              onSuccess: ({ updated }) => { closeModal(); okToast(plural(updated, { one: 'Notifications updated for # series', other: 'Notifications updated for # series' })) },
              onError: (err) => { const detail = errorText(err); errToast(now`Failed to update notifications: ${detail}`) },
            })
          }><Trans>Apply</Trans></Button>
        </ModalFooter>
      </ActionModal>
      <ActionModal
        open={modal === 'move'} onClose={closeModal} title={plural(selectedCount, { one: 'Move # series', other: 'Move # series' })}
        description={
          <>
            <Trans>Re-triggers a Kavita scan of both locations either way.</Trans>{' '}
            <Trans>Series already in the destination root folder are skipped.</Trans>{' '}
            <Trans>A file move is blocked for any series with an active download.</Trans>
          </>
        }
      >
        <Stack gap="md">
          <Select label={t`Destination root folder`} placeholder={t`Pick a root folder`} data={(rootFolders ?? []).map((f) => ({ value: String(f.id), label: f.path }))} value={moveTarget} onChange={setMoveTarget} comboboxProps={{ withinPortal: true }} />
          <Radio.Group label={t`Files`} value={moveFiles ? 'move' : 'already-moved'} onChange={(v) => setMoveFiles(v === 'move')}>
            <Stack gap={6} mt={6}>
              <Radio value="move" label={t`Move the files on disk to the new root folder`} />
              <Radio value="already-moved" label={t`Just point the series at the new root folder, I already moved the files`} />
            </Stack>
          </Radio.Group>
          <ModalFooter>
            <DefBtn onClick={closeModal}><Trans>Cancel</Trans></DefBtn>
            <Button disabled={!moveTarget} onClick={() => { if (!moveTarget) return; closeModal(); void runBulk('Move', { path: '/series/move/bulk', body: { rootFolderId: Number(moveTarget), moveFiles } }) }}>
              <Trans>Move</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </ActionModal>
      {isLoading && (shownView === 'table'
        ? <TableSkeleton columns={tableColumns.length + 1 + (selectMode ? 1 : 0)} rows={10} />
        : <PosterSkeletons density={density} viewMode={shownView === 'grid' ? 'grid' : 'list'} colsByDensity={POSTER_COLS_BY_DENSITY} />)}
      {error && (
        <EmptyState title={t`Failed to load library`} description={loadErrorMessage} actionLabel={isRefetchingSeries ? t`Retrying…` : t`Retry`} onAction={() => void refetchSeries()} />
      )}
      {archivedScope && series && series.length === 0 && (
        <EmptyState
          art="shelf" title={t({ message: 'Nothing archived', context: 'series' })}
          description={t({ message: 'Archiving stops source checks and keeps your reading history and rating.', context: 'series' })}
          actionLabel={t`Back to the library`} actionTo="/library"
        />
      )}
      {!archivedScope && series && series.length === 0 && (
        <EmptyState
          art="shelf" title={t`Your library is empty`} actionLabel={can('AddSeries') ? t`Add a series` : t`Request series`} actionTo="/add" actionIcon={<IconPlus />}
          secondaryActionLabel={can('ImportLibrary') ? t`Import a folder` : undefined} secondaryActionTo="/import" secondaryActionIcon={<IconFolderDown />}
        />
      )}
      {series && series.length > 0 && visible.length === 0 && (
        <EmptyState title={t`No matches`} actionLabel={t`Clear all filters`} onAction={() => { applySpec(DEFAULT_SPEC, null); setOnDeviceOnly(false) }} />
      )}
      <div ref={contentRef}>
        {visible.length > 0 && shownView === 'table' && (
          <SectionErrorBoundary>
            <Suspense fallback={<TableSkeleton columns={tableColumns.length + 1 + (selectMode ? 1 : 0)} rows={10} />}>
              <LazyLibraryTableFrame columns={tableColumns} selectMode={selectMode}>
                <LazyLibraryTableHeader columns={tableColumns} selectMode={selectMode} sort={sort} sortDir={sortDir} sorts={scopeSorts} onSort={sortByColumn} />
                {itemsBody}
              </LazyLibraryTableFrame>
            </Suspense>
          </SectionErrorBoundary>
        )}
        {visible.length > 0 && shownView !== 'table' && itemsBody}
      </div>
      {modal === 'columns' && <LibraryColumnsModal opened onClose={closeModal} columns={tableColumns} onChange={changeColumns} />}
    </SurfaceFrame>
  )
}

function LibraryColumnsModal({ opened, onClose, columns, onChange }:  {
  opened: boolean; onClose: () => void; columns: LibraryColumn[]; onChange: (columns: LibraryColumn[]) => void;
}) {
  const { _ } = useLingui()
  const { t } = useLinguiMacro()
  const hidden = LIBRARY_COLUMNS.filter((c) => !columns.includes(c))
  const move = (column: LibraryColumn, by: -1 | 1) => {
    const from = columns.indexOf(column)
    const to = from + by
    if (from === -1 || to < 0 || to >= columns.length) return
    const next = [...columns];[next[from], next[to]] = [next[to], next[from]]
    onChange(next)
  }
  return (
    <FormModal opened={opened} onClose={onClose} size={MODAL_SIZE.narrow} closeButtonProps={{ 'aria-label': t`Close` }} title={t`Columns`} description={<Trans>The cover and title always show.</Trans>} gap="xs">
      {[...columns, ...hidden].map((column) => {
          const shown = columns.includes(column)
          const index = columns.indexOf(column)
          const label = _(LIBRARY_COLUMN_LABELS[column])
          return (
            <Group key={column} justify="space-between" wrap="nowrap" className="library-columns-row">
              <Checkbox label={label} checked={shown} onChange={(e) => onChange(e.currentTarget.checked ? [...columns, column] : columns.filter((c) => c !== column))} />
              {shown && (
                <Group gap={4} wrap="nowrap">
                  <ActionIcon variant="subtle" aria-label={t`Move ${label} up`} disabled={index === 0} onClick={() => move(column, -1)}><IconArrowUp /></ActionIcon>
                  <ActionIcon variant="subtle" aria-label={t`Move ${label} down`} disabled={index === columns.length - 1} onClick={() => move(column, 1)}><IconArrowDown /></ActionIcon>
                </Group>
              )}
            </Group>
          )
        })}
        <ModalFooter><Button variant="subtle" onClick={() => onChange([...DEFAULT_LIBRARY_COLUMNS])}><Trans>Reset to default</Trans></Button></ModalFooter>
    </FormModal>
  )
}
