import { LazyOverlay } from '../components/LazyOverlay'
import { hiddenPicksItem } from '../components/ui/hiddenPicks'
import { Menu } from '../components/ui/Menu'
import { Modal } from '../components/ui/Modal'
import { SelectionBar, type SelectionAction } from '../components/ui/SelectionBar'
import { errorText } from '../api/errorText'
import { Suspense, startTransition, useCallback, useDeferredValue, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { addShown, allShownPicked, dropGone, hiddenPicks, removeShown } from '../lib/selection'
import { queueByChapter, queueChapterIds } from '../api/queuePatch'
import { retryableLazy } from '../lib/retryableLazy'
import { useKeptValue } from '../lib/useKeptValue'
import { whenIdle } from '../lib/routePreload'
import { DUR, pacedMs } from '../lib/motion'
import type { ComponentProps, CSSProperties, FormEvent, ReactNode, RefObject } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { msg, plural, t as staticT } from '@lingui/core/macro'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { useLingui as useLinguiReact } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'
import {
  ActionIcon,
  Anchor,
  Box,
  Button,
  Checkbox,
  Divider,
  Group,
  Loader,
  NumberInput,
  Pagination,
  Paper,
  Radio,
  Select,
  Skeleton,
  Spoiler,
  Stack,
  Table,
  Tabs,
  Text,
  VisuallyHidden,
} from '@mantine/core'
import { HoverTooltip } from '../components/series/HoverTooltip'
import {
  IconArrowLeft,
  IconBook,
  IconChevronDown,
  IconCheck,
  IconFilter,
  IconCircleCheck,
  IconDownload,
  IconEyeCheck,
  IconHistory,
  IconLink,
  IconPencil,
  IconHourglass,
  IconLinkOff,
  IconListCheck,
  IconSearch,
  IconSend,
  IconRowRemove,
  IconTrash,
  IconWand,
  IconX,
  IconDeviceTv,
  IconEyeOff,
  IconSortAscending,
  IconSortAscendingNumbers,
  IconSortDescending,
  IconSortDescendingNumbers,
  IconDatabase,
  IconFileText,
  IconFileUnknown,
  IconMinus,
  IconPlus,
  IconStar,
} from '../lib/icons'
import { useMediaQuery } from '@mantine/hooks'
import { notifications } from '../lib/toast'
import { Link, useLocation, useNavigate, useParams, useSearchParams } from 'react-router-dom'
import {
  useChapters,
  useSourceMappings,
  useSources,
  useArchiveSeries,
  useDismissArchiveHint,
  useDismissCompleteHint,
  useDismissRateHint,
  useDeleteSeries,
  useRemoveArchivedFiles,
  useRestoreSeries,
  useMoveSeries,
  useRefreshMetadata,
  useRefreshSeries,
  useRescanSeries,
  useUpdateComicInfo,
  useRootFolders,
  useSearchChapter,
  useDownloadChapters,
  useDownloadNext,
  type QueuedDownloads,
  useSearchMissing,
  useSeries,
  useSeriesDetail,
  useSetChaptersWanted,
  useClearDelisted,
  useSetIncognito,
  useSetSeriesNotificationMode,
  useSetSeriesPrepareAhead,
  useSetMonitorMode,
  useSetUpgradeProfile,
  useSetReadFileCleanup,
  useSetSeriesPageConversion,
  useRateSeries,
  useSetRating,
  useFinalizeRating,
  useSetProvisionalRating,
  useDismissRatingCheckpoint,
  useToggleChapterWanted,
  useUnlinkChapters,
  useDeleteChapterFiles,
  useDeleteChapters,
  useSeriesQueue, useSeriesQueueChapters, useSeriesFilesSummary,
  useRecommendationDetail,
  hasReviewIds,
} from '../api/hooks'
import { useRatingFormat } from '../api/ratings'
import {
  useContinueReading,
  useReadTracking,
  useSeriesReadProgress,
  useSetChapterRead,
  useRestoreChaptersState,
  useSetChaptersState,
  warmReaderCredits,
  type ChapterProgressDto,
  type ChapterReadState,
} from '../api/reader'
import { noteCountsKey, useSeriesNoteCounts } from '../api/notes'
import { useApplyAnimeResume, useDismissAnimeResume, useSeriesAnimeResume } from '../api/animeResume'
import { useCreateSeriesRequest } from '../api/requests'
import { altTitleLabel, otherTitles, readableTitles } from '../api/titles'
import type { ChapterDto } from '../api/types'
import {
  isVolumeSearchStarted,
  volumeSearchResultText,
  useRunUpgradeScan,
  useSetFileTrusted,
  useTorrentProposals,
  useUpgradeChapterNow,
  scanReasonSummary,
  useSeriesUpgradeScanStatus,
  useUpgradeProfiles,
  useVolumeSearch,
} from '../api/upgrades'
import type { UpgradeScanResultDto } from '../api/upgrades'
import { useSeriesChapterSummary, useSeriesPageBundle } from '../api/bundles'
import { invalidateKeys } from '../api/apiHelpers'
import { api, ApiError, isOfflineUnavailable } from '../api/client'
import { useAuth } from '../auth/AuthProvider'
import { useLabel } from '../i18n-context'
import { useDocumentTitle } from '../lib/documentTitle'
import { useKeptWithScroll, usePageLabel, useScrollReturn } from '../lib/navHistory'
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
import { ChapterViewMenu, ChapterViewMenuItems } from '../components/series/ChapterViewMenu'
import { NextChapterButton } from '../components/series/NextChapterButton'
import { openingChapter, openPage, placeOfChapter } from '../components/series/nextChapterRow'
import { ChapterTableBody, type RenderedRow } from '../components/series/ChapterTableBody'
import {
  type ChapterRowActions,
  type ChapterSpanRowActions,
  type ChapterVolumeRowActions,
} from '../components/series/ChapterTableRows'
import { CHAPTER_WINDOW_THRESHOLD } from '../components/series/useChapterTableWindow'
import {
  CHAPTER_SORTS,
  chapterLabel,
  finishedHighWater,
  groupByVolume,
  isDescendingSort,
  isReleaseSort,
  isSkipped,
  mostHaveVolumes,
  offeredFilters,
  parseHiddenColumns,
  readLanguagesOf,
  readStateOf,
  serializeHiddenColumns,
  sortChapters,
  volumeOf,
  volumeQueueState,
  type VolumeQueueState,
  type ChapterSort,
  type FileOrigin,
  type HidableChapterColumn,
  type VolumeGroup,
} from '../components/series/chapterTable'
import { chaptersUpTo } from '../components/series/readUpTo'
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
import { everythingListed } from '../components/releases/outlookText'
import { caughtUpHere } from './reader/endScreen'
import type { PickChapter } from '../components/SourceCompareModal'
import { formatDate, formatDateTime, formatDecimal, formatNumber, formatReadingTime } from '../format'
import {
  contentRatingVisual,
  seriesProgressVisual,
  seriesStatusVisual,
} from '../components/ui/status'
import { readStored, writeStored } from '../components/ui/viewPrefs'
import { MonoValue } from '../components/ui/MonoValue'
import { Callout } from '../components/ui/Callout'
import { FilterMenuButton } from '../components/ListControls'
import { ListToolbar } from '../components/ui/ListToolbar'
import { parseNumberingClash } from '../lib/numberingClash'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { RemoveOfflineSeriesDialog, useRemoveOfflineChapter } from '../components/OfflineRemoval'
import { ModalFooter, ModalHeading } from '../components/ui/ModalShell'
import { MetaList } from '../components/ui/MetaList'
import { ProgressBar } from '../components/ui/ProgressBar'
import { SectionHeader } from '../components/ui/SectionHeader'
import { Thumb } from '../components/ui/Thumb'
import { useColumnWidths, type ColumnSpec } from '../lib/useColumnWidths'
import { useStableActions } from '../lib/useStableActions'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { EmptyState } from '../components/ui/EmptyState'
import { ListError } from '../components/ui/ListState'
import { FigureStripReveal, HintLabel } from '../components/ui/FigureStrip'
import { PageBar } from '../components/ui/PageBar'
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
import { offersPermanentDelete } from '../api/recycleBin'
import { archivedFilesLeft, filesLeftBehind, filesNotRemoved } from '../lib/filesLeftBehind'
import { BinNote } from '../components/BinNote'
import { PermanentDeleteFallback } from '../components/PermanentDeleteFallback'
import { pwaSupported } from '../lib/pwa/serviceWorker'

const LazyNotesPanel = retryableLazy(() => import('../components/notes/NotesPanel'))
const LazyLinkChaptersModal = retryableLazy(() =>
  import('../components/LinkChaptersModal').then((m) => ({ default: m.LinkChaptersModal })),
)
const LazyRelinkFilesModal = retryableLazy(() =>
  import('../components/RelinkFilesModal').then((m) => ({ default: m.RelinkFilesModal })),
)
const LazyReleaseSearchModal = retryableLazy(() =>
  import('../components/ReleaseSearchModal').then((m) => ({ default: m.ReleaseSearchModal })),
)
const LazyRenameSeriesModal = retryableLazy(() =>
  import('../components/RenameSeriesModal').then((m) => ({ default: m.RenameSeriesModal })),
)
const LazyRemoveArchivedFilesDialog = retryableLazy(() =>
  import('../components/series/RemoveArchivedFilesDialog').then((m) => ({ default: m.RemoveArchivedFilesDialog })),
)
const LazyArchiveSeriesDialog = retryableLazy(() =>
  import('../components/series/ArchiveSeriesDialog').then((m) => ({ default: m.ArchiveSeriesDialog })),
)
const LazyRemoveSeriesDialog = retryableLazy(() =>
  import('../components/series/RemoveSeriesDialog').then((m) => ({ default: m.RemoveSeriesDialog })),
)
const LazyUndoConversionModal = retryableLazy(() =>
  import('../components/series/UndoConversionModal').then((m) => ({ default: m.UndoConversionModal })),
)
const LazyRestoreSeriesDialog = retryableLazy(() =>
  import('../components/series/RestoreSeriesDialog').then((m) => ({ default: m.RestoreSeriesDialog })),
)
const LazyEditMetadataModal = retryableLazy(() =>
  import('../components/series/EditMetadataModal').then((m) => ({ default: m.EditMetadataModal })),
)
const LazyMetadataHistoryModal = retryableLazy(() =>
  import('../components/series/MetadataHistoryModal').then((m) => ({ default: m.MetadataHistoryModal })),
)
const LazyImportMatchFinder = retryableLazy(() =>
  import('../components/import/ImportMatchFinder').then((m) => ({ default: m.ImportMatchFinder })),
)
const LazyUpgradeNowResultModal = retryableLazy(() =>
  import('../components/series/UpgradeNowResultModal').then((m) => ({ default: m.UpgradeNowResultModal })),
)
const LazySeriesFilesSection = retryableLazy(() =>
  import('../components/SeriesFilesSection').then((m) => ({ default: m.SeriesFilesSection })),
)
const LazySourceCompareModal = retryableLazy(() =>
  import('../components/SourceCompareModal').then((m) => ({ default: m.SourceCompareModal })),
)
const LazySeriesScanlationGroupsModal = retryableLazy(() =>
  import('../components/ScanlationGroupsModal').then((m) => ({ default: m.SeriesScanlationGroupsModal })),
)
import {
  removeSeriesOffline,
  saveChaptersOffline,
  saveUnreadOffline,
  useOfflineChapters,
} from '../pwa/offlineChapters'

/** A special is a decimal-numbered chapter (10.5 omake etc.). */
const isSpecial = (c: ChapterDto) => c.number !== null && c.number % 1 !== 0

const TABS = ['details', 'chapters', 'files'] as const
type Tab = (typeof TABS)[number]

const CHAPTER_PAGE_SIZE_STORAGE_KEY = 'series-chapter-page-size'
const CHAPTER_PAGE_SIZES = ['10', '25', '50', '75', '100', 'all'] as const
type ChapterPageSize = (typeof CHAPTER_PAGE_SIZES)[number]

const CHAPTER_FILTER_STORAGE_KEY = 'series-chapter-filter'
const CHAPTER_FILTERS = [
  'all',
  'wanted',
  'missing',
  'fileMissing',
  'downloaded',
  'unread',
  'main',
  'specials',
  'cutoffUnmet',
  'skipped',
  'delisted',
] as const
type ChapterFilter = (typeof CHAPTER_FILTERS)[number]

const CHAPTER_SORT_STORAGE_KEY = 'series-chapter-sort'
const CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY = 'series-chapter-hidden-columns'
const CHAPTER_GROUPING_STORAGE_KEY = 'series-chapter-grouping'
const CHAPTER_GROUPINGS = ['auto', 'on', 'off'] as const

const CHAPTER_COLUMNS_STORAGE_KEY = 'series-chapter-columns'
const CHAPTER_COLUMNS = {
  chapter: { width: 200, min: 110 },
  released: { width: 120, min: 90 },
  source: { width: 220, min: 100 },
  status: { width: 240, min: 140 },
}
// The Wanted and actions columns hold fixed-size controls, and Title takes whatever is left, down
// to this much before the rows turn into two-line list rows instead.
const CHAPTER_WANTED_COLUMN_WIDTH = 80
const CHAPTER_ACTIONS_COLUMN_WIDTH = 124
const CHAPTER_FIXED_COLUMNS_WIDTH = CHAPTER_WANTED_COLUMN_WIDTH + CHAPTER_ACTIONS_COLUMN_WIDTH
const CHAPTER_TITLE_MIN_WIDTH = 220
type ChapterColumn = keyof typeof CHAPTER_COLUMNS
const CHAPTER_COLUMN_KEYS = Object.keys(CHAPTER_COLUMNS) as ChapterColumn[]
const CHAPTER_COLUMN_MAX = 640
/**
 * Full shows every column, compact sheds Released, list turns rows into two-line list rows. Released
 * goes first because it is the one column nothing on the page acts on: Source and Status are what
 * downloads and upgrades are decided from, and the actions need the room.
 */
type ChapterLayout = 'full' | 'compact' | 'list'
const CHAPTER_SHED_COLUMN: ChapterColumn = 'released'
type HiddenChapterColumns = ReadonlySet<HidableChapterColumn>
const NO_HIDDEN_COLUMNS: HiddenChapterColumns = new Set()
// Columns the reader hid never count towards the width a layout needs, so hiding some lets the full
// layout hold in a narrower panel. The auto-shed of Released on top of that is unchanged.
const shownChapterColumns = (layout: ChapterLayout, hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS) =>
  CHAPTER_COLUMN_KEYS.filter(
      (key) => !hidden.has(key as HidableChapterColumn) && !(layout === 'compact' && key === CHAPTER_SHED_COLUMN),
  )
const chapterColumnsWidthFor = (
  widths: Record<ChapterColumn, number>,
  layout: ChapterLayout,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
) =>
  CHAPTER_FIXED_COLUMNS_WIDTH +
  (hidden.has('title') ? 0 : CHAPTER_TITLE_MIN_WIDTH) +
  shownChapterColumns(layout, hidden).reduce((sum, key) => sum + widths[key], 0)
// Off the default widths, never the dragged ones: a column dragged wide used to tip the table into
// list rows, which have no header to drag it back from.
const CHAPTER_DEFAULT_WIDTHS = Object.fromEntries(
    CHAPTER_COLUMN_KEYS.map((key) => [key, CHAPTER_COLUMNS[key].width]),
) as Record<ChapterColumn, number>
const chapterFullMinWidth = (hidden: HiddenChapterColumns) => chapterColumnsWidthFor(CHAPTER_DEFAULT_WIDTHS, 'full', hidden)
const chapterCompactMinWidth = (hidden: HiddenChapterColumns) => chapterColumnsWidthFor(CHAPTER_DEFAULT_WIDTHS, 'compact', hidden)
// The layout was picked because the panel holds at least this much, so a table never needs to
// scroll sideways in it. Widths stored from a wider window stay as preferences the browser can
// squeeze rather than a floor that pushes the table past the panel.
const chapterTableMinWidthFor = (
  widths: Record<ChapterColumn, number>,
  layout: ChapterLayout,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
) =>
  Math.min(
      chapterColumnsWidthFor(widths, layout, hidden),
      layout === 'full' ? chapterFullMinWidth(hidden) : chapterCompactMinWidth(hidden),
  )
const chapterLayoutFor = (
  panelWidth: number,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
  extra = 0,
): ChapterLayout =>
  panelWidth === 0 || panelWidth >= chapterFullMinWidth(hidden) + extra
      ? 'full'
      : panelWidth >= chapterCompactMinWidth(hidden) + extra ? 'compact' : 'list'

type ChapterColumnRoom = {
  panel: number
  layout: ChapterLayout
  widths: Record<ChapterColumn, number> | null
  hidden: HiddenChapterColumns
}
/**
 * Column specs whose max is whatever the panel has left once every other shown column has its
 * width, so a drag can't push the table wider than the panel. Read at drag time from `room`, which
 * the page keeps current without re-rendering on every pixel of a window resize.
 */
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

/**
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render through the hook
 * below, which is what the page-size Select's `data` prop actually uses.
 */
const CHAPTER_PAGE_SIZE_LABELS: Record<ChapterPageSize, MessageDescriptor> = {
  '10': msg`10 / page`,
  '25': msg`25 / page`,
  '50': msg`50 / page`,
  '75': msg`75 / page`,
  '100': msg`100 / page`,
  all: msg`All`,
}

function useChapterPageSizeOptions() {
  const { _, i18n } = useLinguiReact()
  return useMemo(
      () => CHAPTER_PAGE_SIZES.map((value) => ({ value, label: _(CHAPTER_PAGE_SIZE_LABELS[value]) })),
      [_, i18n.locale],
  )
}

const LARGE_WANTED_DOWNLOAD_THRESHOLD = 50

const NO_ROWS: RenderedRow[] = []
const NO_VOLUME_KEYS: string[] = []
const NO_CHAPTER_IDS: number[] = []

type ReadTimeEstimate = {
  seconds: number
  remainingChapters: number
  style: 'scrolling' | 'paged'
  sampleChapters: number
  seriesSpecific: boolean
}

/**
 * Mirrors the monitor-mode Select's own labels, for the toast after a change.
 *
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render with `useLabel()`.
 */
const MONITOR_MODE_LABELS: Record<string, MessageDescriptor> = {
  All: msg`all chapters`,
  MainOnly: msg`main (no specials)`,
  Smart: msg`smart`,
  None: msg`none`,
}

const chapterFilters: Record<string, (c: ChapterDto) => boolean> = {
  all: () => true,
  wanted: (c) => c.wanted,
  missing: (c) => !c.hasFile && !c.fileRemovedAt,
  fileMissing: (c) => c.hasFile && c.fileMissing,
  downloaded: (c) => c.hasFile && !c.fileMissing,
  specials: isSpecial,
  // A one-shot has no number and counts as main, matching NewChapterMonitorMode.MainOnly.
  main: (c) => !isSpecial(c),
  // Matches `/upgrades/cutoff-unmet`, which excludes trusted files even when their cutoff isn't met.
  cutoffUnmet: (c) => c.fileQuality?.cutoffMet === false && !c.fileQuality?.trusted,
  delisted: (c) => c.delistedAt != null,
}

// Errors are reported globally (see main.tsx); only success needs saying here. `info` is for
// outcomes that aren't failures but aren't wins either — a download action that found nothing
// left to queue, which would otherwise report a cheerful "Queued 0".
// Hover alone leaves keyboard users without the reason a control is switched off.
const TOOLTIP_EVENTS = { hover: true, focus: true, touch: true }

const notify = {
  ok: (message: string) => notifications.show({ message, color: 'var(--ok)' }),
  info: (message: string) => notifications.show({ message, color: 'var(--info)' }),
  warn: (message: string) => notifications.show({ message, color: 'var(--warn)' }),
  err: (message: string) => notifications.show({ message, color: 'var(--danger)' }),
}

// The route is not keyed by id, so everything below (scan watcher, selection, filters, the sources
// card's seen-scout marker) would otherwise carry over when navigating from one series to another.
export default function SeriesDetailPage() {
  const { id } = useParams()
  return <SeriesDetailBody key={id} />
}

function SeriesDetailBody() {
  const renderLabel = useLabel()
  const incognitoOptions = useIncognitoOptions()
  const notificationOptions = useSeriesNotificationOptions()
  const { t, i18n } = useLingui()
  const chapterPageSizeOptions = useChapterPageSizeOptions()
  const { id } = useParams()
  const seriesId = Number(id)
  const navigate = useNavigate()

  /**
   * Which tab is open lives in the URL, so a refresh, a bookmark and a link someone pastes into
   * chat all land on the same tab. `replace` rather than a push: tab switches are not places you
   * want the back button to walk through one at a time on the way out of the series.
   */
  const [searchParams, setSearchParams] = useSearchParams()
  // Anything unrecognised falls back rather than rendering no panel at all, which is what a
  // bookmark of the old ?tab=sources would otherwise do now that sources lives under Progress.
  const requestedTab = searchParams.get('tab')
  const urlTab = TABS.includes(requestedTab as Tab) ? (requestedTab as Tab) : 'details'
  // Held in state as well, because the router applies every URL change inside a transition: a tab
  // read off the URL alone kept the old tab on screen, unresponsive, until the new one had rendered
  // in full. A URL change from elsewhere (a link to ?tab=files) still wins.
  const [tab, setTab] = useState<Tab>(urlTab)
  const [syncedUrlTab, setSyncedUrlTab] = useState<Tab>(urlTab)
  if (urlTab !== syncedUrlTab) {
    setSyncedUrlTab(urlTab)
    setTab(urlTab)
  }
  // Only a switch fades the new tab in; on arrival the page transition already brings it in, and
  // WebKit captures that transition's new page as a still, which would catch the body faded out.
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
  // Mount below-the-fold sections (100+ tag chips, scrobble, related/similar rails) on the frame
  // after first paint so the series hero and synopsis paint in one minimal commit.
  const [belowFoldReady, setBelowFoldReady] = useState(false)
  useEffect(() => {
    setBelowFoldReady(false)
    const id = requestAnimationFrame(() => {
      startTransition(() => setBelowFoldReady(true))
    })
    return () => cancelAnimationFrame(id)
  }, [seriesId])
  const chaptersTabOpen = tab === 'chapters'
  const {
    data: chapters,
    isError: chaptersFailed,
    error: chaptersError,
    refetch: refetchChapters,
  } = useChapters(seriesId, chaptersTabOpen)
  const { data: chapterSummary } = useSeriesChapterSummary(seriesId, bundleReady && !chapters)
  const { data: series, isLoading: seriesQueryLoading, error: seriesError } = useSeriesDetail(seriesId, bundleReady)
  const isLoading = (seriesQueryLoading || pageBundlePending) && !series
  // So that a series reached from another one (Similar, Related) offers a back link that names it
  // rather than the generic "Series".
  usePageLabel(series?.title)
  useDocumentTitle(series?.displayTitle)

  /**
   * Series.Tags is a flat list of names: the weight, description and spoiler flag live only on
   * the MangaBaka row, so the graded chips need the provider detail. Same query key and 30min
   * staleTime as Discover's card, so opening one after the other is a cache hit either way.
   * Falls back to the flat names when the series has no MangaBaka id or the local dump is absent.
   */
  const { data: providerDetail } = useRecommendationDetail(
      bundleReady && series?.mangaBakaId != null ? String(series.mangaBakaId) : null,
  )
  const providerTags = providerDetail?.tags ?? []
  const glossary = useGlossaryOptions()
  const [openSynopsis, setOpenSynopsis] = useState<string | null>(null)
  const communityScore = providerDetail?.rating ?? null
  const sourceRatings = providerDetail?.sourceRatings ?? []

  // Registered sources are cached with staleTime Infinity, so this is a lookup, not a fetch per row.
  const { data: sources } = useSources()
  const numberingClashes = useMemo(() => parseNumberingClash(series?.numberingClash), [series?.numberingClash])
  /**
   * ChapterFile.SourceName is a scrape source's name, the sentinel "import" for a file the user
   * brought in from disk, "torrent:{indexer}", or "direct:{source}" for a volume a source hosts. Only a scraped file can be re-fetched from a
   * different source, so the badge says which kind it is.
   */
  const fileOrigin = useCallback((name: string, releaseName: string | null): FileOrigin => {
    const source = sources?.find((x) => x.name === name)
    if (source) {
      return { label: source.displayName, scraped: true, hint: '' }
    }
    if (name === 'import') {
      return { label: t`Imported`, scraped: false, hint: t`Brought in from disk, not downloaded by Maki` }
    }
    if (name.startsWith('torrent:')) {
      const indexer = name.slice('torrent:'.length)
      const hint = releaseName
          ? t`Grabbed from ${indexer}: ${releaseName}`
          : t`Grabbed from ${indexer}`
      return { label: t`Torrent`, scraped: false, hint }
    }
    if (name.startsWith('direct:')) {
      const key = name.slice('direct:'.length)
      const label = sources?.find((x) => x.name === key)?.displayName ?? key
      return { label, scraped: false, hint: releaseName ? t`Grabbed from ${label}: ${releaseName}` : t`Grabbed from ${label}` }
    }
    return { label: name, scraped: false, hint: '' }
  }, [sources, t])
  const queryClient = useQueryClient()

  // `sourceMatchFinished` normally refreshes these, but this page also polls the series row while
  // matching runs, so it can notice the flag clearing on a connection that missed the push. The
  // mappings, the chapter list and the measurement started after the match arrive with it, and none
  // has a flag of its own to poll on.
  const wasMatching = useRef(false)
  useEffect(() => {
    const matching = series?.sourceMatchPending ?? false
    if (wasMatching.current && !matching) {
      invalidateKeys(queryClient, [['sourcemappings', seriesId], ['direct-releases', seriesId], ['chapters', seriesId], ['source-order', seriesId]])
    }
    wasMatching.current = matching
  }, [series?.sourceMatchPending, seriesId, queryClient])
  // An imported series links its files a little after the match, in a stage of its own.
  const wasLinking = useRef(false)
  useEffect(() => {
    const linking = series?.importLinkPending ?? false
    if (wasLinking.current && !linking) {
      invalidateKeys(queryClient, [['chapters', seriesId], ['series-files', seriesId]])
    }
    wasLinking.current = linking
  }, [series?.importLinkPending, seriesId, queryClient])
  const readTracking = useReadTracking()
  const { data: readingStats } = useSeriesReadingStats(seriesId, readTracking && bundleReady)
  const { data: progressRows } = useSeriesReadProgress(seriesId, chaptersTabOpen)
  const { data: continueAt, isFetched: continueKnown } = useContinueReading(seriesId, bundleReady)
  // The band's two-column layout, where the action row folds its labels to stay on one line.
  const heroBeside = useMediaQuery('(min-width: 68.8125em)') ?? false
  const lastPages = useSeriesLastPages(seriesId, series?.contentRating, bundleReady && Boolean(continueAt))
  // Read opens this chapter, so its credit page search starts while the page is looked at.
  useEffect(() => {
    if (continueAt?.chapterId != null) warmReaderCredits(continueAt.chapterId)
  }, [continueAt?.chapterId])
  const { data: filesSummary } = useSeriesFilesSummary(seriesId, bundleReady)
  // Fetched once the page settles, so a switch to Files does not leave a blank gap while it loads.
  useEffect(() => (bundleReady ? whenIdle(LazySeriesFilesSection.preload) : undefined), [bundleReady])
  const setRead = useSetChapterRead(seriesId)
  // Only worth asking once there is an anime to have finished, and only meaningful with read
  // tracking on: the callout's own "Read ch. N" action needs somewhere to record progress.
  const { data: animeResume } = useSeriesAnimeResume(
      seriesId,
      bundleReady && readTracking && Boolean(series?.animeStart || series?.animeEnd),
  )
  const applyAnimeResume = useApplyAnimeResume(seriesId)
  const dismissAnimeResumeMutation = useDismissAnimeResume(seriesId)
  const readProgress = useMemo(
      () => new Map((progressRows ?? []).map((p) => [p.chapterId, p])),
      [progressRows],
  )
  const readStateFor = useCallback(
      (c: ChapterDto) => readStateOf(readProgress.get(c.id)),
      [readProgress],
  )
  const { data: noteCountRows } = useSeriesNoteCounts(seriesId, chaptersTabOpen)
  const noteCounts = useMemo(
      () => new Map((noteCountRows ?? []).map((n) => [n.chapterId, n])),
      [noteCountRows],
  )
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
  // The full rows stop at the series' first 200; this list has every row, with its status only.
  const { data: queueRows } = useSeriesQueueChapters(seriesId, bundleReady)
  const queueSeriesTitle = series?.title ?? ''
  const queueByChapterId = useMemo(
      () => queueByChapter(queue?.items ?? [], queueRows, { id: seriesId, title: queueSeriesTitle }),
      [queue, queueRows, seriesId, queueSeriesTitle],
  )
  // Keyed on the states alone, so a download's page count ticking up doesn't re-render every volume
  // heading. A chapter can be in the queue twice (a failed bulk run, then a retry), and an attempt
  // still going wins over an old failure.
  const volumeQueueKey = useMemo(() => {
    const states = new Map<number, VolumeQueueState>()
    const rows = [
      ...(queue?.items ?? []).filter((q) => q.seriesId === seriesId)
        .flatMap((q) => queueChapterIds(q).map((chapterId) => ({ chapterId, status: q.status }))),
      ...(queueRows ?? []),
    ]
    for (const q of rows) {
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
  const torrentDownloads = useMemo(
      () => (queue?.items ?? []).filter((q) => q.seriesId === seriesId && q.releaseTitle != null),
      [queue, seriesId],
  )
  const deleteSeries = useDeleteSeries()
  const archiveSeries = useArchiveSeries()
  const dismissArchiveHint = useDismissArchiveHint()
  const dismissCompleteHint = useDismissCompleteHint()
  const dismissRateHint = useDismissRateHint()
  const restoreSeries = useRestoreSeries()
  const undoArchive = useRestoreSeries({ silent: true })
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

  // The scan runs as a background job, so its end is only seen by polling its status: say how it
  // went and pull the new "last upgrade scan" line and any queued upgrades onto the page.
  useEffect(() => {
    if (!scanStatus) return
    if (scanStatus.state === 'queued' || scanStatus.state === 'running') {
      scanWasRunning.current = true
      return
    }
    if (!scanWasRunning.current) return
    scanWasRunning.current = false
    invalidateKeys(queryClient, ['series', ['chapters', seriesId], 'upgrades'])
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
        message:
          chaptersChecked === 0
            ? staticT`It needs a quality profile and downloaded chapters.`
            : reasons
              ? staticT`Passed over: ${reasons}`
              : undefined,
        autoClose: reasons ? 10_000 : undefined,
      })
    } else if (scanStatus.state === 'busy') {
      notifications.show({
        color: 'var(--warn)',
        message: staticT`Another upgrade scan was already running, so this one did not run. Try again once it finishes.`,
      })
    } else if (scanStatus.state === 'cancelled') {
      notifications.show({ color: 'var(--info)', message: staticT`The upgrade scan was stopped.` })
    } else {
      notifications.show({
        color: 'var(--danger)',
        message: staticT`The upgrade scan could not run. The server log has the details.`,
      })
    }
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
  // The alert fades out after Keep; holding the last ids stops its title reading 0 on the way.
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
  // Remembered across series, so someone who never wants specials picks Main once rather than on
  // every series they open.
  const [chapterFilterPreference, setChapterFilterPreference] = useState<ChapterFilter>(() =>
      readStored(CHAPTER_FILTER_STORAGE_KEY, CHAPTER_FILTERS, 'all'),
  )
  const setChapterFilter = (value: string) => {
    if (!CHAPTER_FILTERS.includes(value as ChapterFilter)) return
    setChapterFilterPreference(value as ChapterFilter)
    writeStored(CHAPTER_FILTER_STORAGE_KEY, value)
  }
  const [chapterSort, setChapterSortState] = useState<ChapterSort>(() =>
      readStored(CHAPTER_SORT_STORAGE_KEY, CHAPTER_SORTS, 'asc'),
  )
  const chapterSortedByRelease = isReleaseSort(chapterSort)
  const chapterSortDescending = isDescendingSort(chapterSort)
  const setChapterSort = (next: ChapterSort) => {
    setChapterSortState(next)
    writeStored(CHAPTER_SORT_STORAGE_KEY, next)
  }
  const toggleChapterSort = () =>
      setChapterSort(
          chapterSortedByRelease
              ? (chapterSortDescending ? 'releasedAsc' : 'releasedDesc')
              : (chapterSortDescending ? 'asc' : 'desc'),
      )
  const chooseChapterSortKey = (key: 'number' | 'released') =>
      setChapterSort(
          key === 'released'
              ? (chapterSortDescending ? 'releasedDesc' : 'releasedAsc')
              : (chapterSortDescending ? 'desc' : 'asc'),
      )
  const [hiddenChapterColumns, setHiddenChapterColumns] = useState<HiddenChapterColumns>(() => {
    try {
      return parseHiddenColumns(localStorage.getItem(CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY))
    } catch {
      return NO_HIDDEN_COLUMNS
    }
  })
  const toggleChapterColumn = (column: HidableChapterColumn) => {
    const next = new Set(hiddenChapterColumns)
    if (!next.delete(column)) next.add(column)
    setHiddenChapterColumns(next)
    writeStored(CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY, serializeHiddenColumns(next))
  }
  const [chapterGroupingPref, setChapterGroupingPref] = useState(() =>
      readStored(CHAPTER_GROUPING_STORAGE_KEY, CHAPTER_GROUPINGS, 'auto'),
  )
  const [collapsedVolumes, setCollapsedVolumes] = useState<ReadonlySet<string>>(new Set())
  const toggleVolume = useCallback((key: string) => {
    setCollapsedVolumes((current) => {
      const next = new Set(current)
      if (!next.delete(key)) next.add(key)
      return next
    })
  }, [])
  const chapterColumnRoom = useRef<ChapterColumnRoom>({
    panel: 0,
    layout: 'full',
    widths: null,
    hidden: hiddenChapterColumns,
  })
  const [chapterColumnSpecs] = useState(() => chapterColumnSpecsWithin(chapterColumnRoom))
  const { widths: chapterColumnWidths, handleProps: chapterColumnHandle } = useColumnWidths(
      CHAPTER_COLUMNS_STORAGE_KEY,
      chapterColumnSpecs,
      (widths, key, shift) => {
        // Mid-drag nothing renders, so the table's min-width and the season lines are moved by
        // hand. The lines sit at the Chapter cell's end, so they shift by exactly what it grew.
        chapterTable
            ?.querySelector<HTMLElement>('.mantine-TableScrollContainer-scrollContainer')
            ?.style.setProperty(
                '--table-min-width',
                `${chapterTableMinWidthFor(widths, chapterColumnRoom.current.layout, chapterColumnRoom.current.hidden)}px`,
            )
        const overlay = chapterTable?.querySelector<HTMLElement>('.chapter-span-overlay')
        if (overlay) overlay.style.transform = key === 'chapter' && shift ? `translateX(${shift}px)` : ''
      },
  )
  const [chapterSearch, setChapterSearch] = useState('')
  const [chapterPageSizePreference, setChapterPageSizePreference] = useState<ChapterPageSize>(() =>
      readStored(CHAPTER_PAGE_SIZE_STORAGE_KEY, CHAPTER_PAGE_SIZES, '50'),
  )
  const setChapterPageSize = (value: string | null) => {
    if (!value || !CHAPTER_PAGE_SIZES.includes(value as ChapterPageSize)) return
    const next = value as ChapterPageSize
    setChapterPageSizePreference(next)
    writeStored(CHAPTER_PAGE_SIZE_STORAGE_KEY, next)
  }
  const cameBack = useScrollReturn()
  const [arrivedOnChapters] = useState(tab === 'chapters')
  const [pageLeftOn, keepChapterPage] = useKeptWithScroll('chapters')
  // Null until the reader turns to a page or touches the table: until then it opens at the next chapter.
  const [chosenPage, setChapterPage] = useState<number | null>(arrivedOnChapters ? pageLeftOn : null)
  const [opening, setOpening] = useState<{ chapterId: number | null } | null>(null)
  const [selectMode, setSelectMode] = useState(false)
  const [selected, setSelected] = useState<Set<number>>(new Set())
  /** "2 hidden" pressed: the table shows the picks and nothing else, whatever the filter and search say. */
  const [showPicks, setShowPicks] = useState(false)
  const picksShown = selectMode && showPicks
  // Another series on the same page: its chapters are other chapters.
  const [selectingIn, setSelectingIn] = useState(seriesId)
  if (selectingIn !== seriesId) {
    setSelectingIn(seriesId)
    setSelectMode(false)
    setSelected(new Set())
  }
  // Only notes the viewer can see; other people's private notes are not announced.
  const selectedNoteCount = useMemo(() => {
    let total = 0
    for (const id of selected) {
      const counts = noteCounts.get(id)
      if (counts) total += counts.total
    }
    return total
  }, [selected, noteCounts])
  // Chapter ids the link dialog is working on; null keeps it closed. Set from the selection
  // bar or from a single missing row's link button.
  const [linkChapterIds, setLinkChapterIds] = useState<number[] | null>(null)
  const [editChapterIds, setEditChapterIds] = useState<number[] | null>(null)
  const editChapters = useMemo(() => {
    if (!editChapterIds) return []
    const ids = new Set(editChapterIds)
    return (chapters ?? []).filter((c) => ids.has(c.id))
  }, [chapters, editChapterIds])
  const [relinkOpen, setRelinkOpen] = useState(false)
  const [deleteChaptersModalOpen, setDeleteChaptersModalOpen] = useState(false)
  // Chapter ids the "Delete files" dialog is working on; null keeps it closed. Set from the
  // selection bar or from a single row's menu.
  const [deleteFileIds, setDeleteFileIds] = useState<number[] | null>(null)
  const shownDeleteFileIds = useKeptValue(deleteFileIds)
  const [deleteSeriesModalOpen, setDeleteSeriesModalOpen] = useState(false)
  const [deleteSeriesFiles, setDeleteSeriesFiles] = useState(false)
  const [archiveModalOpen, setArchiveModalOpen] = useState(false)
  const [archiveRemoveFiles, setArchiveRemoveFiles] = useState(false)
  const [leavingRating, setLeavingRating] = useState<number | null>(null)
  const [restoreModalOpen, setRestoreModalOpen] = useState(false)
  const [removeFilesModalOpen, setRemoveFilesModalOpen] = useState(false)
  // Which delete dialog the server answered with "the recycle bin cannot take these".
  const [binRefused, setBinRefused] = useState<'chapters' | 'files' | 'series' | 'archive' | 'archiveFiles' | null>(null)
  const onBinRefused = (dialog: 'chapters' | 'files' | 'series' | 'archive' | 'archiveFiles') => (error: unknown) => {
    if (offersPermanentDelete(error)) setBinRefused(dialog)
  }

  // Without DownloadChapters the two buttons that queue downloads become one that asks an admin to.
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
  // Already in cache: the sources section below this page fetches the same query. Two enabled
  // mappings is the floor for "find better copy" having anything to show.
  const canManageSources = can('ManageSources')
  const { data: sourceMappings } = useSourceMappings(seriesId, bundleReady && canManageSources)
  const enabledMappings = (sourceMappings ?? []).filter((m) => m.enabled).length
  const [groupsOpen, setGroupsOpen] = useState(false)
  const hasGroupSource = (sourceMappings ?? []).some(
    (m) => m.enabled && sources?.some((s) => s.name === m.sourceName && s.scanlationGroups),
  )
  /**
   * Read-aware filters, kept separate from `chapterFilters` because they need the progress map.
   * `unread` and `read` only consider downloaded chapters, plus read ones whose file was removed: a
   * missing chapter is neither read nor "left to read". `skipped` is the opposite case, chapters
   * passed over, so it looks at wanted ones whether or not a file exists.
   */
  const readLanguages = useMemo(() => readLanguagesOf(sourceMappings, sources), [sourceMappings, sources])
  const filters = useMemo<Record<string, (c: ChapterDto) => boolean>>(() => {
    const highWater = finishedHighWater(chapters ?? [], readProgress)
    return {
      ...chapterFilters,
      unread: (c: ChapterDto) => c.hasFile && !readStateFor(c).read,
      read: (c: ChapterDto) => (c.hasFile || c.fileRemovedAt != null) && readStateFor(c).read,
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

  const exitSelectMode = () => {
    setSelectMode(false)
    setSelected(new Set())
    selectAnchor.current = null
  }
  const restoreSelectFocus = useRef(false)
  const closeSelection = useCallback((restoreFocus: boolean) => {
    restoreSelectFocus.current = restoreFocus
    selectAnchor.current = null
    setSelectMode(false)
    setSelected(new Set())
  }, [])

  const tagListRef = useRef<HTMLDivElement>(null)

  // Straight from the DTO rather than recomputed off the chapter list: this page and the library
  // cards used to hold two independent copies of the same arithmetic, which is exactly how a
  // denominator change lands on one surface and not the other. Costs a refetch of `['series']` for
  // the bar to move after a Wanted toggle, which the toggle mutations already invalidate.
  //
  // Zeroed while the series is still loading: this hook has to run before the `!series` early
  // return below, so it can't be conditional and the render never reads it in that state anyway.
  const progress = useMemo(
      () =>
          seriesProgressVisual(
              series ?? { wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null },
              readTracking,
          ),
      [series, readTracking],
  )

  const hasSpecials = useMemo(() => (chapters ?? []).some(isSpecial), [chapters])
  // Without a special to hide, "Main" is "All" under a second name, and the read filters mean nothing
  // while reading isn't tracked. Any other remembered filter holds, even with nothing in this series.
  const chapterFilter: ChapterFilter =
      (chapterFilterPreference === 'main' && !hasSpecials) ||
      (!readTracking && (chapterFilterPreference === 'unread' || chapterFilterPreference === 'skipped'))
          ? 'all'
          : chapterFilterPreference

  const deferredChapterSearch = useDeferredValue(chapterSearch)
  const chapterFilterNeedsRead = chapterFilter === 'unread' || chapterFilter === 'skipped'
  const readActiveFilter = chapterFilterNeedsRead ? filters[chapterFilter] : null

  /**
   * What the filter and search leave. "All" picks from this rather than the full chapter list, and a
   * pick outside it is a hidden one.
   *
   * Decoupled from `readProgress` whenever the active filter does not inspect read state, so
   * toggling Read on one chapter does not re-sort and re-group 600 rows under the default filter.
   */
  const filteredChapters = useMemo(() => {
    const query = deferredChapterSearch.trim().toLocaleLowerCase()
    const numberQuery = query.match(/^(?:ch(?:apter)?\.?\s*)?(\d+(?:\.\d+)?)$/)?.[1]
    const activeFilter = readActiveFilter ?? chapterFilters[chapterFilter] ?? chapterFilters.all
    return sortChapters(chapters ?? [], chapterSort)
        .filter(activeFilter)
        .filter((chapter) => {
          if (!query) return true
          const number = chapter.number === null ? '' : String(chapter.number)
          if (numberQuery) return number === numberQuery
          return (
              chapterLabel(chapter).toLocaleLowerCase().includes(query) ||
              chapter.title?.toLocaleLowerCase().includes(query)
          )
        })
  }, [chapters, chapterSort, readActiveFilter, chapterFilter, deferredChapterSearch, i18n.locale])

  /** The rows the table is currently showing, which shift-ranges run over. */
  const picksOnly = picksShown ? selected : null
  const visibleChapters = useMemo(
      () =>
          picksOnly
              ? sortChapters(chapters ?? [], chapterSort).filter((c) => picksOnly.has(c.id))
              : filteredChapters,
      [picksOnly, filteredChapters, chapters, chapterSort],
  )

  /** Where the last plain click landed, i.e. the fixed end of a shift-range. */
  const selectAnchor = useRef<number | null>(null)

  const clickChapterRow = (id: number, shiftKey: boolean) => {
    // Ranges walk the *rendered* rows, so a folded season counts as one step and drags in every
    // chapter it hides. Walking the raw visible list instead would select rows the user cannot see
    // while skipping the ones the fold is standing in for.
    const units = rangeUnits
    const anchor = selectAnchor.current
    const from = anchor === null ? -1 : units.findIndex((u) => u.ids.includes(anchor))
    const to = units.findIndex((u) => u.ids.includes(id))

    if (shiftKey && from !== -1 && to !== -1) {
      // Shift-clicking drags a text selection across the rows it spans; nothing here is text the
      // user wants highlighted, so drop it.
      window.getSelection()?.removeAllRanges()
      const [lo, hi] = from <= to ? [from, to] : [to, from]
      const range = units.slice(lo, hi + 1).flatMap((u) => u.ids)
      // The anchor stays put, so walking the far end of the range up and down re-draws it from
      // the same start instead of ratcheting forward one row at a time.
      setSelected((s) => addShown(s, range))
      return
    }

    selectAnchor.current = id
    toggleChapterSelected(id)
  }

  /** The tick box of a folded season or a volume heading, for every chapter it stands for. */
  const togglePicks = (ids: number[]) => {
    selectAnchor.current = ids[0] ?? null
    setSelected((s) => (allShownPicked(s, ids) ? removeShown(s, ids) : addShown(s, ids)))
  }

  /** "Select these chapters" starts a selection. In one that is already on it adds to it. */
  const selectChapters = (ids: number[]) => {
    selectAnchor.current = null
    setSelected((s) => addShown(selectMode ? s : new Set<number>(), ids))
    setSelectMode(true)
  }

  // What "Download all wanted" would actually queue, so the button can say so rather than making
  // the user open the Chapters tab to find out.
  const unlinkedFilesOnDisk = filesSummary?.unlinkedOnDisk ?? 0
  const missingWanted = useMemo(
      () =>
        chapters !== undefined
          ? chapters.filter((c) => c.wanted && !c.hasFile && !c.fileRemovedAt && !queueByChapterId.has(c.id)).length
          : (chapterSummary?.missingWanted ?? 0),
      [chapters, queueByChapterId, chapterSummary?.missingWanted],
  )
  const allWantedOnDisk =
      chapters !== undefined
        ? missingWanted === 0
        : chapterSummary != null
          ? chapterSummary.missingWanted === 0
          : false

  // What "Delete files" will actually touch: a volume file backs several chapters, and the server
  // removes it from all of them, so the dialog has to say so before anyone confirms.
  const deleteFilesPlan = useMemo(() => {
    if (!deleteFileIds || !chapters) return null
    const named = new Set(deleteFileIds)
    const paths = new Set(
        chapters.filter((c) => named.has(c.id) && c.hasFile && c.filePath).map((c) => c.filePath!),
    )
    const affected = chapters.filter((c) => c.hasFile && c.filePath && paths.has(c.filePath))
    return { files: paths.size, others: affected.filter((c) => !named.has(c.id)).length }
  }, [deleteFileIds, chapters])

  // Files "Remove chapters" takes along: the server keeps one that a chapter outside the selection still uses.
  const removedChapterFiles = useMemo(() => {
    if (!deleteChaptersModalOpen) return 0
    const paths = new Set<string>()
    const kept = new Set<string>()
    for (const c of chapters ?? []) {
      if (c.hasFile && c.filePath) (selected.has(c.id) ? paths : kept).add(c.filePath)
    }
    return [...paths].filter((path) => !kept.has(path)).length
  }, [deleteChaptersModalOpen, chapters, selected])

  const animeMarkers = useMemo(
      () => mergeAnimeMarkers(series?.animeStart, series?.animeEnd),
      [series?.animeStart, series?.animeEnd],
  )

  /** Highest chapter number the library knows about, null when nothing is numbered yet. */
  const lastChapterNumber = useMemo(() => {
    if (chapters === undefined) return chapterSummary?.lastChapterNumber ?? null
    const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
    return numbered.length === 0 ? null : Math.max(...numbered)
  }, [chapters, chapterSummary?.lastChapterNumber])

  // A season is a run of chapter numbers, so it only means something while the table is in number
  // order. Sorted by release date the markers stay as plain badges and nothing folds.
  const animeSpans = useMemo(() => {
    if (lastChapterNumber === null || chapterSortedByRelease) return [] as AnimeSpan[]
    return buildAnimeSpans(animeMarkers, lastChapterNumber)
  }, [animeMarkers, lastChapterNumber, chapterSortedByRelease])
  // What each volume heading names: every adaptation, including one on a single chapter and any past
  // the lane cap that `animeSpans` drops for the lines.
  const animeRanges = useMemo(
      () => (lastChapterNumber === null ? [] : pairAnimeMarkers(animeMarkers, lastChapterNumber)),
      [animeMarkers, lastChapterNumber],
  )

  /**
   * Which spans are folded into a single summary row. Keyed by span key rather than by index so a
   * metadata refresh that adds a season doesn't silently re-point an open fold at a different one.
   */
  const [foldedSpans, setFoldedSpans] = useState<Set<string>>(new Set())
  const foldsSeeded = useRef(false)

  const chaptersInSpan = useCallback(
      (span: AnimeSpan) =>
          (chapters ?? []).filter((c) => c.number !== null && c.number >= span.from && c.number <= span.to),
      [chapters],
  )

  /**
   * A season whose downloaded chapters are all finished starts folded — read or watched, either
   * way there is nothing left to do in it, so it is the run worth collapsing out of the way on
   * open. `read` covers both: a watched chapter carries `Completed` like any other.
   * <para>
   * Seeded once per series rather than kept in sync, so finishing the last chapter of a season, or
   * watching one off, doesn't yank it shut under the cursor mid-click.
   * </para>
   */
  useEffect(() => {
    if (progressRows === undefined || animeSpans.length === 0) return
    if (foldsSeeded.current) return
    foldsSeeded.current = true

    const folded = new Set<string>()
    for (const span of animeSpans) {
      // Only what's on disk: a season nobody has downloaded is not a season nobody has left to
      // read, and folding those would hide most of the table on a fresh series.
      const downloaded = chaptersInSpan(span).filter((c) => c.hasFile)
      if (downloaded.length > 0 && downloaded.every((c) => readStateFor(c).read)) {
        folded.add(span.key)
      }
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

  // Folding swaps the control that was pressed for a different row, so focus would drop to the
  // page; hand it to the span's control in the new layout instead.
  useEffect(() => {
    const key = refocusSpan.current
    refocusSpan.current = null
    if (key === null || (document.activeElement && document.activeElement !== document.body)) return
    document.querySelector<HTMLElement>(`[data-span-fold="${CSS.escape(key)}"]`)?.focus()
  }, [foldedSpans])

  /** The span (if any) a marker at this exact chapter number both starts or ends, so its badge can
   *  double as the fold control and as the line's anchor. A marker that lost its pairing, or its
   *  lane to the cap, stays a plain informational badge — same as before spans existed. */
  // Matched on the label as well as the chapter: a film starting on a season's first chapter would
  // otherwise take the season's span, its line and its fold.
  const spanForMarker = useCallback(
      (num: number, kind: 'start' | 'end', label: string) =>
          animeSpans.find((s) =>
            kind === 'start'
                ? s.from === num && s.label === label
                : !s.openEnded && s.to === num && (s.endLabel ?? s.label) === label),
      [animeSpans],
  )

  /**
   * The rendered marker badges, keyed `{spanKey}:{start|end}`. The season lines are drawn as an
   * overlay positioned off these, so the anchors have to be the real DOM nodes: a season's run is
   * hundreds of variable-height rows and there is no arithmetic that predicts where its end badge
   * lands.
   */
  const markerRefs = useRef(new Map<string, HTMLElement>())
  const setMarkerRef = useCallback((key: string, el: HTMLElement | null) => {
    if (el) markerRefs.current.set(key, el)
    else markerRefs.current.delete(key)
  }, [])

  /**
   * State, not a `useRef`: the chapters tab is unmounted whenever another tab is showing
   * (`keepMounted={false}`), and a ref filling in does not re-run an effect. Measured off a plain
   * ref, the overlay effect ran once while the table did not exist and never again, so the season
   * lines only appeared if the page was loaded straight into Chapters.
   */
  const [chapterTable, setChapterTable] = useState<HTMLDivElement | null>(null)
  const [chapterTbody, setChapterTbody] = useState<HTMLTableSectionElement | null>(null)
  // Values only a few of the table's elements read are written as rules in small <style> elements. As custom
  // properties on the panel they would restyle every element in the table. Scoped to this page, because
  // other series pages stay mounted.
  const chapterScope = `chapters-${useId()}`
  const stickyStyleRef = useRef<HTMLStyleElement | null>(null)
  // The volume headings stick under the toolbar, which sticks too and changes height as it wraps
  // or opens the selection bar. Not React state, so ResizeObserver ticks during the selection bar
  // transition never re-render the page.
  const [chapterHead, setChapterHead] = useState<HTMLDivElement | null>(null)
  useEffect(() => {
    if (selectMode || !restoreSelectFocus.current) return
    restoreSelectFocus.current = false
    chapterHead?.querySelector<HTMLElement>('[data-select-button]')?.focus({ preventScroll: true })
  }, [selectMode, chapterHead])
  useEffect(() => {
    if (!chapterHead || !chapterTable) return
    let lastHeight = -1
    const sync = () => {
      // Not offsetHeight: a fractional toolbar would round down and leave a slit above the headings.
      const height = chapterHead.getBoundingClientRect().height
      if (Math.abs(height - lastHeight) < 0.25 || !stickyStyleRef.current) return
      lastHeight = height
      stickyStyleRef.current.textContent =
          `.${chapterScope} .chapter-volume-row{--chapter-sticky-top:calc(var(--page-top-edge) + ${height}px)}`
    }
    sync()
    const observer = new ResizeObserver(sync)
    observer.observe(chapterHead)
    return () => observer.disconnect()
  }, [chapterHead, chapterTable, chapterScope])
  // Only the layout is state, so a window resize re-renders the page when it crosses a threshold
  // rather than on every pixel. The width itself goes to the column specs' drag limits.
  const [chapterLayoutByWidth, setChapterLayoutByWidth] = useState<ChapterLayout>('full')
  /**
   * Width of the widest marker group, which becomes reserved padding on *every* Chapter cell.
   * Without it only the rows that actually carry a badge leave room at the right of the column,
   * and the chapter labels on all the others run straight under the line.
   */
  const [markerSlot, setMarkerSlot] = useState(0)
  const hasAnimeMarkers = animeMarkers.size > 0
  // The reserved marker slot (plus the cell's own 18px) widens the Chapter column, so the layout
  // budgets for it: the panel doesn't scroll sideways while grouped, and a table wider than it
  // would clip the actions.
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
  // A panel that can't hold the default columns first drops Released, then turns rows into two-line
  // list rows. A scrolling table squeezed Title to a few characters and pushed the switch and
  // actions out of view.
  const chapterLayout: ChapterLayout = isMobile ? 'list' : chapterLayoutByWidth
  const chapterRowsAsList = chapterLayout === 'list'
  const chapterTableMinWidth = chapterTableMinWidthFor(chapterColumnWidths, chapterLayout, hiddenChapterColumns)
  // A volume heading's name takes Chapter, Released and Title, and its strip takes Source and Status.
  // List rows ignore column spans, so there the strip always gets its own cell and line.
  const shownColumns = shownChapterColumns(chapterLayout, hiddenChapterColumns)
  const volumeNameSpan =
      1 + (hiddenChapterColumns.has('title') ? 0 : 1) + (shownColumns.includes('released') ? 1 : 0)
  const volumeProgressSpan = Math.max(
      chapterRowsAsList ? 1 : 0,
      shownColumns.filter((key) => key === 'source' || key === 'status').length,
  )
  const chapterColumnCount = 2 + volumeNameSpan + volumeProgressSpan
  useLayoutEffect(() => {
    chapterColumnRoom.current.layout = chapterLayout
    chapterColumnRoom.current.widths = chapterColumnWidths
    chapterColumnRoom.current.hidden = hiddenChapterColumns
  }, [chapterLayout, chapterColumnWidths, hiddenChapterColumns])
  const [spanLines, setSpanLines] = useState<{
    key: string
    spanKey: string
    label: string
    top: number
    height: number
    left: number
    openStart: boolean
    openEnded: boolean
  }[]>([])

  const hasVolumes = useMemo(() => (chapters ?? []).some((c) => volumeOf(c) !== null), [chapters])
  const groupingDefault = useMemo(() => mostHaveVolumes(chapters ?? []), [chapters])
  const groupingChosen = chapterGroupingPref === 'auto' ? groupingDefault : chapterGroupingPref === 'on'
  // Volumes follow chapter order, so sorting by release date keeps the table flat. Anime seasons
  // stay as badges and lines inside the volumes; only their folding waits for the flat view.
  const groupingBlockedBy = chapterSortedByRelease ? 'release' : null
  const groupingInList = groupingChosen && hasVolumes && groupingBlockedBy === null
  // The picks alone are a flat list: a closed volume would hide some of them again.
  const groupingActive = groupingInList && !picksShown
  const setChapterGrouping = (on: boolean) => {
    const next = on ? 'on' : 'off'
    setChapterGroupingPref(next)
    writeStored(CHAPTER_GROUPING_STORAGE_KEY, next)
  }

  // Preserve each VolumeGroup's object identity when its chapters didn't change, so toggling
  // Wanted on one chapter or collapsing one volume never re-renders the other 30+ volume headings.
  const prevVolumeGroupsRef = useRef(new Map<string, VolumeGroup>())
  const volumeGroups = useMemo(() => {
    if (!groupingActive) return [] as VolumeGroup[]
    const prev = prevVolumeGroupsRef.current
    const nextCache = new Map<string, VolumeGroup>()
    const groups = groupByVolume(visibleChapters, chapterSortDescending).map((group) => {
      const cached = prev.get(group.key)
      if (
        cached &&
        cached.volume === group.volume &&
        cached.chapters.length === group.chapters.length &&
        cached.chapters.every((c, i) => c === group.chapters[i])
      ) {
        nextCache.set(group.key, cached)
        return cached
      }
      nextCache.set(group.key, group)
      return group
    })
    prevVolumeGroupsRef.current = nextCache
    return groups
  }, [visibleChapters, groupingActive, chapterSortDescending])

  // Per-volume progress and queue slices with referential reuse: marking Chapter 1 read only
  // changes Volume 1's map reference, leaving all other memoized ChapterVolumeRow headers untouched.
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
          if (cached.get(c.id) !== cur) {
            same = false
            break
          }
        }
        if (same && cached.size !== count) same = false
      }
      if (same && cached) {
        nextCache.set(group.key, cached)
      } else {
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
          if (cached.get(c.id) !== cur) {
            same = false
            break
          }
        }
        if (same && cached.size !== count) same = false
      }
      if (same && cached) {
        nextCache.set(group.key, cached)
      } else {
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

  /**
   * The table's rows, with folded spans collapsed to one summary row each.
   *
   * Everything downstream — shift-ranges, the lane cells below — works over this rather than the
   * raw list, so what the table shows is what the toolbar acts on. A span with no visible chapter
   * under the active filter contributes nothing at all: no lane cell, no summary row.
   */
  const renderedRows = useMemo(() => {
    if (groupingActive) {
      const rows: RenderedRow[] = []
      const volumeKeys: string[] = []
      for (const group of volumeGroups) {
        const collapsed = collapsedVolumes.has(group.key)
        volumeKeys.push(group.key)
        rows.push({ kind: 'volume', key: `volume:${group.key}`, group, collapsed })
        if (!collapsed) {
          for (const chapter of group.chapters) {
            rows.push({ kind: 'chapter', key: `chapter:${chapter.id}`, chapter })
          }
        }
      }
      return { rows, volumeKeys }
    }

    const visibleSpans = animeSpans
        .map((span) => ({
          span,
          rows: visibleChapters.filter(
              (c) => c.number !== null && c.number >= span.from && c.number <= span.to,
          ),
        }))
        .filter((s) => s.rows.length > 0)

    const foldedNow = picksShown ? [] : visibleSpans.filter((s) => foldedSpans.has(s.span.key))
    const emitted = new Set<string>()
    const swallowed = new Set<number>()
    for (const { rows } of foldedNow) {
      for (const c of rows) swallowed.add(c.id)
    }

    const out: RenderedRow[] = []
    for (const c of visibleChapters) {
      if (swallowed.has(c.id)) {
        // The first row a fold swallows is where its summary goes. An inner span nested inside an
        // already-folded one never gets there, so it collapses into the outer summary rather than
        // producing a second row for chapters that are already gone.
        const owner = foldedNow.find((s) => s.rows.some((r) => r.id === c.id))
        if (owner && !emitted.has(owner.span.key)) {
          emitted.add(owner.span.key)
          out.push({ kind: 'span', key: `span:${owner.span.key}`, span: owner.span, rows: owner.rows })
        }
        continue
      }
      out.push({ kind: 'chapter', key: `chapter:${c.id}`, chapter: c })
    }

    return { rows: out, volumeKeys: NO_VOLUME_KEYS }
  }, [visibleChapters, animeSpans, foldedSpans, groupingActive, volumeGroups, collapsedVolumes, picksShown])

  /**
   * What the list shows on all of its pages, which is what "All" picks. A closed volume hides its
   * chapters; a folded season's row stands in for them.
   */
  const listedChapters = useMemo(() => {
    if (!selectMode || !groupingInList || collapsedVolumes.size === 0) return filteredChapters
    const closed = new Set<number>()
    for (const group of groupByVolume(filteredChapters, chapterSortDescending)) {
      if (collapsedVolumes.has(group.key)) for (const c of group.chapters) closed.add(c.id)
    }
    return filteredChapters.filter((c) => !closed.has(c.id))
  }, [selectMode, groupingInList, collapsedVolumes, filteredChapters, chapterSortDescending])
  const hiddenIds = useMemo(
      () => (selected.size === 0 ? [] : hiddenPicks(selected, new Set(listedChapters.map((c) => c.id)))),
      [selected, listedChapters],
  )
  const hiddenCount = hiddenIds.length
  if (showPicks && (!selectMode || hiddenCount === 0)) setShowPicks(false)

  // Only a chapter that no longer exists is no pick any more. Hidden ones stay, and the bar counts them.
  useEffect(() => {
    if (!chapters) return
    const existing = new Set(chapters.map((c) => c.id))
    setSelected((s) => dropGone(s, existing))
  }, [chapters])

  /**
   * Highest chapter number the reader has finished, for the marker on the coverage bar. The DTO's
   * readChapterCount is a count of downloaded chapters below the high-water mark, which is not a
   * chapter number and drifts from one as soon as the library has gaps.
   */
  const highestReadChapter = useMemo(() => {
    if (chapters === undefined) return chapterSummary?.highestReadChapter ?? null
    let max: number | null = null
    for (const c of chapters) {
      if (c.number === null || !readStateFor(c).read) continue
      if (max === null || c.number > max) max = c.number
    }
    return max
  }, [chapters, readStateFor, chapterSummary?.highestReadChapter])

  /** The row to bring into view, from the chapter map or a cleared search. */
  const [revealChapter, setRevealChapter] = useState<{ id: number | null; phase: 'find' | 'scroll'; keepFocus?: boolean } | null>(null)

  const chapterPageSize =
      chapterPageSizePreference === 'all'
          ? Math.max(1, renderedRows.rows.length)
          : Number(chapterPageSizePreference)
  /**
   * The rows split into pages. A grouped table never ends a page on a volume header whose chapters
   * start the next one, and a page that opens inside a volume repeats that volume's header, so every
   * page reads on its own.
   */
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
        const chapters =
            row.kind === 'chapter' ? [row.chapter] : row.kind === 'span' ? row.rows : row.collapsed ? row.group.chapters : []
        return chapters.flatMap((chapter) => (chapter.number === null ? [] : [chapter.number]))
      })

      if (numbers.length === 0) {
        const end = offset
        return t`Items ${start}–${end}`
      }
      const first = Math.min(...numbers)
      const last = Math.max(...numbers)
      return first === last ? String(first) : `${first}–${last}`
    })
  }, [chapterPages, chapterPageCount, t, i18n.locale])
  const readingStarted = readTracking && ((series?.progressRead ?? series?.readChapterCount ?? 0) > 0 || (continueAt?.page ?? 0) > 0)
  const openingId = opening
      ? opening.chapterId
      : openingChapter({
          next: continueAt?.chapterId ?? null,
          started: readingStarted,
          named: revealChapter !== null,
          restored: cameBack && arrivedOnChapters,
        })
  const chapterPage = useMemo(() => openPage(chosenPage, chapterPages, openingId), [chosenPage, chapterPages, openingId])
  // Settled once the rows are there, so reading on somewhere else doesn't turn the page under the reader.
  const openingKnown = tab === 'chapters' && chapters !== undefined && series !== undefined && continueKnown && revealChapter === null
  useEffect(() => {
    if (openingKnown && opening === null) setOpening({ chapterId: openingId })
  }, [openingKnown, opening, openingId])
  // From the first touch the page on show is the reader's own, and only they turn it.
  const holdChapterPage = () => {
    if (chapters !== undefined && chosenPage === null) setChapterPage(chapterPage)
  }
  const currentChapterPage = Math.min(chapterPage, chapterPageCount)
  // Not while a search or the picks stand in for the list, which Back does not bring back.
  const pageToKeep = tab === 'chapters' && chapters !== undefined && chapterSearch === '' && !picksShown ? currentChapterPage : null
  useEffect(() => {
    if (pageToKeep !== null) keepChapterPage(pageToKeep)
  }, [pageToKeep, keepChapterPage])
  const pagedRows = chapterPages[currentChapterPage - 1] ?? NO_ROWS
  const shownRows = tab === 'chapters' ? pagedRows : NO_ROWS
  const layoutResetKey = `${chapterLayout}|${serializeHiddenColumns(hiddenChapterColumns)}`
  const tableWindowActive = shownRows.length > CHAPTER_WINDOW_THRESHOLD
  const offsetOfRef = useRef<(index: number) => number>(() => 0)
  const scheduleStickyRef = useRef<() => void>(() => {})
  const scheduleSpansRef = useRef<() => void>(() => {})
  const onTableWindowChange = useCallback(() => {
    scheduleStickyRef.current()
    scheduleSpansRef.current()
  }, [])

  // Every volume heading sticks at the same spot for the whole table, so the later one covers the
  // earlier ones. A heading whose counts wrapped is taller and would show under its successor, so
  // the covered ones are hidden while the successor is stuck. Focus that lands under the stuck
  // heading is scrolled clear of it: the browser counts it as on screen and wouldn't move.
  useEffect(() => {
    if (!chapterTable || !groupingActive) return
    let frame = 0
    let cachedStickAt: number | null = null
    const headings = () => [...chapterTable.querySelectorAll<HTMLElement>('tr.chapter-volume-row')]
    /** The heading pinned under the toolbar right now, if any: the last one at its sticky top. */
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
    const schedule = () => {
      if (frame === 0) frame = requestAnimationFrame(update)
    }
    scheduleStickyRef.current = schedule
    const onResize = () => {
      cachedStickAt = null
      schedule()
    }
    const revealFocus = (event: FocusEvent) => {
      const el = event.target
      if (!(el instanceof HTMLElement) || el.closest('tr.chapter-volume-row')) return
      const stuck = stuckHeading(headings())
      if (!stuck) return
      const overlap = stuck.getBoundingClientRect().bottom + 8 - el.getBoundingClientRect().top
      if (overlap <= 0) return
      let scroller: HTMLElement | null = el.parentElement
      while (scroller && !(/(auto|scroll)/.test(getComputedStyle(scroller).overflowY) && scroller.scrollHeight > scroller.clientHeight)) {
        scroller = scroller.parentElement
      }
      ;(scroller ?? document.scrollingElement ?? document.documentElement).scrollBy({ top: -overlap })
    }
    // Capture, because the page may scroll an inner element rather than the window.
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

  // The page a search started from, to go back to once it is cleared; null while none is typed.
  const pageBeforeSearch = useRef<number | null>(null)
  // The first view is where the table opens, and grouping is only known with the chapters: neither turns the page.
  const view = chapters === undefined ? null : `${chapterFilter}|${chapterSort}|${chapterPageSizePreference}|${groupingActive}`
  const lastView = useRef(view)
  useEffect(() => {
    if (view === null || view === lastView.current) return
    const opened = lastView.current === null
    lastView.current = view
    if (opened) return
    setChapterPage((page) => (page === null ? null : 1))
    if (pageBeforeSearch.current !== null) pageBeforeSearch.current = 1
    selectAnchor.current = null
  }, [view])

  /** The page and scroll the list had before it showed only the picks. */
  const listPlace = useRef<{ page: number; scroll: number } | null>(null)
  const picksWereShown = useRef(picksShown)
  const toggleShowPicks = () => {
    if (!showPicks) listPlace.current = { page: chapterPage, scroll: pageScrollTop() }
    selectAnchor.current = null
    setShowPicks(!showPicks)
  }
  // After the effect above, which goes to the first page when the grouping changes with this.
  useEffect(() => {
    if (picksWereShown.current === picksShown) return
    picksWereShown.current = picksShown
    const place = listPlace.current
    if (picksShown || !place) {
      setChapterPage(1)
      return
    }
    listPlace.current = null
    setChapterPage(place.page)
    let frame = 0
    let tries = 0
    // The rows of that page need a frame or two to be as tall as they were.
    const restore = () => {
      scrollPageTo(place.scroll)
      if (++tries < 12 && Math.abs(pageScrollTop() - place.scroll) > 2) frame = requestAnimationFrame(restore)
    }
    frame = requestAnimationFrame(restore)
    return () => cancelAnimationFrame(frame)
  }, [picksShown])

  // Held by its previous value rather than by the ref above, so an effect run twice changes nothing.
  const lastSearch = useRef('')
  useEffect(() => {
    if (chapterSearch === lastSearch.current) return
    const started = lastSearch.current === ''
    lastSearch.current = chapterSearch
    selectAnchor.current = null
    if (chapterSearch !== '') {
      if (started) pageBeforeSearch.current = chapterPage
      setChapterPage(1)
      return
    }
    setChapterPage(pageBeforeSearch.current ?? 1)
    pageBeforeSearch.current = null
    // One chapter found is the one looked for: it stays in view, on whichever page it belongs to.
    const found = renderedRows.rows.filter((r) => r.kind === 'chapter')
    if (found.length === 1) setRevealChapter((current) => current ?? { id: found[0].chapter.id, phase: 'find', keepFocus: true })
  }, [chapterSearch, chapterPage, renderedRows])

  useEffect(() => {
    // The rows follow the deferred search, so a page count from before the clear says nothing.
    if (deferredChapterSearch !== chapterSearch || chapterRowsLoading) return
    if (chapterPage > chapterPageCount) setChapterPage(chapterPageCount)
  }, [chapterPage, chapterPageCount, chapterSearch, deferredChapterSearch, chapterRowsLoading])

  /**
   * "Show in Chapters" from the chapter map: the Chapters tab, at that chapter's row. A filter or a
   * search hiding the row is cleared for this visit (the remembered filter is kept), and a folded
   * season or collapsed volume holding it opens. Null just opens the tab, for a chapter no source has.
   */
  const showChapterInTable = (chapterId: number | null) => {
    changeTab('chapters')
    setRevealChapter({ id: chapterId, phase: 'find' })
  }
  useEffect(() => {
    if (!revealChapter || revealChapter.phase !== 'find' || tab !== 'chapters' || chapters === undefined) return
    // The rows follow the deferred search: a search just cleared has not reached them yet.
    if (deferredChapterSearch !== chapterSearch) return
    const id = revealChapter.id
    if (id === null) {
      setRevealChapter(null)
      chapterTable?.scrollIntoView({ behavior: scrollBehavior(), block: 'start' })
      return
    }
    const rows = renderedRows.rows
    const key = `chapter:${id}`
    if (!rows.some((r) => r.key === key)) {
      const volume = rows.find((r) => r.kind === 'volume' && r.collapsed && r.group.chapters.some((c) => c.id === id))
      if (volume?.kind === 'volume') return toggleVolume(volume.group.key)
      const span = rows.find((r) => r.kind === 'span' && r.rows.some((c) => c.id === id))
      if (span?.kind === 'span') return toggleSpanFold(span.span.key)
      if (chapterFilter !== 'all' || chapterSearch !== '') {
        setChapterFilterPreference('all')
        setChapterSearch('')
        return
      }
      setRevealChapter(null)
      return
    }
    const page = chapterPages.findIndex((rowsOnPage) => rowsOnPage.some((r) => r.key === key))
    if (page >= 0) setChapterPage(page + 1)
    setRevealChapter({ ...revealChapter, phase: 'scroll' })
  }, [revealChapter, tab, chapters, renderedRows, chapterPages, chapterFilter, chapterSearch, deferredChapterSearch, toggleVolume, toggleSpanFold, chapterTable])
  useEffect(() => {
    if (!revealChapter || revealChapter.phase !== 'scroll' || !chapterTbody) return
    const index = shownRows.findIndex((r) => r.key === `chapter:${revealChapter.id}`)
    if (index < 0) return
    const { keepFocus } = revealChapter
    setRevealChapter(null)
    // A windowed table may not have the row mounted yet: scroll to where it will be first.
    if (tableWindowActive) {
      const top = chapterTbody.getBoundingClientRect().top + pageScrollTop() + offsetOfRef.current(index)
      scrollPageTo(Math.max(0, top - pageViewportHeight() / 3))
    }
    requestAnimationFrame(() =>
      requestAnimationFrame(() => {
        const row = chapterTbody.querySelector<HTMLElement>(`tr[data-row-idx="${index}"]`)
        if (!row) return
        row.scrollIntoView({ behavior: scrollBehavior(), block: 'center' })
        if (!keepFocus) row.querySelector<HTMLElement>('a[href], button')?.focus({ preventScroll: true })
        row.setAttribute('data-found', '')
        window.setTimeout(() => row.removeAttribute('data-found'), pacedMs(DUR.highlight))
      }),
    )
  }, [revealChapter, shownRows, chapterTbody, tableWindowActive])

  /** One entry per displayed row; a folded span is a single step carrying every chapter it hides. */
  const rangeUnits = useMemo(
      () =>
          shownRows.map((r) =>
              r.kind === 'chapter'
                  ? { ids: [r.chapter.id] }
                  : r.kind === 'span'
                      ? { ids: r.rows.map((c) => c.id) }
                      // An open header is just a divider in a range. A folded one stands in for
                      // the chapters it hides, like a folded season.
                      : { ids: r.collapsed ? r.group.chapters.map((c) => c.id) : [] },
          ),
      [shownRows],
  )

  /**
   * Measures where each un-folded season's line should run: from just under its start badge down to
   * just above its end badge.
   *
   * This is deliberately an overlay measured from the DOM rather than anything woven into the
   * table. Every in-table approach tried before distorted the rows it crossed — a merged `rowSpan`
   * cell broke the row heights and the read-state tint at its boundaries, and per-cell borders and
   * box-shadows are per-row segments that can't be made to read as one continuous line. An absolute
   * overlay in a `position: relative` wrapper touches no table geometry at all.
   *
   * Positions are rect differences against that wrapper, so page scroll cancels out; the
   * ResizeObserver catches row-height changes and the scroll listener catches the table's own
   * horizontal scroll, which does move the Chapter column under the line.
   */
  // Reset reserved marker width only when the series' anime markers change, so scrolling markers
  // out of a windowed slice never collapses the reserved column padding.
  useEffect(() => {
    setMarkerSlot(0)
  }, [animeSpans])

  useLayoutEffect(() => {
    const wrap = chapterTable
    if (!wrap) return
    if (animeSpans.length === 0) {
      setSpanLines((current) => (current.length === 0 ? current : []))
      return
    }

    let frame = 0
    const measure = () => {
      frame = 0
      // A column drag moves the lines itself and re-measures once it lets go.
      if (document.body.classList.contains('column-resizing')) return
      const wrapRect = wrap.getBoundingClientRect()
      // Laid out but not yet painted (a hidden tab, a tab being restored). Every rect would read
      // zero and every span would fail the length test below, silently wiping the lines.
      if (wrapRect.height === 0) return

      // Widest marker group in the mounted rows, kept monotonic while scrolling a windowed table.
      let slot = Math.max(24, markerSlot)
      for (const group of wrap.querySelectorAll<HTMLElement>('.chapter-span-markers')) {
        slot = Math.max(slot, group.offsetWidth)
      }
      setMarkerSlot((current) => (current >= slot ? current : slot))

      const next: typeof spanLines = []
      // Grouped by volume, a season's line stops at each volume heading and picks up again under it,
      // so the rows are split into runs at the headings and every run gets its own piece of line.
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
        // An off-page end continues the line; an inferred end is not an actual boundary.
        if (span.openEnded || (!groupingActive && foldedSpans.has(span.key))) continue
        const startBadge = markerRefs.current.get(`${span.key}:start`)
        const endBadge = markerRefs.current.get(`${span.key}:end`)
        for (const [run, runCells] of runs.entries()) {
          const cells = runCells.filter((cell) => {
            const number = Number(cell.dataset.chapterNumber)
            return number >= span.from && number <= span.to
          })
          if (cells.length === 0) continue
          const inRun = (el: HTMLElement | undefined) => (el && cells.some((cell) => cell.contains(el)) ? el : undefined)
          const startEl = inRun(startBadge)
          const endEl = inRun(endBadge)
          // Sorted descending, the end badge is the one on top.
          const topEl = chapterSortDescending ? endEl : startEl
          const bottomEl = chapterSortDescending ? startEl : endEl
          // Clip to the visible run, below the table header. Either badge can be on another
          // page (or hidden by a filter), including both on a middle page of a long season.
          const top = topEl
              ? topEl.getBoundingClientRect().bottom - wrapRect.top + 2
              : cells[0].getBoundingClientRect().top - wrapRect.top
          const bottom = bottomEl
              ? bottomEl.getBoundingClientRect().top - wrapRect.top - 2
              : cells[cells.length - 1].getBoundingClientRect().bottom - wrapRect.top
          if (bottom - top < 4) continue

          // Centred on the marker's *slot*, not on the badge inside it. Continuation runs with no
          // badge derive the same x directly from the cell's trailing edge (inset-inline-end: 8px).
          const anchor = startEl ?? endEl
          const holder = anchor?.closest('.chapter-span-markers')
          const left = holder
              ? (() => {
                  const holderRect = holder.getBoundingClientRect()
                  return holderRect.left - wrapRect.left + holderRect.width / 2
                })()
              : (() => {
                  const cellRect = cells[0].getBoundingClientRect()
                  return cellRect.right - wrapRect.left - 8 - slot / 2
                })()

          next.push({
            key: `${span.key}:${run}`,
            spanKey: span.key,
            label: span.label,
            top,
            height: bottom - top,
            left,
            openStart: !topEl,
            openEnded: !bottomEl,
          })
        }
      }

      // Same-value bail-out: this runs from a ResizeObserver, and setting state that re-renders
      // into an observed subtree is how those turn into loops.
      setSpanLines((current) =>
          current.length === next.length &&
          current.every((c, i) =>
              c.key === next[i].key && c.label === next[i].label && c.top === next[i].top &&
              c.height === next[i].height && c.left === next[i].left &&
              c.openStart === next[i].openStart && c.openEnded === next[i].openEnded,
          )
              ? current
              : next,
      )
    }

    const schedule = () => {
      if (frame === 0) frame = requestAnimationFrame(measure)
    }
    scheduleSpansRef.current = schedule
    schedule()

    const observer = new ResizeObserver(schedule)
    observer.observe(wrap)
    // The table too, not just the wrapper: a column growing to fit its content is a layout change
    // the lines depend on, and it leaves the wrapper's own box untouched.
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

  const setChaptersState = useSetChaptersState(seriesId)
  const restoreChaptersState = useRestoreChaptersState(seriesId)

  /**
   * Applies a read state to a set of chapters and reports what happened. Shared by the selection bar
   * and the row menus so they can't drift on which queries get invalidated. On more than one chapter
   * the toast offers Undo, which puts back the rows as the server found them.
   */
  const applyReadState = (chapterIds: number[], state: ChapterReadState) => {
    if (chapterIds.length === 0) return
    // `mutate` only answers for the last of two calls, and the first one's Undo would never show.
    setChaptersState.mutateAsync({ chapterIds, state }).then(
        ({ updated, before }) => {
          const message =
              state === 'watched'
                  ? plural(updated, { one: 'Marked watched: # chapter', other: 'Marked watched: # chapters' })
                  : state === 'read'
                      ? plural(updated, { one: 'Marked read: # chapter', other: 'Marked read: # chapters' })
                      : plural(updated, { one: 'Marked unread: # chapter', other: 'Marked unread: # chapters' })
          if (chapterIds.length > 1 && before.length > 0) {
            notifications.undo({
              autoClose: 8000,
              name: series?.displayTitle,
              cover: series?.coverUrl,
              did: message,
              onUndo: () => restoreChaptersState.mutateAsync(before),
            })
          } else notify.ok(message)
        },
        () => {}, // the global handler has said why
    )
  }

  /**
   * Sets Wanted across a set of chapters. Shared by the select-mode toolbar's Want/Don't want and
   * the folded-span switch, so the two can't drift on wording or on what gets invalidated.
   */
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

  // The rows are memoized, so everything they call goes through these stable objects: a handler
  // that changed identity every render would re-render all of them on any state change at all.
  const chapterRowActions = useStableActions<ChapterRowActions>({
    clickRow: clickChapterRow,
    toggleWanted: (chapterId, wanted) => toggleWanted.mutate({ chapterId, wanted }),
    setRead: (chapterId, read) => setRead.mutate({ chapterId, read }),
    link: (chapterId) => setLinkChapterIds([chapterId]),
    download: (chapterId, chapterLbl) => {
      if (downloadingChapterIds.has(chapterId)) return
      setDownloadingChapterIds((prev) => {
        const next = new Set(prev)
        next.add(chapterId)
        return next
      })
      // `mutateAsync` resolves per call so overlapping single-chapter downloads each fire their
      // own toast and clear their own spinner (TanStack Query only runs `mutate` callbacks for the latest).
      void search
        .mutateAsync(chapterId)
        .then(() => notify.ok(staticT`Queued ${chapterLbl}`))
        .catch(() => {})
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
        onSuccess: (result) => {
          setUpgradeNowResult(result)
          setUpgradeNowModalOpen(true)
        },
        onError: (error) => {
          notify.err(
              error instanceof ApiError && error.status === 409
                  ? staticT`A scan is already running`
                  : staticT`Couldn't run the scan`,
          )
        },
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
    unreadUpTo: (chapterId) =>
      chaptersUpTo(chapters ?? [], chapterId)
        .filter((c) => c.hasFile && !readStateFor(c).read)
        .map((c) => c.id),
    markRead: (chapterIds) => applyReadState(chapterIds, 'read'),
    toggleSpanFold,
    setMarkerRef,
  })
  const spanRowActions = useStableActions<ChapterSpanRowActions>({
    applyWanted,
    applyReadState,
    selectChapters,
    togglePicks,
    toggleSpanFold,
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
    selectChapters,
    togglePicks,
    toggleVolume,
  })

  const nextChapter = useMemo(
      () => {
        if (chapters) {
          const next = chapters.find((c) => c.id === continueAt?.chapterId) ?? null
          return next ? chapterLabel(next) : null
        }
        const summaryNext = chapterSummary?.nextChapter
        if (summaryNext && summaryNext.id === continueAt?.chapterId) {
          return chapterLabel(summaryNext as ChapterDto)
        }
        return null
      },
      // `continueAt` resolves after `chapters` on a cold load, so without it in the deps the button
      // renders without its chapter number until something else changes the chapter list's identity.
      [chapters, chapterSummary?.nextChapter, continueAt?.chapterId, i18n.locale]
  )
  // Folds in this order until the row fits: Search releases to its icon, "Download 9 wanted" to
  // "9 wanted", the Read button to its chapter, then the download count alone. Each folded label
  // keeps its full name as a tooltip and accessible name.
  const actionRow = useRef<HTMLDivElement>(null)
  const tabRow = useRef<HTMLDivElement>(null)
  const tabStage = useRef<HTMLDivElement>(null)
  const downloadName = missingWanted > 0 ? t`Download ${missingWanted} wanted` : t`Download all wanted`
  const fold = useRowFold(
    actionRow,
    4,
    `${nextChapter}|${continueAt?.page ?? -1}|${missingWanted}|${allWantedOnDisk}|${lastPages.available}|${i18n.locale}`,
    heroBeside,
  )

  // Arrived by a dice roll: offer another. Local state so a tab switch, which drops router state,
  // does not take the pill with it.
  const location = useLocation()
  const arrivedLucky = Boolean((location.state as { lucky?: boolean } | null)?.lucky)
  const [lucky, setLucky] = useState(arrivedLucky)
  const { data: library } = useSeries(lucky)
  const luckyPool = useMemo(
    () =>
      activeSeries(library ?? [])
        .filter((s) => s.id !== seriesId && isUnfinished(s))
        .map((s) => ({ key: String(s.id), title: s.displayTitle, coverUrl: s.coverUrl })),
    [library, seriesId],
  )
  const luckyPill = lucky ? (
    <LuckyButton
      variant="pill"
      candidates={luckyPool}
      onPick={(next) => {
        navigate(`/series/${next}`, { state: { lucky: true }, replace: true })
      }}
      onDismiss={() => {
        setLucky(false)
        navigate({ pathname: location.pathname, search: location.search }, { replace: true, state: null })
      }}
    />
  ) : null

  const filterCounts = useMemo(() => {
    if (!chapters) {
      return {
        wanted: 0,
        missing: 0,
        fileMissing: chapterSummary?.fileMissingCount ?? 0,
        downloaded: 0,
        unread: 0,
        specials: 0,
        main: 0,
        read: 0,
        cutoffUnmet: 0,
        skipped: 0,
        delisted: 0,
        delistedWithFileIds: chapterSummary?.delistedWithFileIds ?? NO_CHAPTER_IDS,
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
    return {
      wanted,
      missing,
      fileMissing,
      downloaded,
      unread,
      specials,
      main,
      read,
      cutoffUnmet,
      skipped,
      delisted,
      delistedWithFileIds,
    }
  }, [chapters, filters, chapterSummary?.fileMissingCount, chapterSummary?.delistedWithFileIds])

  if (isLoading) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial" className="series-page" data-page-bar>
          <SeriesHeroSkeleton />
          {luckyPill}
        </SurfaceFrame>
    )
  }

  // Offline the series is not gone, this device just holds no copy of its page.
  if (!series && isOfflineUnavailable(seriesError)) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
              art="offline"
              headingOrder={1}
              title={t`Not available offline`}
              description={t`This series isn't saved on this device. It opens again as soon as Maki can reach the server.`}
              actionLabel={t`Back to library`}
              actionTo="/library"
              actionIcon={<IconArrowLeft size={16} />}
          />
        </SurfaceFrame>
    )
  }

  if (!series) {
    return (
        <SurfaceFrame width="full" pageStyle="editorial">
          <EmptyState
              art="missing"
              headingOrder={1}
              code={`#${id}`}
              title={t`Series not found`}
              actionLabel={t`Back to library`}
              actionTo="/library"
              actionIcon={<IconArrowLeft size={16} />}
              secondaryActionLabel={can('AddSeries') ? t`Search MangaBaka` : undefined}
              secondaryActionTo="/add"
              secondaryActionIcon={<IconSearch size={16} />}
          />
        </SurfaceFrame>
    )
  }

  const status = seriesStatusVisual(series.status)
  const contentRating = contentRatingVisual(series.contentRating)
  const altTitles = readableTitles(series.altTitles ?? [], i18n.locale)
  const releaseSearchTitles = [
    series.title,
    ...otherTitles(altTitles, series.originalTitle, series.title).map((x) => x.title),
  ].slice(0, 6)
  const synopsis = splitSynopsis(cleanSynopsis(series.overview))
  const seriesTagNames = providerTags.length > 0 ? providerTags.map((tag) => tag.name) : series.metadataTags
  const synopsisSource = synopsis.source
  const synopsisExtras = (synopsis.notes.length > 0 || synopsisSource) && (
      <div className="series-synopsis-extras">
        {synopsis.notes.length > 0 && (
            <ul className="series-synopsis-notes">
              {synopsis.notes.map((note, i) => <li key={i}>{note}</li>)}
            </ul>
        )}
        {synopsisSource && (
            <Text size="xs" c="var(--ink-4)">
              <Trans>Source: {synopsisSource}</Trans>
            </Text>
        )}
      </div>
  )
  const seriesTitle = series.title
  const scanSeriesForUpgrades = () =>
    runUpgradeScan.mutate(seriesId, {
      onSuccess: () => {
        notify.ok(staticT`Scan started`)
      },
      onError: (error) => {
        notify.err(
            error instanceof ApiError && error.status === 409
                ? staticT`A scan is already running`
                : staticT`Couldn't start the scan`,
        )
      },
    })
  const searchSeriesVolumes = () =>
    runVolumeSearch.mutate(seriesId, {
      onSuccess: (result) => {
        notify.ok(isVolumeSearchStarted(result) ? staticT`Volume search started` : volumeSearchResultText(renderLabel, result))
      },
      onError: (error) => {
        notify.err(
            error instanceof ApiError && error.status === 409
                ? staticT`A scan is already running`
                : staticT`Couldn't start the volume search`,
        )
      },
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
  if (delistedWithFileIds.length > 0 && delistedWithFileIds.join() !== alertDelistedIds.join()) {
    setAlertDelistedIds(delistedWithFileIds)
  }
  const selectionHasDelisted = selected.size > 0 && (chapters ?? []).some((c) => c.delistedAt && selected.has(c.id))
  const selectedCount = selected.size
  const notesChapter = notesPanel ? chapters?.find((c) => c.id === notesPanel.chapterId) : undefined
  const notesChapterRead = notesChapter ? readStateFor(notesChapter) : null
  const visibleAllCount = visibleChapters.length
  const currentPageLabel = chapterPageLabels[currentChapterPage - 1]
  const chapterFilterTips: Record<string, string> = {
    wanted: t`Chapters with Wanted switched on, downloaded or not.`,
    missing: t`Chapters with no file on disk, leaving out files that were deleted on purpose.`,
    fileMissing: t`Chapters whose file the last health scan couldn't find on disk.`,
  }
  const chapterFilterData = offeredFilters(
      [
        { value: 'wanted', label: t`Wanted`, count: wantedFilterCount },
        { value: 'missing', label: t`Not downloaded`, count: missingFilterCount },
        { value: 'fileMissing', label: t`File missing`, count: fileMissingFilterCount },
        { value: 'delisted', label: t`Delisted`, count: delistedFilterCount },
        { value: 'downloaded', label: t`Downloaded`, count: downloadedFilterCount },
        // Read state comes from its own query; until it lands every chapter would count as unread.
        ...(readTracking
            ? [{ value: 'unread', label: t`Unread`, count: progress.obtained > 0 && !progressRows ? undefined : unreadFilterCount }]
            : []),
        ...(hasSpecials ? [{ value: 'main', label: t`Main`, count: mainFilterCount }] : []),
        { value: 'specials', label: t`Specials`, count: specialsFilterCount },
        { value: 'cutoffUnmet', label: t`Cutoff unmet`, count: cutoffUnmetFilterCount },
        ...(readTracking ? [{ value: 'skipped', label: t`Skipped`, count: skippedFilterCount }] : []),
      ],
      chapterFilter,
  ).map((o) => ({ ...o, tip: chapterFilterTips[o.value] }))
  const chaptersNarrowed = chapterFilter !== 'all' || deferredChapterSearch.trim() !== ''
  const chapterSortLabel = chapterSortedByRelease
      ? chapterSortDescending ? t`Newest release first` : t`Oldest release first`
      : chapterSortDescending ? t`Newest first` : t`Oldest first`
  const { total: chaptersCounted } = progress
  // The tab counts every listed chapter and this the ones wanted or already here, so where they
  // differ the heading says both. As on the hero's bar, "wanted" only when every one of them is.
  const countedText = formatNumber(chaptersCounted)
  const listedText = formatNumber(series.knownChapterCount)
  const chaptersHeading =
      series.knownChapterCount <= chaptersCounted
        ? chaptersCounted
        : wantedFilterCount >= chaptersCounted
          ? t`${countedText} of ${listedText} wanted`
          : t`${countedText} of ${listedText}`
  // Nothing left to read here, by the reader's own rule, so no time to finish either: the estimate
  // counts on to the series' full length.
  const readable = series.progressReadable ?? 0
  const stillWanted =
      chapters !== undefined
        ? chapters.filter((c) => c.wanted && !c.hasFile && !c.fileRemovedAt).length
        : (chapterSummary?.totalMissingWanted ?? 0)
  const caughtUp = readable > 0 && caughtUpHere(readable - (series.progressRead ?? 0), readable, readable + stillWanted)
  const readTimeEstimate = caughtUp ? null : (series.readTimeEstimate ?? null)
  // The server counts a chapter whose file vanished from disk as obtained; the heading sits next to
  // the "no file on disk" count, so it leaves those out.
  const chaptersHave = Math.max(0, progress.have - fileMissingFilterCount)
  const readInTotal = readFilterCount
  const wantedColumnTip = t`Switch on for chapters you want. They count toward the series total and can be downloaded. Chapters you already have count either way.`
  const chapterView: ComponentProps<typeof ChapterViewMenu> = {
    sortKey: chapterSortedByRelease ? 'released' : 'number',
    onSortKey: chooseChapterSortKey,
    hidden: hiddenChapterColumns,
    onToggleColumn: toggleChapterColumn,
    grouping: {
      checked: groupingChosen && hasVolumes,
      blockedBy: hasVolumes ? groupingBlockedBy : 'none',
      onChange: setChapterGrouping,
      active: groupingActive,
      onCollapseAll: () => setCollapsedVolumes(new Set(renderedRows.volumeKeys)),
      onExpandAll: () => setCollapsedVolumes(new Set()),
    },
  }
  const toggleSelectMode = () => (selectMode ? exitSelectMode() : setSelectMode(true))
  const chaptersAwaited = !chapters && !chaptersFailed && (series?.knownChapterCount ?? 0) > 0
  const shownChaptersText = formatNumber(visibleAllCount)
  const allChaptersText = formatNumber(chapters?.length ?? 0)
  const nextRow = chapters?.find((c) => c.id === continueAt?.chapterId)
  const nextPlace = placeOfChapter(chapterPages, nextRow?.id ?? null)
  const nextNumber = nextRow && !nextRow.isOneShot && nextRow.number !== null ? formatDecimal(nextRow.number) : null
  const nextLabel = nextRow ? chapterLabel(nextRow) : ''

  const queuedWithVolumes = ({ queued, volumes }: QueuedDownloads) =>
      queued > 0
          ? staticT`Queued ${plural(volumes, { one: '# volume', other: '# volumes' })} and ${plural(queued, { one: '# chapter', other: '# chapters' })}`
          : plural(volumes, { one: 'Queued # volume', other: 'Queued # volumes' })

  const queueNext = (count: number) => {
    downloadNext.mutate(
        { seriesId, count },
        {
          onSuccess: (r) => {
            setNextCountOpen(false)
            if (r.volumes > 0) notify.ok(queuedWithVolumes(r))
            else if (r.queued > 0) notify.ok(plural(r.queued, { one: 'Queued # chapter', other: 'Queued # chapters' }))
            else notify.info(staticT`Nothing left to queue. Every wanted chapter is on disk or already queued.`)
          },
        },
    )
  }

  const queueAllWanted = () =>
      searchMissing.mutate(seriesId, {
        onSuccess: (r) =>
            notify.ok(
                r.volumes > 0
                    ? queuedWithVolumes(r)
                    : plural(r.queued, { one: 'Queued # missing chapter', other: 'Queued # missing chapters' }),
            ),
      })

  const requestQueueAllWanted = () => {
    // A pending volume release may bring these chapters in one download, so say so before the sources go.
    if (missingWanted >= LARGE_WANTED_DOWNLOAD_THRESHOLD || (canDownload && pendingProposal)) {
      setDownloadAllConfirmOpen(true)
      return
    }
    queueAllWanted()
  }

  const submitRating = (value: number | null) => {
    if (!series) return
    rateSeries.rate(series, value, (soFar, undo) => {
      const rating = value === null ? null : formatRating(value)
      const message =
          rating === null
              ? staticT`Rating cleared`
              : soFar ? staticT`Rated ${rating}/10 so far` : staticT`Rated ${rating}/10`
      // One rating toast at a time: an older one's Undo would put back a score from before the newer pick.
      if (ratingToast.current) notifications.hide(ratingToast.current)
      if (!undo) {
        ratingToast.current = null
        notify.ok(message)
        return
      }
      ratingToast.current = notifications.undo({
        name: series.displayTitle,
        cover: series.coverUrl,
        did: message,
        onUndo: () => {
          ratingToast.current = null
          return undo()
        },
      })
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
            onSuccess: (result) => {
              const to = result.coveredTo
              notifications.show({ color: 'var(--ok)', message: <Trans>Marked ch. 1 to {to} watched</Trans> })
            },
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
            if (animeResume.resumeDownloaded && chapterId != null) {
              navigate(`/read/${chapterId}`)
            } else {
              changeTab('chapters')
              notify.info(staticT`Chapter ${resumeAt} is not downloaded yet`)
            }
          },
        },
    )
  }

  // Same shape as `ReadingCardMenu`'s remove: `mutateAsync` rather than `mutate` with callbacks,
  // since the callout unmounts as soon as the query invalidates and per-call callbacks would never
  // fire for a component that's gone.
  const dismissAnimeResume = async () => {
    try {
      await dismissAnimeResumeMutation.mutateAsync({})
    } catch (error) {
      notifications.show({ color: 'var(--danger)', message: errorText(error) })
      return
    }

    notifications.undo({
      autoClose: 8000,
      name: series?.displayTitle,
      cover: series?.coverUrl,
      did: staticT`Won't suggest resuming from this anime again`,
      onUndo: () => dismissAnimeResumeMutation.mutateAsync({ undo: true }),
    })
  }

  const closeRemoveChapters = () => {
    setDeleteChaptersModalOpen(false)
    setBinRefused(null)
  }

  const removeChapters = (permanent = false) =>
    deleteChapters.mutate(
      { chapterIds: [...selected], permanent },
      {
        onSuccess: (r) => {
          notify.ok(plural(r.deleted, { one: 'Removed # chapter', other: 'Removed # chapters' }))
          closeRemoveChapters()
          exitSelectMode()
        },
        onError: onBinRefused('chapters'),
      },
    )

  /** Whether a window that is done acted on the picks. One opened from a single row leaves them alone. */
  const wasOnPicks = (ids: number[] | null) =>
    selectMode && ids?.length === selected.size && ids.every((id) => selected.has(id))

  const closeDeleteFiles = () => {
    setDeleteFileIds(null)
    setBinRefused(null)
  }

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
          if (!wasOnPicks(deleteFileIds)) return
          if (r.failed === 0) exitSelectMode()
          else {
            // The server says how many it refused, not which: those are the picks that still have a file.
            void refetchChapters().then(({ data }) => {
              if (!data) return
              const onDisk = new Set(data.filter((c) => c.hasFile).map((c) => c.id))
              setSelected((s) => dropGone(s, onDisk))
            })
          }
        },
        onError: onBinRefused('files'),
      },
    )

  const removeSeries = (permanent = false) =>
    deleteSeries.mutate(
      { id: series.id, deleteFiles: deleteSeriesFiles, permanent },
      {
        onSuccess: (failedFiles) => {
          if (failedFiles > 0) notify.warn(filesLeftBehind(failedFiles))
          else notify.ok(staticT`Series removed`)
          navigate('/library')
        },
        onError: onBinRefused('series'),
      },
    )

  const openArchiveDialog = () => {
    setArchiveRemoveFiles(false)
    setLeavingRating(null)
    setBinRefused(null)
    setArchiveModalOpen(true)
  }

  const restoreArchived = (redownloadRemoved: boolean) =>
    restoreSeries.mutate(
      { id: series.id, redownloadRemoved },
      {
        onSuccess: (result) => {
          setRestoreModalOpen(false)
          showRestoreResult(result, redownloadRemoved)
        },
      },
    )

  // With every file gone there is a choice to make about fetching them again; otherwise nothing to ask.
  const restoreFromMenu = () =>
    series.chapterFileCount === 0 && series.removedChapterCount > 0 ? setRestoreModalOpen(true) : restoreArchived(false)

  const removeArchivedSeriesFiles = (permanent = false) =>
    removeArchivedFiles.mutate(
      { id: series.id, permanent },
      {
        onSuccess: ({ failed }) => {
          setRemoveFilesModalOpen(false)
          setBinRefused(null)
          if (failed > 0) notify.warn(filesNotRemoved(failed))
          else notify.ok(staticT`Files removed`)
        },
        onError: onBinRefused('archiveFiles'),
      },
    )

  const archived = series.archivedAt != null
  const archivedReason = archived ? t`Archived series are not checked against sources. Restore it first.` : null
  const archivedBy =
    archived && !singleUser && me != null && series.archivedByUserId === me.id ? (me.displayName ?? me.userName) : null

  // The everyday three first, everything else in the menu, and the destructive pair behind one red one.
  // All of them act on `selected`, hidden picks included.
  const chapterPrimaryActions: SelectionAction[] = [
    ...(canDownload
      ? [{
          key: 'download',
          label: t`Download`,
          icon: IconDownload,
          reason: archivedReason ?? undefined,
          loading: downloadChapters.isPending,
          onRun: () => {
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
          key: 'read',
          label: t`Mark read`,
          icon: IconEyeCheck,
          loading: setChaptersState.isPending && setChaptersState.variables?.state === 'read',
          onRun: () => applyReadState([...selected], 'read'),
        }]
      : []),
    ...(canEditMetadata
      ? [{
          key: 'want',
          label: t`Want`,
          icon: IconPlus,
          loading: setChaptersWanted.isPending && setChaptersWanted.variables?.wanted === true,
          onRun: () => applyWanted([...selected], true),
        }]
      : []),
  ]
  const chapterMoreGroups: SelectionAction[][] = [
    readTracking
      ? [
          {
            key: 'unread',
            label: t`Mark unread`,
            icon: IconEyeOff,
            loading: setChaptersState.isPending && setChaptersState.variables?.state === 'unread',
            onRun: () => applyReadState([...selected], 'unread'),
          },
          {
            key: 'watched',
            label: t`Mark watched`,
            icon: IconDeviceTv,
            loading: setChaptersState.isPending && setChaptersState.variables?.state === 'watched',
            onRun: () => applyReadState([...selected], 'watched'),
          },
        ]
      : [],
    canEditMetadata
      ? [
          {
            key: 'unwant',
            label: t`Don't want`,
            icon: IconMinus,
            loading: setChaptersWanted.isPending && setChaptersWanted.variables?.wanted === false,
            onRun: () => applyWanted([...selected], false),
          },
        ]
      : [],
    canEditMetadata && selectionHasDelisted
      ? [
          {
            key: 'keepDelisted',
            label: t`Keep delisted chapters`,
            icon: IconCircleCheck,
            loading: clearDelisted.isPending && keepingFrom === 'select',
            onRun: () => keepDelisted([...selected], 'select'),
          },
        ]
      : [],
    canEditMetadata
      ? [
          {
            key: 'edit',
            label: selected.size === 1 ? t`Edit chapter` : t`Renumber`,
            icon: IconPencil,
            onRun: () => setEditChapterIds([...selected]),
          },
          {
            key: 'link',
            label: t`Link to file`,
            icon: IconLink,
            onRun: () => setLinkChapterIds([...selected]),
          },
          {
            key: 'unlink',
            label: t`Unlink`,
            icon: IconLinkOff,
            loading: unlinkChapters.isPending,
            onRun: () =>
              unlinkChapters.mutate([...selected], {
                onSuccess: (r) => {
                  notify.ok(plural(r.unlinked, { one: 'Unlinked # chapter', other: 'Unlinked # chapters' }))
                  exitSelectMode()
                },
              }),
          },
        ]
      : [],
  ].filter((g) => g.length > 0)
  const selectionBusy =
    [...chapterPrimaryActions, ...chapterMoreGroups.flat()].some((a) => a.loading) ||
    deleteChapters.isPending ||
    deleteChapterFiles.isPending
  const pickable = picksShown ? visibleChapters : listedChapters
  const pickableIds = pickable.map((c) => c.id)
  const pickableSpecials = pickable.filter(isSpecial)
  // "Main" is everything that isn't a decimal-numbered special, so one-shots land there rather than in
  // neither, where the menu could never reach them.
  const pickableMain = pickable.filter((c) => !isSpecial(c))
  const pickChapters = (list: ChapterDto[]) => {
    selectAnchor.current = null
    setSelected((s) => addShown(s, list.map((c) => c.id)))
  }
  const allPicked = allShownPicked(selected, pickableIds)
  const mainCount = pickableMain.length
  const specialsCount = pickableSpecials.length
  const nameOfChapter = (id: number) => {
    const chapter = chapters?.find((c) => c.id === id)
    return chapter ? chapterLabel(chapter) : `#${id}`
  }
  const hiddenNames = hiddenIds.map(nameOfChapter)
  const hiddenDeleteFileNames = hiddenIds.filter((id) => deleteFileIds?.includes(id)).map(nameOfChapter)

  const showArchivedToast = (filesKept: boolean) => {
    const did = staticT({ message: 'Archived', context: 'series' })
    if (!filesKept) {
      notifications.show({ color: 'var(--ok)', autoClose: 4000, message: did })
      return
    }
    notifications.undo({
      autoClose: 8000,
      name: series.displayTitle,
      cover: series.coverUrl,
      did,
      onUndo: () => undoArchive.mutateAsync({ id: series.id }),
    })
  }

  const archiveCurrent = (permanent = false) =>
    archiveSeries.mutate(
      { id: series.id, removeFiles: archiveRemoveFiles, permanent },
      {
        onSuccess: ({ failed }) => {
          setArchiveModalOpen(false)
          setBinRefused(null)
          if (failed > 0) notify.warn(archivedFilesLeft(failed))
          else showArchivedToast(!archiveRemoveFiles)
          if (leavingRating != null) {
            saveLeavingRating.mutate(
              { seriesId: series.id, rating: leavingRating },
              { onError: () => notify.err(staticT`Archived, but your rating didn't save`) },
            )
          }
        },
        onError: onBinRefused('archive'),
      },
    )

  const prefetchChaptersTab = () => {
    void queryClient.prefetchQuery({
      queryKey: ['chapters', seriesId],
      queryFn: () => api<ChapterDto[]>(`/chapter?seriesId=${seriesId}`),
      staleTime: 60_000,
    })
    void queryClient.prefetchQuery({
      queryKey: ['reader-progress', seriesId],
      queryFn: () => api(`/reader/series/${seriesId}/progress`),
      staleTime: 60_000,
    })
    void queryClient.prefetchQuery({
      queryKey: noteCountsKey(seriesId),
      queryFn: () => api(`/series/${seriesId}/notes/counts`),
      staleTime: 60_000,
    })
  }

  const readName =
    continueAt && continueAt.page > 0
      ? nextChapter
        ? t`Continue reading ${nextChapter}`
        : t`Continue reading`
      : nextChapter
        ? t`Read ${nextChapter}`
        : t({ message: 'Read', context: 'open to read' })
  const readOfDownloaded = progress.read === null ? null : Math.min(progress.read, progress.readable)

  return (
    <SurfaceFrame width="full" pageStyle="editorial" className="series-page" data-page-bar>
      <Tabs
          className="series-detail-surface"
          data-tab={tab}
          value={tab}
          onChange={changeTab}
          variant="unstyled"
          // Unmounted rather than hidden: the chapter table's season overlay measures real DOM rects,
          // and a laid-out-but-unpainted table reads every one of them as zero.
          keepMounted={false}
          classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab', panel: 'series-body' }}
      >
        <SeriesHero
            series={series}
            actionsRef={actionRow}
            bundlePending={pageBundlePending}
            map={{ continueAt: continueAt ?? null, onShowChapter: showChapterInTable }}
            strip={
              lastPages.available && continueAt
                ? {
                    id: lastPages.stripId,
                    open: lastPages.open,
                    onClose: lastPages.close,
                    content: <LastPagesPanel state={lastPages} seriesId={seriesId} next={nextChapter} />,
                  }
                : undefined
            }
            onRate={submitRating}
            onSetReadingStatus={(status) => changeReadingStatus(seriesId, status)}
            onFinalize={keepRating}
            readUpTo={highestReadChapter}
            nextChapter={nextChapter}
            noFileCount={tab === 'chapters' ? 0 : fileMissingFilterCount}
            progressFoot={
              <ReadingFootLine
                  firstReadAt={readingStats?.firstReadAt ?? null}
                  finishedAt={caughtUp && series.finished ? readingStats?.lastReadAt : null}
                  estimate={readTimeEstimate}
              />
            }
            actions={
              <>
                {continueAt && (() => {
                  const readFolded = fold >= 3 && nextChapter !== null
                  const read = (
                    <Button
                        component={Link}
                        to={`/read/${continueAt.chapterId}`}
                        size="md"
                        radius="md"
                        leftSection={<IconBook size={18} />}
                        aria-label={readFolded ? readName : undefined}
                        data-tip={readFolded ? readName : undefined}
                        data-tip-delay={300}
                    >
                      {readFolded ? nextChapter : readName}
                    </Button>
                  )
                  // Joined to the button it belongs to only once something has been read.
                  return lastPages.available ? (
                    <Button.Group className="hero-read-split">
                      {read}
                      <LastPagesSegment state={lastPages} />
                    </Button.Group>
                  ) : (
                    read
                  )
                })()}
                {bundleReady && <SeriesPausedButton seriesId={seriesId} />}
                {canDownload ? (
                    <>
                      {/* Unticking chapters used to be the only way to download a series a bit at a time,
                    which is what made the wanted switch double as a deferral tool and wrecked every
                    chapter count. This is the replacement: "all wanted" is the old Search missing,
                    "next N" queues in chapter-number order using the same selector Smart top-ups use. */}
                      {!allWantedOnDisk && (
                        <Button.Group>
                        {/* data-disabled rather than disabled: a disabled button gets no hover, so the
                            tooltip saying why an archived series cannot download would never show. */}
                        <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                        <Button
                            variant="default"
                            size="md"
                            radius="md"
                            leftSection={<IconDownload size={17} />}
                            loading={searchMissing.isPending || downloadNext.isPending}
                            data-disabled={archived || undefined}
                            aria-disabled={archived || undefined}
                            aria-label={fold >= 2 ? downloadName : undefined}
                            data-tip={fold >= 2 && !archived ? downloadName : undefined}
                            data-tip-delay={300}
                            onClick={() => {
                              if (!archived) requestQueueAllWanted()
                            }}
                        >
                          {/* The count is the point of the label: it says what the click will actually
                        queue, so nobody has to open the Chapters tab to find out. Folded, the count
                        is what stays. */}
                          {fold >= 4 ? (
                              missingWanted > 0 ? missingWanted : <Trans>All</Trans>
                          ) : fold >= 2 ? (
                              missingWanted > 0 ? <Trans>{missingWanted} wanted</Trans> : <Trans>All wanted</Trans>
                          ) : (
                              downloadName
                          )}
                        </Button>
                        </HoverTooltip>
                        {archived ? (
                        <HoverTooltip label={archivedReason} events={TOOLTIP_EVENTS}>
                          <Button
                              variant="default"
                              size="md"
                              radius="md"
                              px={10}
                              aria-label={t`More download options`}
                              data-disabled
                              aria-disabled
                          >
                            <IconChevronDown size={16} />
                          </Button>
                        </HoverTooltip>
                        ) : (
                        <Menu position="bottom-end" withinPortal>
                          <Menu.Target>
                            <Button
                                variant="default"
                                size="md"
                                radius="md"
                                px={10}
                                aria-label={t`More download options`}
                                disabled={searchMissing.isPending || downloadNext.isPending}
                            >
                              <IconChevronDown size={16} />
                            </Button>
                          </Menu.Target>
                          <Menu.Dropdown>
                            <Menu.Label><Trans>Download the next</Trans></Menu.Label>
                            {[10, 25].map((n) => (
                                <Menu.Item key={n} onClick={() => queueNext(n)}>
                                  <Plural value={n} one="Next # chapter" other="Next # chapters" />
                                </Menu.Item>
                            ))}
                            <Menu.Item onClick={() => setNextCountOpen(true)}><Trans>Next...</Trans></Menu.Item>
                            <SeriesPauseMenuItem seriesId={seriesId} />
                          </Menu.Dropdown>
                        </Menu>
                        )}
                        </Button.Group>
                      )}
                      <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                      <Button
                          variant="default"
                          size="md"
                          radius="md"
                          leftSection={<IconSearch size={17} />}
                          className="hero-search-btn"
                          aria-label={fold >= 1 ? t`Search releases` : undefined}
                          data-tip={fold >= 1 && !archived ? t`Search releases` : undefined}
                          data-folded={fold >= 1 || undefined}
                          data-tip-delay={300}
                          data-disabled={archived || undefined}
                          aria-disabled={archived || undefined}
                          onClick={() => {
                            if (!archived) setReleaseModalOpen(true)
                          }}
                      >
                        <Trans>Search releases</Trans>
                      </Button>
                      </HoverTooltip>
                    </>
                ) : (
                    <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                    <Button
                        variant="default"
                        size="md"
                        radius="md"
                        leftSection={<IconSend size={17} />}
                        data-disabled={archived || undefined}
                        aria-disabled={archived || undefined}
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
                    title={series.displayTitle}
                    monitorMode={series.monitorNewItems}
                    incognito={series.incognito}
                    notificationMode={series.notificationMode}
                    prepareAhead={series.prepareAhead}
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
                    upgradeProfileId={series.upgradeProfileId}
                    upgradeProfiles={upgradeProfiles ?? []}
                    readFileCleanup={series.readFileCleanup}
                    readFileCleanupActive={series.readFileCleanupActive}
                    onSetReadFileCleanup={(mode) =>
                        setReadFileCleanup.mutate({ seriesId, mode }, { onSuccess: () => notify.ok(staticT`Saved`) })
                    }
                    pageConversion={series.pageConversion}
                    canSetPageConversion={can('Admin')}
                    onSetPageConversion={(mode) =>
                        setSeriesPageConversion.mutate({ seriesId, mode }, { onSuccess: () => notify.ok(staticT`Saved`) })
                    }
                    onUndoConversion={
                        conversionHistory && conversionHistory.restorableFiles > 0
                            ? () => setUndoConversionOpen(true)
                            : undefined
                    }
                    canEdit={canEditMetadata}
                    canCleanUpReadFiles={canDelete}
                    canScanUpgrades={canDownload}
                    scanningUpgrades={runUpgradeScan.isPending || scanning}
                    refreshingChapters={refresh.isPending}
                    refreshingMetadata={refreshMetadata.isPending}
                    rescanning={rescan.isPending}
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
                    onRefreshMetadata={() =>
                        refreshMetadata.mutate(seriesId, {
                          onSuccess: () => notify.ok(staticT`Metadata and poster refreshed`),
                        })
                    }
                    onRescan={() =>
                        rescan.mutate(seriesId, {
                          onSuccess: (r) => {
                            const { newFiles, relinked, removed } = r
                            notify.ok(staticT`Rescanned: ${newFiles} new, ${relinked} relinked, ${removed} removed`)
                          },
                        })
                    }
                    onMove={() => {
                      setMoveTarget(null)
                      setMoveFiles(true)
                      setMoveModalOpen(true)
                    }}
                    onRename={() => setRenameModalOpen(true)}
                    onUpdateComicInfo={() => {
                      setReplaceComicInfoTitles(false)
                      setComicInfoModalOpen(true)
                    }}
                    onEditMetadata={() => setEditMetadataOpen(true)}
                    onLinkMetadata={series.mangaBakaId === null ? () => setLinkMetadataOpen(true) : undefined}
                    onSetMonitor={(mode) =>
                        setMonitorMode.mutate(
                            { seriesId, mode },
                            {
                              onSuccess: (r) => {
                                const modeLabel = renderLabel(MONITOR_MODE_LABELS[r.mode] ?? r.mode)
                                notify.ok(staticT`Monitoring: ${modeLabel}`)
                              },
                            },
                        )
                    }
                    onSetUpgradeProfile={(upgradeProfileId) =>
                        setUpgradeProfile.mutate(
                            { seriesId, upgradeProfileId },
                            {
                              onSuccess: () => {
                                const profileName = upgradeProfiles?.find((p) => p.id === upgradeProfileId)?.name
                                notify.ok(
                                    profileName
                                        ? staticT`Quality profile: ${profileName}`
                                        : staticT`Quality profile: Instance default`,
                                )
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
                                const notificationMode =
                                    notificationOptions.find((o) => o.value === r.notificationMode)?.label ?? r.notificationMode
                                notify.ok(staticT`Notifications: ${notificationMode}`)
                              },
                            },
                        )
                    }
                    onScanUpgrades={scanSeriesForUpgrades}
                    searchingVolumes={runVolumeSearch.isPending}
                    onSearchVolumes={searchSeriesVolumes}
                    canArchive={canArchive}
                    archived={archived}
                    sourceToolsDisabledReason={archivedReason}
                    onArchive={openArchiveDialog}
                    onRestore={restoreFromMenu}
                    canRemove={can('DeleteSeries')}
                    onRemove={() => {
                      setDeleteSeriesFiles(false)
                      setDeleteSeriesModalOpen(true)
                    }}
                    onScanlationGroups={hasGroupSource && !archived ? () => setGroupsOpen(true) : undefined}
                    offlineSaved={canSaveOffline ? offlineSaved : undefined}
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
              <Tabs.List ref={tabRow}>
                <Tabs.Tab value="details"><Trans>Details</Trans></Tabs.Tab>
                <Tabs.Tab value="chapters" onPointerEnter={prefetchChaptersTab} onFocus={prefetchChaptersTab}>
                  <Trans>Chapters</Trans>
                  <span className="series-tab-count">{series.knownChapterCount}</span>
                </Tabs.Tab>
                <Tabs.Tab value="files" onPointerEnter={LazySeriesFilesSection.preload} onFocus={LazySeriesFilesSection.preload}>
                  <Trans>Files</Trans>
                  <span className="series-tab-count">{filesSummary ? filesSummary.count : "?"}</span>
                </Tabs.Tab>
              </Tabs.List>
            }
        />

        <PageBar
          title={series.displayTitle}
          cover={<Thumb src={series.coverUrl} size="sm" />}
          tabs={[
            { value: 'details', label: t`Details` },
            { value: 'chapters', label: t`Chapters`, count: series.knownChapterCount },
            { value: 'files', label: t`Files`, count: filesSummary?.count },
          ]}
          value={tab}
          onChange={changeTab}
          watch={tabRow}
          content={tabStage}
          meta={
            readOfDownloaded !== null && (
              <>
                <VisuallyHidden>
                  <Trans>Read</Trans>
                </VisuallyHidden>
                <span>
                  {readOfDownloaded} / {progress.readable}
                </span>
                <ProgressBar kind="read" value={readOfDownloaded} max={progress.readable} className="page-bar-progress" />
              </>
            )
          }
          actions={
            continueAt && (
              <Button
                component={Link}
                to={`/read/${continueAt.chapterId}`}
                size="xs"
                leftSection={<IconBook size={16} />}
                aria-label={readName}
              >
                <span className="page-bar-full">{readName}</span>
                <span className="page-bar-short">{nextChapter ?? readName}</span>
              </Button>
            )
          }
        />

        <div className="series-tab-stage" ref={tabStage} data-tab-switched={tabSwitched || undefined}>
        {/* One hint at a time: rating comes first, then "done with it?", then the archive offer. */}
        {series.rateHintEligible ? (
          <RateHint
            soFar={series.provisionalRating ?? null}
            onRate={submitRating}
            onKeep={keepRating}
            onDismiss={() => dismissRateHint.mutate(series.id)}
            panel={{
              seriesId: series.id,
              value: series.rating,
              finished: true,
              breakdown: series.ratingBreakdown ?? null,
              onChange: submitRating,
            }}
          />
        ) : series.ratingCheckpoint ? (
          <RatingCheckpointPrompt
            checkpoint={series.ratingCheckpoint}
            soFar={series.provisionalRating ?? null}
            onRate={(value) =>
              setSoFar.mutate(
                { seriesId: series.id, rating: value },
                {
                  onSuccess: () => {
                    const rating = formatRating(value)
                    notify.ok(staticT`Rated ${rating}/10 so far`)
                  },
                },
              )
            }
            onDismiss={() => dismissCheckpoint.mutate(series.id)}
          />
        ) : series.completeHintLeftOut != null ? (
          <CompleteHint
            leftOut={series.completeHintLeftOut}
            onComplete={() => changeReadingStatus(series.id, 'Completed')}
            onDismiss={() => dismissCompleteHint.mutate(series.id)}
          />
        ) : series.archiveHintEligible && series.archivedAt == null && canArchive && (
          <ArchiveHint
            onArchive={openArchiveDialog}
            onDismiss={() => dismissArchiveHint.mutate(series.id)}
          />
        )}

        {series.archivedAt != null && (
          <ArchivedBanner
            archivedAt={series.archivedAt}
            archivedBy={archivedBy}
            onRestore={canArchive ? restoreFromMenu : undefined}
            restoring={restoreSeries.isPending}
            onRemoveFiles={
              canDelete && series.chapterFileCount > 0
                ? () => {
                    setBinRefused(null)
                    setRemoveFilesModalOpen(true)
                  }
                : undefined
            }
          />
        )}

        <SeriesTorrentDownloads items={torrentDownloads} canReview={can('ManageDownloadQueue')} />

        <Tabs.Panel value="details">
          <Stack className="series-detail-overview" gap="lg">
            {animeResume && (
                <AnimeResumeCallout
                    resume={animeResume}
                    variant="library"
                    pending={
                      applyAnimeResume.isPending
                        ? applyAnimeResume.variables?.markWatched
                          ? 'mark'
                          : 'read'
                        : dismissAnimeResumeMutation.isPending
                          ? 'dismiss'
                          : null
                    }
                    onMarkWatched={markAnimeWatched}
                    onRead={readFromAnime}
                    onDismiss={() => void dismissAnimeResume()}
                />
            )}
            <div className="series-split">
              <Panel className="series-detail-synopsis">
                <PanelTitle order={2} icon={IconFileText}>
                  <Trans>Synopsis</Trans>
                  {series.lockedFields.includes('overview') && <MetadataLock />}
                </PanelTitle>
                {series.overview && isMobile ? (
                    // About four lines on a phone, where the whole text pushed the sources and tags
                    // several screens down. The panel beside Sources has the room on a laptop.
                    <Spoiler
                        mt="sm"
                        maxHeight={96}
                        showLabel={t`Show more`}
                        hideLabel={t`Show less`}
                        attributes={{ content: { 'aria-label': t`Synopsis` } }}
                        expanded={openSynopsis === series.overview}
                        onExpandedChange={(open) => setOpenSynopsis(open ? series.overview : null)}
                    >
                      {/* Keyboard focus below the fold (a glossary word, the source link) opens the
                          whole text; a tap only opens that word's card. */}
                      <div
                          onFocusCapture={(e) => {
                            if (keyboardFocus(e)) setOpenSynopsis(series.overview)
                          }}
                      >
                        <Text size="sm" c="var(--ink-3)" style={{ lineHeight: 1.66 }}>
                          <GlossaryText text={synopsis.body} tags={seriesTagNames} raw={series.overview} />
                        </Text>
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
                      {series.mangaBakaId === null ? (
                          <Trans>Edit metadata to add one.</Trans>
                      ) : (
                          <Trans>Refresh metadata to fetch one.</Trans>
                      )}
                    </Text>
                )}

                {(series.animeStart || series.animeEnd) && (
                    <>
                      <Divider my="md" color="var(--hairline)" />
                      <PanelTitle>
                        <Trans>Anime coverage</Trans>
                      </PanelTitle>
                      <AnimeCoverageBar
                          start={series.animeStart}
                          end={series.animeEnd}
                          totalChapters={series.totalChapters ?? lastChapterNumber}
                          readChapter={highestReadChapter}
                          hideResumeHint={Boolean(animeResume)}
                      />
                    </>
                )}

                <Divider my="md" color="var(--hairline)" />

                <Stack gap="md">
                  {series.genres.length > 0 && (
                      <div>
                        <PanelTitle>
                          <Trans>Genres</Trans>
                          {series.lockedFields.includes('genres') && <MetadataLock />}
                        </PanelTitle>
                        {/* Genres carry no relevance weight, so they are one flat row rather than
                            buckets, on their own dot colour to read apart from the tags below. */}
                        <div className="tag-chips" style={{ '--bucket': 'var(--neutral)' } as CSSProperties}>
                          {series.genres.map((g) => (
                              <GlossedChip key={g} name={g} options={glossary} />
                          ))}
                        </div>
                      </div>
                  )}
                  {belowFoldReady && (providerTags.length > 0 || series.metadataTags.length > 0) && (
                      <div>
                        <Divider my="md" color="var(--hairline)" />
                        <PanelTitle>
                          <Trans>Tags</Trans>
                        </PanelTitle>
                        <div ref={tagListRef}>
                          {providerTags.length > 0 ? (
                              <TagBuckets tags={providerTags} />
                          ) : (
                              // No weights available (no MangaBaka id, or the local dump is not
                              // installed): show the stored names ungrouped rather than nothing.
                              <div className="tag-chips">
                                {series.metadataTags.map((t) => (
                                    <GlossedChip key={t} name={t} options={glossary} />
                                ))}
                              </div>
                          )}
                        </div>
                      </div>
                  )}
                  {(can('ManageTags') || series.tagIds.length > 0) && (
                    <>
                      <Divider mt="sm" color="var(--hairline)" />
                      <SeriesTagsEditor seriesId={series.id} tagIds={series.tagIds} />
                    </>
                  )}
                  {((series.links?.length ?? 0) > 0 || communityScore != null || sourceRatings.length > 0) && (
                      <div>
                        <Divider mb="sm" color="var(--hairline)" />
                        <PanelTitle>
                          {communityScore != null || sourceRatings.length > 0 ? (
                              <Trans>Scores and links</Trans>
                          ) : (
                              <Trans>Open on</Trans>
                          )}
                        </PanelTitle>
                        <Stack gap="sm" align="flex-start">
                          {communityScore != null && (
                              <ScoreFigure score={communityScore} standing={providerDetail?.scoreStanding} />
                          )}
                          <ScoredSiteChips
                              links={series.links ?? []}
                              sourceRatings={sourceRatings}
                              extra={hasReviewIds(series) && <SeriesReviews ids={series} />}
                          />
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
                          icon={IconLinkOff}
                          style={{ marginBottom: 'var(--mantine-spacing-md)' }}
                          title={plural(alertDelistedIds.length, {
                            one: '# downloaded chapter is no longer listed',
                            other: '# downloaded chapters are no longer listed',
                          })}
                          actions={
                            <>
                          <Button
                              size="xs"
                              variant="light"
                              leftSection={<IconFilter size={16} />}
                              onClick={() => {
                                setChapterFilterPreference('delisted')
                                changeTab('chapters')
                              }}
                          >
                            <Plural value={alertDelistedIds.length} _1="Show it" other="Show them" />
                          </Button>
                          {canEditMetadata && (
                              <Button
                                  size="xs"
                                  variant="subtle"
                                  leftSection={<IconCheck size={16} />}
                                  loading={clearDelisted.isPending && keepingFrom === 'alert'}
                                  onClick={() => keepDelisted(alertDelistedIds, 'alert')}
                              >
                                <Plural value={alertDelistedIds.length} _1="Keep it" other="Keep them" />
                              </Button>
                          )}
                            </>
                          }
                      >
                        <Text size="sm">
                          <Plural
                              value={alertDelistedIds.length}
                              _1="No source lists it any more. A source may have filed it here by mistake, or dropped it after a licence takedown, so check the file before reading it."
                              other="No source lists them any more. A source may have filed them here by mistake, or dropped them after a licence takedown, so check the files before reading them."
                          />
                        </Text>
                      </Callout>
                    )}
                  </FigureStripReveal>
                  {canManageSources && bundleReady && (
                    <>
                      {/* The inner div is inert rather than every control inside getting a disabled
                          prop: the section is shared, and the outer one stays hoverable so the reason
                          can show. */}
                      <HoverTooltip label={archivedReason} disabled={!archived} events={TOOLTIP_EVENTS}>
                        <div style={archived ? { cursor: 'not-allowed' } : undefined}>
                          <div inert={archived} style={archived ? { opacity: 0.55 } : undefined}>
                            <SourceMappingsSection
                                seriesId={seriesId}
                                seriesTitle={series.title}
                                altTitles={series.altTitles}
                                matching={series.sourceMatchPending}
                                numberingClashes={numberingClashes}
                            />
                          </div>
                        </div>
                      </HoverTooltip>
                      <Divider my="md" color="var(--hairline)" />
                    </>
                  )}
                  {bundleReady && (
                  <ReleaseOutlookSummary
                      seriesId={seriesId}
                      divided
                      idleReason={
                        everythingListed({ ...series, lastChapterNumber })
                            ? 'finished'
                            : sourceMappings && enabledMappings === 0
                              ? 'noSource'
                              : undefined
                      }
                  />
                  )}
                  <Text size="xs" c="var(--ink-3)">
                    {scanning ? (
                        <Group gap={6} component="span" wrap="nowrap">
                          <Loader size={12} />
                          <Trans>Scanning for upgrades…</Trans>
                        </Group>
                    ) : series.lastUpgradeScan ? (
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
                    ) : (
                        <Trans>Never scanned for upgrades</Trans>
                    )}
                  </Text>
                </Panel>
                {readingStats && (
                    <SeriesReadingPanel stats={readingStats} estimate={readTimeEstimate} />
                )}
                <Panel className="series-detail-metadata-panel series-machine">
                  <Group justify="space-between" align="baseline" wrap="nowrap" className="panel-title-row">
                    <PanelTitle order={2} icon={IconDatabase}>
                      <Trans>Metadata</Trans>
                    </PanelTitle>
                    <Button
                      variant="default"
                      size="compact-sm"
                      leftSection={<IconHistory size={16} />}
                      onClick={() => setMetadataHistoryOpen(true)}
                    >
                      <Trans>History</Trans>
                    </Button>
                  </Group>
                  <div className="series-records">
                    {series.originalTitle && (
                        <RecordRow label={t`Original title`}>{series.originalTitle}</RecordRow>
                    )}
                    {series.displayTitle !== series.title && (
                        // What the folder on disk and every file in it are named after. Shown
                        // whenever a title-language preference has moved the heading off it.
                        <RecordRow label={t`Library title`}>{series.title}</RecordRow>
                    )}
                    {altTitles.length > 0 && (
                        <RecordRow label={t`Alt titles`}>
                          {altTitles.map(altTitleLabel).join(', ')}
                        </RecordRow>
                    )}
                    {series.authorStory && sameCreators(series.authorStory, series.authorArt) ? (
                        <RecordRow label={t`Story and art`}>
                          <CreatorNames role="author" names={series.authorStory} />
                        </RecordRow>
                    ) : series.authorStory && (
                        <RecordRow label={t`Story`}>
                          <CreatorNames role="author" names={series.authorStory} />
                        </RecordRow>
                    )}
                    {series.authorArt && !sameCreators(series.authorStory, series.authorArt) && (
                        <RecordRow label={t`Art`}>
                          <CreatorNames role="artist" names={series.authorArt} />
                        </RecordRow>
                    )}
                    {series.publisher && (
                        <RecordRow label={t`Publisher`}>
                          <CreatorNames role="studio" names={series.publisher} />
                        </RecordRow>
                    )}
                    {series.type && <RecordRow label={t`Type`}>{renderLabel(TYPE_LABELS[series.type] ?? series.type)}</RecordRow>}
                    {series.year && <RecordRow label={t`Year`}>{series.year}</RecordRow>}
                    <RecordRow label={t`Status`}>
                      {renderLabel(status.label)}
                      {series.lockedFields.includes('status') && <>{' '}<MetadataLock /></>}
                    </RecordRow>
                    {contentRating && <RecordRow label={t`Content rating`}>{renderLabel(contentRating.label)}</RecordRow>}
                    {series.totalVolumes != null && (
                        <RecordRow label={t`Volumes`}>
                          {series.totalVolumes}
                          {series.lockedFields.includes('totalVolumes') && <>{' '}<MetadataLock /></>}
                        </RecordRow>
                    )}
                    {series.totalChapters != null && (
                        <RecordRow label={t`Total chapters`}>
                          {series.totalChapters}
                          {series.lockedFields.includes('totalChapters') && <>{' '}<MetadataLock /></>}
                        </RecordRow>
                    )}
                    <RecordRow label={t`Listed`}>
                      <ListedChapters known={series.knownChapterCount} specials={series.listedSpecials ?? 0} />
                    </RecordRow>
                    {readTimeEstimate && !readingStats && (
                        <RecordRow label={t`Time to finish`}>
                          <ReadTimeEstimateText estimate={readTimeEstimate} />
                        </RecordRow>
                    )}
                    {series.rootFolderPath && (
                        <RecordRow label={t`Folder`} wide>
                          <MonoValue value={series.rootFolderPath} copy wrap c="var(--ink-3)" />
                        </RecordRow>
                    )}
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
        <Modal
            opened={committed && downloadAllConfirmOpen}
            onExitTransitionEnd={onExited}
            onClose={() => setDownloadAllConfirmOpen(false)}
            title={
              <ModalHeading
                  title={plural(missingWanted, {
                    one: 'Download # wanted chapter?',
                    other: 'Download # wanted chapters?',
                  })}
              />
            }
        >
          <Stack gap="sm">
            {canDownload && pendingProposal && (
                <>
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>A volume release for this series is waiting for your answer. Grabbing it instead may bring these chapters in one download.</Trans>
                  </Text>
                  <TorrentProposalCard proposal={pendingProposal} banner />
                </>
            )}
            <ModalFooter>
              <Button variant="default" onClick={() => setDownloadAllConfirmOpen(false)}>
                <Trans>Cancel</Trans>
              </Button>
              <Button
                  loading={searchMissing.isPending}
                  onClick={() => {
                    setDownloadAllConfirmOpen(false)
                    queueAllWanted()
                  }}
              >
                {plural(missingWanted, { one: 'Download # chapter', other: 'Download # chapters' })}
              </Button>
            </ModalFooter>
          </Stack>
        </Modal>
        )}</LazyOverlay>

        <LazyOverlay open={nextCountOpen}>{(committed, onExited) => (
        <Modal
            opened={committed && nextCountOpen}
            onExitTransitionEnd={onExited}
            onClose={() => setNextCountOpen(false)}
            title={<ModalHeading title={t`Download next chapters`} />}
        >
          <Stack
              component="form"
              gap="sm"
              onSubmit={(e: FormEvent) => {
                e.preventDefault()
                queueNext(Math.max(1, Number(nextCount) || 1))
              }}
          >
            <NumberInput
                label={t`How many`}
                description={
                  <Plural value={missingWanted} one="# wanted chapter is missing" other="# wanted chapters are missing" />
                }
                min={1}
                value={nextCount}
                onChange={setNextCount}
                data-autofocus
            />
            <ModalFooter>
              <Button variant="default" onClick={() => setNextCountOpen(false)}>
                <Trans>Cancel</Trans>
              </Button>
              <Button type="submit" loading={downloadNext.isPending}>
                <Trans>Download</Trans>
              </Button>
            </ModalFooter>
          </Stack>
        </Modal>
        )}</LazyOverlay>

        {releaseModalOpen && (
          <Suspense fallback={null}>
            <LazyReleaseSearchModal
              seriesId={seriesId}
              titles={releaseSearchTitles}
              opened
              onClose={() => setReleaseModalOpen(false)}
            />
          </Suspense>
        )}

        {renameModalOpen && (
          <Suspense fallback={null}>
            <LazyRenameSeriesModal
              seriesId={seriesId}
              opened
              onClose={() => setRenameModalOpen(false)}
            />
          </Suspense>
        )}

        <LazyOverlay open={comicInfoModalOpen}>{(committed, onExited) => (
          <Modal
            opened={committed && comicInfoModalOpen}
            onExitTransitionEnd={onExited}
            onClose={() => {
              if (!updateComicInfo.isPending) setComicInfoModalOpen(false)
            }}
            closeOnClickOutside={!updateComicInfo.isPending}
            closeOnEscape={!updateComicInfo.isPending}
            withCloseButton={!updateComicInfo.isPending}
            title={
              <ModalHeading
                title={t`Update ComicInfo`}
                description={t`Rewrites ComicInfo.xml inside each CBZ of this series. Hardlinked archives are skipped.`}
              />
            }
          >
            <Checkbox
              mb="lg"
              label={t`Replace existing chapter titles`}
              description={t`Overwrites existing embedded titles with the current chapter title format.`}
              checked={replaceComicInfoTitles}
              disabled={updateComicInfo.isPending}
              onChange={(e) => setReplaceComicInfoTitles(e.currentTarget.checked)}
            />
            <ModalFooter>
              <Button
                variant="default"
                disabled={updateComicInfo.isPending}
                onClick={() => setComicInfoModalOpen(false)}
              >
                <Trans>Cancel</Trans>
              </Button>
              <Button
                leftSection={<IconFileText size={16} />}
                loading={updateComicInfo.isPending}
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
                        } else {
                          notify.ok(updatedText)
                        }
                      },
                      onError: (err) => {
                        notify.err(errorText(err))
                      },
                    },
                  )
                }
              >
                <Trans>Update</Trans>
              </Button>
            </ModalFooter>
          </Modal>
        )}</LazyOverlay>

        {metadataHistoryOpen && (
          <Suspense fallback={null}>
            <LazyMetadataHistoryModal
              seriesId={seriesId}
              opened
              onClose={() => setMetadataHistoryOpen(false)}
            />
          </Suspense>
        )}

        {canEditMetadata && editMetadataOpen && (
          <Suspense fallback={null}>
            <LazyEditMetadataModal
              series={series}
              opened
              onClose={() => setEditMetadataOpen(false)}
            />
          </Suspense>
        )}

        {canEditMetadata && linkMetadataOpen && (
          <Suspense fallback={null}>
            <LazyImportMatchFinder
              name={series.title}
              initialQuery={series.title}
              allowPaste={can('ImportLibrary')}
              picking={linkMetadata.isPending}
              onPick={(match) => {
                const { title } = match
                linkMetadata.mutate(
                  { seriesId, providerId: match.providerId },
                  {
                    onSuccess: () => {
                      setLinkMetadataOpen(false)
                      notify.ok(staticT`Linked to ${title}`)
                    },
                  },
                )
              }}
              onClose={() => setLinkMetadataOpen(false)}
            />
          </Suspense>
        )}

        <LazyOverlay open={moveModalOpen}>{(committed, onExited) => (
        <Modal
            opened={committed && moveModalOpen}
            onExitTransitionEnd={onExited}
            onClose={() => setMoveModalOpen(false)}
            title={
              <ModalHeading
                  title={t`Move series`}
                  description={
                    <>
                      <Trans>Re-triggers a Kavita scan of both locations either way.</Trans>{' '}
                      <Trans>Blocked while a download for this series is in flight, unless Maki isn't touching the files
                        itself.</Trans>
                    </>
                  }
              />
            }
        >
          <Stack gap="md">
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
            <Radio.Group
                label={t`Files`}
                value={moveFiles ? 'move' : 'already-moved'}
                onChange={(v) => setMoveFiles(v === 'move')}
            >
              <Stack gap={6} mt={6}>
                <Radio value="move" label={t`Move the files on disk to the new root folder`} />
                <Radio
                    value="already-moved"
                    label={t`Just point the series at the new root folder, I already moved the files`}
                />
              </Stack>
            </Radio.Group>
            <ModalFooter>
              <Button variant="default" onClick={() => setMoveModalOpen(false)}>
                <Trans>Cancel</Trans>
              </Button>
              <Button
                  loading={moveSeries.isPending}
                  disabled={!moveTarget}
                  onClick={() =>
                      moveTarget &&
                      moveSeries.mutate(
                          { seriesId, rootFolderId: Number(moveTarget), moveFiles },
                          {
                            onSuccess: () => {
                              notify.ok(staticT`Series moved`)
                              setMoveModalOpen(false)
                            },
                          },
                      )
                  }
              >
                <Trans>Move</Trans>
              </Button>
            </ModalFooter>
          </Stack>
        </Modal>
        )}</LazyOverlay>


        <Tabs.Panel value="chapters">
          <Stack
              className="series-detail-chapters"
              gap="lg"
              onPointerDownCapture={holdChapterPage}
              onKeyDownCapture={holdChapterPage}
              onWheelCapture={holdChapterPage}
          >
            <Stack className="series-detail-chapter-intro" gap="sm">
              <SectionHeader
                  icon={IconBook}
                  title={t`Chapters`}
                  count={chapters ? chaptersHeading : undefined}
              />
              {/* The counts line and the toolbar hold their place while the chapters load, so the
                  notes and table below do not drop when they land. */}
              {chaptersAwaited && <Skeleton h={12} w={160} my={5} aria-hidden />}
              {chapters && (
                  <Text component="div" size="sm" c="var(--ink-3)">
                    <MetaList
                        items={[
                          <Trans key="have">{chaptersHave}/{chaptersCounted} downloaded</Trans>,
                          readTracking && progress.obtained > 0 && progressRows && <Trans key="read">{readInTotal} read</Trans>,
                        ]}
                    />
                  </Text>
              )}
            </Stack>
            {(chaptersAwaited || (chapters && chapters.length > 0)) && (
                <div
                    className="series-detail-chapter-head"
                    data-sticky
                    data-grouped={groupingActive || undefined}
                    ref={setChapterHead}
                >
                  <Stack className="series-detail-chapter-toolbar" gap="sm">
                    {chaptersAwaited && <Skeleton h={36} radius="sm" aria-hidden />}
                    {chapters && (
                        <ListToolbar
                            label={t`Search, filter and sort chapters`}
                            search={{
                              value: chapterSearch,
                              onChange: setChapterSearch,
                              onClear: () => setChapterSearch(''),
                              placeholder: t`Search by chapter number or title`,
                              label: t`Search chapters`,
                              pending: deferredChapterSearch !== chapterSearch,
                            }}
                            filters={
                              <FilterMenuButton
                                  icon={IconFilter}
                                  label={t`Show`}
                                  anyLabel={t`All`}
                                  options={chapterFilterData}
                                  value={chapterFilter === 'all' ? null : chapterFilter}
                                  onChange={(value) => setChapterFilter(value ?? 'all')}
                              />
                            }
                            filterCount={chapterFilter === 'all' ? 0 : 1}
                            count={chaptersNarrowed && <Trans>{shownChaptersText} of {allChaptersText}</Trans>}
                            shown={visibleAllCount}
                            sort={
                              <HoverTooltip label={chapterSortLabel}>
                                <ActionIcon
                                    size="input-sm"
                                    variant="default"
                                    aria-label={
                                      chapterSortedByRelease
                                          ? chapterSortDescending ? t`Sort oldest release first` : t`Sort newest release first`
                                          : chapterSortDescending ? t`Sort oldest first` : t`Sort newest first`
                                    }
                                    onClick={toggleChapterSort}
                                >
                                  {chapterSortedByRelease
                                      ? chapterSortDescending ? <IconSortDescending size={16} /> : <IconSortAscending size={16} />
                                      : chapterSortDescending
                                          ? <IconSortDescendingNumbers size={16} />
                                          : <IconSortAscendingNumbers size={16} />}
                                </ActionIcon>
                              </HoverTooltip>
                            }
                            view={<ChapterViewMenu {...chapterView} />}
                            tools={
                              isMobile ? (
                                  <ActionIcon
                                      size="input-sm"
                                      variant={selectMode ? 'light' : 'default'}
                                      aria-label={t`Select`}
                                      data-select-button
                                      aria-pressed={selectMode}
                                      onClick={toggleSelectMode}
                                  >
                                    <IconListCheck size={16} />
                                  </ActionIcon>
                              ) : (
                                  <Button
                                      size="xs"
                                      variant={selectMode ? 'light' : 'default'}
                                      leftSection={<IconListCheck size={16} />}
                                      data-select-button
                                      aria-pressed={selectMode}
                                      onClick={toggleSelectMode}
                                  >
                                    <Trans>Select</Trans>
                                  </Button>
                              )
                            }
                            morePhone={
                              <ChapterViewMenuItems {...chapterView}>
                                <Menu.Item
                                    onClick={toggleChapterSort}
                                    rightSection={<Text size="xs" c="var(--ink-3)">{chapterSortLabel}</Text>}
                                >
                                  <Trans>Reverse sort order</Trans>
                                </Menu.Item>
                              </ChapterViewMenuItems>
                            }
                            more={
                              <>
                                <Menu.Label><Trans>Chapters per page</Trans></Menu.Label>
                                <Menu.RadioGroup value={chapterPageSizePreference} onChange={setChapterPageSize}>
                                  {chapterPageSizeOptions.map((o) => (
                                      <Menu.RadioItem key={o.value} value={o.value} closeMenuOnClick>
                                        {o.label}
                                      </Menu.RadioItem>
                                  ))}
                                </Menu.RadioGroup>
                              </>
                            }
                        />
                    )}
                  </Stack>
                </div>
            )}
            <SelectionBar
                open={selectMode && tab === 'chapters'}
                label={t`Selected chapters`}
                count={selectedCount}
                hidden={hiddenCount}
                showingPicks={picksShown}
                onShowPicks={toggleShowPicks}
                all={{
                  label: plural(pickableIds.length, { one: 'All #', other: 'All #' }),
                  pressed: allPicked,
                  onToggle: () => {
                    selectAnchor.current = null
                    setSelected((s) => (allPicked ? removeShown(s, pickableIds) : addShown(s, pickableIds)))
                  },
                  menu: [
                    ...(mainCount > 0 && specialsCount > 0
                        ? [
                            { key: 'main', label: t`Main (${mainCount})`, icon: IconBook, onRun: () => pickChapters(pickableMain) },
                            {
                              key: 'specials',
                              label: t`Specials (${specialsCount})`,
                              icon: IconStar,
                              onRun: () => pickChapters(pickableSpecials),
                            },
                          ]
                        : []),
                    {
                      key: 'clear',
                      label: t`Clear`,
                      icon: IconX,
                      onRun: () => {
                        selectAnchor.current = null
                        setSelected(new Set())
                      },
                    },
                  ],
                }}
                actions={chapterPrimaryActions}
                more={chapterMoreGroups}
                danger={
                  canDelete
                      ? [
                          {
                            key: 'deleteFiles',
                            label: t`Delete files`,
                            icon: IconTrash,
                            onRun: () => setDeleteFileIds([...selected]),
                            loading: deleteChapterFiles.isPending,
                          },
                          {
                            key: 'removeChapters',
                            label: t`Remove chapters`,
                            icon: IconRowRemove,
                            onRun: () => setDeleteChaptersModalOpen(true),
                            loading: deleteChapters.isPending,
                          },
                        ]
                      : []
                }
                busy={selectionBusy}
                onClose={closeSelection}
            />

            {fileMissingFilterCount > 0 && (
                <Callout
                    icon={IconFileUnknown}
                    role="status"
                    actions={canEditMetadata && (
                        <Button size="xs" variant="default" leftSection={<IconWand size={16} />} onClick={() => setRelinkOpen(true)}>
                          <Trans>Relink files</Trans>
                        </Button>
                    )}
                >
                  <Text size="sm" c="var(--ink-2)">
                    <Plural
                        value={fileMissingFilterCount}
                        one="# chapter has no file on disk."
                        other="# chapters have no file on disk."
                    />{' '}
                    {canEditMetadata && (
                        <Trans>If they are in the folder under other names, Relink files finds them.</Trans>
                    )}
                  </Text>
                </Callout>
            )}

            {/* Two closed issues came from people who had a file on disk and could not find how to
                tell Maki which chapters it holds. Point at it from the tab they were looking at. */}
            {canEditMetadata && unlinkedFilesOnDisk > 0 && (
                <Callout
                    icon={IconLink}
                    actions={
                      <>
                        <Button size="xs" variant="default" leftSection={<IconWand size={16} />} onClick={() => setRelinkOpen(true)}>
                          <Trans>Relink files</Trans>
                        </Button>
                        <Button size="xs" variant="subtle" color="var(--ink-3)" onClick={() => changeTab('files')}>
                          <Trans>Link by hand</Trans>
                        </Button>
                      </>
                    }
                >
                  <Text size="sm" c="var(--ink-2)">
                    <Plural
                        value={unlinkedFilesOnDisk}
                        one="# file in the series folder isn't linked to any chapter."
                        other="# files in the series folder aren't linked to any chapter."
                    />{' '}
                    <Text span inherit c="var(--ink-3)">
                      <Trans>Anything Relink can't place you can link by hand.</Trans>
                    </Text>
                  </Text>
                </Callout>
            )}

            {canDownload && pendingProposal && (
                <TorrentProposalCard proposal={pendingProposal} banner />
            )}

            {canDownload && volumeHold && missingWanted > 0 && (
                <Callout
                    icon={IconHourglass}
                    actions={
                      <Button size="compact-sm" variant="subtle" loading={searchMissing.isPending} onClick={requestQueueAllWanted}>
                        <Trans>Download from sources now</Trans>
                      </Button>
                    }
                >
                  <Text size="sm" c="var(--ink-2)">
                    {volumeHold.reason === 'searching'
                        ? <Trans>Looking for a volume release before downloading from sources.</Trans>
                        : volumeHold.reason === 'proposal'
                            ? <Trans>A volume release is waiting for your answer.</Trans>
                            : <Trans>A volume release is downloading.</Trans>}{' '}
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
                opened={deleteChaptersModalOpen}
                onClose={closeRemoveChapters}
                title={plural(selectedCount, { one: 'Remove # chapter?', other: 'Remove # chapters?' })}
                confirmLabel={<Plural value={selectedCount} one="Remove # chapter" other="Remove # chapters" />}
                onConfirm={() => removeChapters()}
                loading={deleteChapters.isPending}
                confirmDisabled={binRefused === 'chapters'}
                items={[
                  ...hiddenPicksItem(hiddenNames),
                  {
                    effect: 'goes',
                    label: <Plural value={selectedCount} one="# chapter" other="# chapters" />,
                    note: <Trans>Everyone's read history goes too. This can't be undone.</Trans>,
                  },
                  ...(selectedNoteCount > 0
                      ? [{
                          effect: 'goes' as const,
                          label: <Plural value={selectedNoteCount} one="# note on them" other="# notes on them" />,
                        }]
                      : []),
                  ...(removedChapterFiles > 0
                      ? [{
                          effect: 'goes' as const,
                          label: <Plural value={removedChapterFiles} one="# file" other="# files" />,
                          note: <BinNote refused={binRefused === 'chapters'} one={removedChapterFiles === 1} />,
                        }]
                      : []),
                  {
                    effect: 'note',
                    label: <Trans>A source that still lists them adds them back</Trans>,
                    note: <Trans>Without their history. Fix or remove its mapping first.</Trans>,
                  },
                ]}
            >
              {binRefused === 'chapters' && (
                  <PermanentDeleteFallback loading={deleteChapters.isPending} onConfirm={() => removeChapters(true)} />
              )}
            </ConfirmDialog>

            <ConfirmDialog
                opened={deleteFileIds !== null}
                onClose={closeDeleteFiles}
                title={
                  (shownDeleteFileIds?.length ?? 0) > 1
                      ? plural(shownDeleteFileIds!.length, {
                          one: 'Delete the files of # chapter?',
                          other: 'Delete the files of # chapters?',
                        })
                      : t`Delete files?`
                }
                confirmLabel={<Trans>Delete files</Trans>}
                onConfirm={() => deleteFilesOf()}
                loading={deleteChapterFiles.isPending}
                confirmDisabled={!deleteFilesPlan || deleteFilesPlan.files === 0 || binRefused === 'files'}
                items={
                  deleteFilesPlan && deleteFilesPlan.files > 0
                      ? [
                          ...hiddenPicksItem(hiddenDeleteFileNames),
                          {
                            effect: 'goes',
                            label: <Plural value={deleteFilesPlan.files} one="# file" other="# files" />,
                            note: <BinNote refused={binRefused === 'files'} one={deleteFilesPlan.files === 1} />,
                          },
                          ...(deleteFilesPlan.others > 0
                              ? [{
                                  effect: 'goes' as const,
                                  label: (
                                      <Plural
                                          value={deleteFilesPlan.others}
                                          one="# more chapter loses its file"
                                          other="# more chapters lose their file"
                                      />
                                  ),
                                  note: (
                                      <Plural
                                          value={deleteFilesPlan.others}
                                          _1="It is in the same volume file."
                                          other="They are in the same volume files."
                                      />
                                  ),
                                }]
                              : []),
                          {
                            effect: 'stays',
                            label: <Trans>The chapters and their read history</Trans>,
                            note: <Trans>Maki won't download them again unless you ask.</Trans>,
                          },
                        ]
                      : undefined
                }
            >
              {!deleteFilesPlan ? (
                  <Stack gap={6} aria-hidden>
                    <Skeleton h={12} w="90%" radius="sm" />
                    <Skeleton h={12} w="60%" radius="sm" />
                  </Stack>
              ) : deleteFilesPlan.files === 0 ? (
                  <Text size="sm" c="var(--ink-3)">
                    <Trans>None of these chapters has a file on disk.</Trans>
                  </Text>
              ) : (
                  binRefused === 'files' && (
                      <PermanentDeleteFallback loading={deleteChapterFiles.isPending} onConfirm={() => deleteFilesOf(true)} />
                  )
              )}
            </ConfirmDialog>

            {relinkOpen && (
              <Suspense fallback={null}>
                <LazyRelinkFilesModal seriesId={seriesId} opened onClose={() => setRelinkOpen(false)} />
              </Suspense>
            )}

            <EditChaptersModal
                chapters={editChapters}
                seriesChapters={chapters ?? []}
                opened={editChapterIds !== null}
                onClose={() => {
                  setEditChapterIds(null)
                  if (selectMode) exitSelectMode()
                }}
            />

            {linkChapterIds !== null && (
              <Suspense fallback={null}>
                <LazyLinkChaptersModal
                  seriesId={seriesId}
                  chapterIds={linkChapterIds}
                  opened
                  onClose={() => {
                    setLinkChapterIds(null)
                    if (wasOnPicks(linkChapterIds)) exitSelectMode()
                  }}
                />
              </Suspense>
            )}

            {chapters === undefined && chaptersFailed ? (
                isOfflineUnavailable(chaptersError) ? (
                    <EmptyState compact framed title={t`Not available offline`} />
                ) : (
                    <ListError
                        title={t`Couldn't load the chapters`}
                        error={chaptersError}
                        onRetry={refetchChapters}
                    />
                )
            ) : chapters?.length === 0 ? (
                <EmptyState
                    compact
                    framed
                    mood="asking"
                    title={t`No chapters known.`}
                    description={t`Link a source and refresh.`}
                />
            ) : chapters !== undefined && renderedRows.rows.length === 0 ? (
                <EmptyState
                    compact
                    framed
                    mood="asleep"
                    title={t`No chapters match this search and filter.`}
                    actionLabel={t`Clear filters`}
                    onAction={() => {
                      setChapterFilter('all')
                      setChapterSearch('')
                    }}
                />
            ) : (
                <Stack gap="sm">
                  <Paper
                      className={[
                        'series-detail-chapter-table',
                        chapterScope,
                        `chapter-rows-${chapterLayout}`,
                        ...[...hiddenChapterColumns].map((column) => `chapter-hide-${column}`),
                      ].join(' ')}
                      withBorder
                      radius="lg"
                      // Clip rather than hidden: a hidden overflow makes the panel a scroll container,
                      // and the volume headings could then never stick to the page.
                      style={{ overflow: 'clip' } as React.CSSProperties}
                  >
                    <Box
                        pos="relative"
                        ref={setChapterTable}
                    >
                      <style ref={stickyStyleRef} />
                      <style>{`.${chapterScope} .chapter-cell{--chapter-marker-slot:${markerSlot}px}`}</style>
                      {/* The layout is picked so the table fits the panel. Grouped, the container must not
                          scroll, or the volume headings couldn't stick to the page; flat, it keeps
                          sideways scrolling as the fallback for a table that still comes out wider. */}
                      <Table.ScrollContainer
                          type="native"
                          minWidth={chapterRowsAsList ? 0 : chapterTableMinWidth}
                          style={groupingActive ? { overflow: 'clip' } : { overflowX: 'auto' }}
                      >
                        <Table
                            className="chapter-table"
                            highlightOnHover
                            // 6px around the 32px row buttons lands a one-line row on the cells' 48px floor.
                            verticalSpacing={6}
                            aria-busy={chapterRowsLoading || undefined}
                        >
                          <Table.Thead>
                            <Table.Tr>
                              <Table.Th w={CHAPTER_WANTED_COLUMN_WIDTH}>
                                {selectMode ? <Trans>Select</Trans> : <HintLabel tip={wantedColumnTip} maw={280}><Trans>Wanted</Trans></HintLabel>}
                              </Table.Th>
                              <Table.Th w={chapterColumnWidths.chapter}>
                                <Trans>Chapter</Trans>
                                {!chapterRowsAsList && (
                                    <div {...chapterColumnHandle('chapter')} aria-label={t`Resize Chapter column`} />
                                )}
                              </Table.Th>
                              <Table.Th w={chapterColumnWidths.released} className="chapter-released">
                                <Trans>Released</Trans>
                                {!chapterRowsAsList && (
                                    <div {...chapterColumnHandle('released')} aria-label={t`Resize Released column`} />
                                )}
                              </Table.Th>
                              <Table.Th>
                                {/* Less the cell's padding. The table's min-width alone doesn't stop the
                                    browser squeezing Title when the other columns grow. */}
                                <Box miw={CHAPTER_TITLE_MIN_WIDTH - 32}><Trans>Title</Trans></Box>
                              </Table.Th>
                              <Table.Th w={chapterColumnWidths.source}>
                                <Trans>Source</Trans>
                                {!chapterRowsAsList && (
                                    <div {...chapterColumnHandle('source', 'start')} aria-label={t`Resize Source column`} />
                                )}
                              </Table.Th>
                              <Table.Th w={chapterColumnWidths.status}>
                                <Trans>Status</Trans>
                                {!chapterRowsAsList && (
                                    <div {...chapterColumnHandle('status', 'start')} aria-label={t`Resize Status column`} />
                                )}
                              </Table.Th>
                              <Table.Th w={CHAPTER_ACTIONS_COLUMN_WIDTH}><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                            </Table.Tr>
                          </Table.Thead>
                          <ChapterTableBody
                              shownRows={shownRows}
                              chapterTbody={chapterTbody}
                              setChapterTbody={setChapterTbody}
                              groupingActive={groupingActive}
                              chapterRowsAsList={chapterRowsAsList}
                              layoutResetKey={layoutResetKey}
                              chapterColumnCount={chapterColumnCount}
                              chapterRowsLoading={chapterRowsLoading}
                              pagedRowsCount={pagedRows.length}
                              offsetOfRef={offsetOfRef}
                              onWindowChange={onTableWindowChange}
                              readProgress={readProgress}
                              volumeProgressMaps={volumeProgressMaps}
                              volumeQueueMaps={volumeQueueMaps}
                              volumeQueueStates={volumeQueueStates}
                              animeRanges={animeRanges}
                              readTracking={readTracking}
                              volumeNameSpan={volumeNameSpan}
                              volumeProgressSpan={volumeProgressSpan}
                              canEditMetadata={canEditMetadata}
                              canDownload={canDownload}
                              archived={archived}
                              wantedPending={setChaptersWanted.isPending}
                              downloadPending={downloadChapters.isPending}
                              volumeRowActions={volumeRowActions}
                              hasAnimeMarkers={hasAnimeMarkers}
                              spanRowActions={spanRowActions}
                              animeMarkers={animeMarkers}
                              noteCounts={noteCounts}
                              queueByChapterId={queueByChapterId}
                              selectMode={selectMode}
                              selected={selected}
                              foldedSpans={foldedSpans}
                              spanForMarker={spanForMarker}
                              enabledMappings={enabledMappings}
                              archivedReason={archivedReason}
                              canDelete={canDelete}
                              canSaveOffline={canSaveOffline}
                              offlineRecords={offlineRecords}
                              offlineProgress={offlineProgress}
                              downloadingChapterIds={downloadingChapterIds}
                              upgradePending={upgradeChapterNow.isPending}
                              upgradingChapterId={upgradeChapterNow.variables}
                              fileOrigin={fileOrigin}
                              renderLabel={renderLabel}
                              chapterRowActions={chapterRowActions}
                              nextChapterId={continueAt?.chapterId}
                          />
                        </Table>
                      </Table.ScrollContainer>

                      {/* Drawn over the table, never inside it: the layer ignores pointer events so rows stay
              clickable through it, and only the lines themselves take clicks back. */}
                      <div className="chapter-span-overlay" aria-hidden={spanLines.length === 0}>
                        {spanLines.map((line) => {
                          const { label: lineLabel } = line
                          // Grouped by volume, seasons don't fold, so the line is only a marker.
                          if (groupingActive) {
                            return (
                                <span
                                    key={line.key}
                                    className="chapter-span-line"
                                    data-static=""
                                    style={{ top: line.top, height: line.height, left: line.left }}
                                    data-open-start={line.openStart ? '' : undefined}
                                    data-open-ended={line.openEnded ? '' : undefined}
                                />
                            )
                          }
                          return (
                            <button
                                key={line.key}
                                type="button"
                                className="chapter-span-line"
                                style={{ top: line.top, height: line.height, left: line.left }}
                                data-open-start={line.openStart ? '' : undefined}
                                data-open-ended={line.openEnded ? '' : undefined}
                                title={t`${lineLabel}. Click to collapse.`}
                                aria-label={t`Collapse ${lineLabel}`}
                                onClick={() => toggleSpanFold(line.spanKey)}
                            />
                          )
                        })}
                      </div>
                    </Box>
                    {!selectMode && !lucky && readingStarted && continueAt && nextPlace && (
                        <NextChapterButton
                            label={nextNumber === null ? t`Go to ${nextLabel}` : t`Go to ch. ${nextNumber}`}
                            table={chapterTable}
                            head={chapterHead}
                            page={currentChapterPage}
                            place={nextPlace}
                            onGo={() => showChapterInTable(continueAt.chapterId)}
                        />
                    )}
                  </Paper>
                  {chapterPageCount > 1 && (
                      <Group justify="space-between" gap="xs" wrap="wrap">
                        <Text size="xs" c="var(--ink-3)">
                          <Trans>Chapters {currentPageLabel} of {visibleAllCount} matching</Trans>
                        </Text>
                        <Pagination
                            size="sm"
                            value={currentChapterPage}
                            total={chapterPageCount}
                            siblings={isMobile ? 0 : 1}
                            boundaries={1}
                            getItemProps={(page) => {
                              const range = chapterPageLabels[page - 1]
                              return { children: range, 'aria-label': t`Chapters ${range}` }
                            }}
                            onChange={(page) => {
                              setChapterPage(page)
                              selectAnchor.current = null
                              chapterTable?.scrollIntoView({ behavior: scrollBehavior(), block: 'start' })
                            }}
                        />
                      </Group>
                  )}
                </Stack>
            )}
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="files">
          <div className="series-detail-files">
            {tab === 'files' && (
              <Suspense fallback={null}>
                <LazySeriesFilesSection key={seriesId} seriesId={seriesId} />
              </Suspense>
            )}
          </div>
        </Tabs.Panel>
        </div>

        {/* This action lives in the hero, so its dialog must not be deactivated with any tab panel. */}
        {archiveModalOpen && (
          <Suspense fallback={null}>
            <LazyArchiveSeriesDialog
              opened
              onClose={() => {
                setArchiveModalOpen(false)
                setBinRefused(null)
              }}
              title={seriesTitle}
              seriesId={series.id}
              coverUrl={series.coverUrl}
              removeFiles={archiveRemoveFiles}
              onRemoveFilesChange={setArchiveRemoveFiles}
              canRemoveFiles={canDelete}
              loading={archiveSeries.isPending}
              onConfirm={() => archiveCurrent()}
              onConfirmPermanent={binRefused === 'archive' ? () => archiveCurrent(true) : undefined}
              leavingRating={
                ratesProvisionally(series)
                  ? {
                      value: leavingRating,
                      soFar: series.provisionalRating ?? null,
                      onChange: setLeavingRating,
                      breakdown: series.ratingBreakdown ?? null,
                    }
                  : undefined
              }
            />
          </Suspense>
        )}

        {removeFilesModalOpen && (
          <Suspense fallback={null}>
            <LazyRemoveArchivedFilesDialog
              opened
              onClose={() => {
                setRemoveFilesModalOpen(false)
                setBinRefused(null)
              }}
              title={t`Remove the files of ${seriesTitle}?`}
              seriesId={series.id}
              coverUrl={series.coverUrl}
              loading={removeArchivedFiles.isPending}
              onConfirm={() => removeArchivedSeriesFiles()}
              onConfirmPermanent={binRefused === 'archiveFiles' ? () => removeArchivedSeriesFiles(true) : undefined}
            />
          </Suspense>
        )}

        {restoreModalOpen && (
          <Suspense fallback={null}>
            <LazyRestoreSeriesDialog
              opened
              onClose={() => setRestoreModalOpen(false)}
              seriesId={series.id}
              canDownload={canDownload}
              loading={restoreSeries.isPending}
              onRestore={restoreArchived}
            />
          </Suspense>
        )}

        <RemoveOfflineSeriesDialog
            opened={removeOfflineOpen}
            onClose={() => setRemoveOfflineOpen(false)}
            seriesTitle={series.displayTitle}
            chapterCount={offlineSaved}
            bytes={offlineBytes}
            onConfirm={() => {
              setRemoveOfflineOpen(false)
              void removeSeriesOffline(seriesId).catch(() => {})
            }}
        />
        {deleteSeriesModalOpen && (
          <Suspense fallback={null}>
            <LazyRemoveSeriesDialog
              opened
              onClose={() => {
                setDeleteSeriesModalOpen(false)
                setBinRefused(null)
              }}
              title={t`Remove ${seriesTitle}?`}
              seriesIds={[series.id]}
              coverUrl={series.coverUrl}
              deleteFiles={deleteSeriesFiles}
              onDeleteFilesChange={setDeleteSeriesFiles}
              loading={deleteSeries.isPending}
              onConfirm={() => removeSeries()}
              onConfirmPermanent={binRefused === 'series' ? () => removeSeries(true) : undefined}
            />
          </Suspense>
        )}

        {hasGroupSource && groupsOpen && (
          <Suspense fallback={null}>
            <LazySeriesScanlationGroupsModal
              seriesId={seriesId}
              opened
              onClose={() => setGroupsOpen(false)}
              onSaved={() => {
                notify.ok(staticT`Saved. Refreshing chapters to pick up the change.`)
                refresh.mutate(seriesId)
              }}
            />
          </Suspense>
        )}

        {conversionHistory && undoConversionOpen && (
          <Suspense fallback={null}>
            <LazyUndoConversionModal
              opened
              onClose={() => setUndoConversionOpen(false)}
              seriesId={seriesId}
              history={conversionHistory}
            />
          </Suspense>
        )}

        <LazyOverlay open={requestModalOpen}>{(committed, onExited) => (
        <Modal
            opened={committed && requestModalOpen}
            onExitTransitionEnd={onExited}
            onClose={() => setRequestModalOpen(false)}
            title={<ModalHeading title={t`Request chapters of ${seriesTitle}`} />}
        >
          <RequestForm
              chapterStart={requestStart}
              chapterEnd={requestEnd}
              note={requestNote}
              onChapterStart={setRequestStart}
              onChapterEnd={setRequestEnd}
              onNote={setRequestNote}
              pending={createRequest.isPending}
              label={t`Send request`}
              onCancel={() => setRequestModalOpen(false)}
              onSubmit={() =>
                  createRequest.mutate(
                      {
                        kind: 'Chapters',
                        seriesId,
                        chapterStart: requestStart === '' ? null : requestStart,
                        chapterEnd: requestEnd === '' ? null : requestEnd,
                        note: requestNote.trim() || null,
                      },
                      {
                        onSuccess: () => {
                          setRequestModalOpen(false)
                          notify.ok(staticT`Requested, an admin will see it on the Requests page`)
                        },
                      },
                  )
              }
          />
        </Modal>
        )}</LazyOverlay>

        {/* Keyed on the chapter so each open starts a fresh comparison rather than reusing the
            previous chapter's panels. */}
        {pickChapter && (
          <Suspense fallback={null}>
            <LazySourceCompareModal
              key={pickChapter.id}
              seriesId={seriesId}
              mode="pick"
              chapter={pickChapter}
              opened
              onClose={() => setPickChapter(null)}
            />
          </Suspense>
        )}

        {notesPanel && notesChapter && (
          <Suspense fallback={null}>
            <LazyNotesPanel
              key={notesChapter.id}
              opened={notesPanel.open}
              onClose={() => setNotesPanel({ ...notesPanel, open: false })}
              chapterId={notesChapter.id}
              seriesId={seriesId}
              chapterLabel={chapterLabel(notesChapter)}
              spoilerGuard={!(notesChapterRead?.read || notesChapterRead?.watched)}
            />
          </Suspense>
        )}

        {upgradeNowModalOpen && (
          <Suspense fallback={null}>
            <LazyUpgradeNowResultModal
              opened
              result={upgradeNowResult}
              onClose={() => setUpgradeNowModalOpen(false)}
            />
          </Suspense>
        )}
      </Tabs>
      {luckyPill}
    </SurfaceFrame>
  )
}

/**
 * The reading-time estimate's two variable clauses (pace, and whether the sample is series-specific)
 * spelled out per combination, so each stays one full sentence rather than a translated fragment
 * stitched onto untranslated ones.
 */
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
        <Text size="sm" fw={600}>
          <Trans>About {readingTime}</Trans>
        </Text>
        <Text size="xs" c="var(--ink-3)">
          {style === 'scrolling' ? (
              <Trans>{chaptersLeft} at your scrolling pace, {basis}.</Trans>
          ) : (
              <Trans>{chaptersLeft} at your paged pace, {basis}.</Trans>
          )}
        </Text>
      </Stack>
  )
}

/** A comma-separated credit, each name linking to that creator's page. */
const creatorKey = (names: string | null | undefined) =>
  (names ?? '').split(',').map((n) => n.trim().toLowerCase()).filter(Boolean).sort().join('|')

/** Story and art credit the same people, so the Metadata panel shows one row for both. */
function sameCreators(story: string | null | undefined, art: string | null | undefined) {
  const key = creatorKey(story)
  return key !== '' && key === creatorKey(art)
}

// The comma in "BookLive Co., Ltd." is part of the name.
const NAME_COMMA = /,(?!\s*(?:Ltd|Inc|LLC|Co|Corp|GmbH)\b\.?\s*(?:,|$))/i

function CreatorNames({
                        role,
                        names,
                      }: {
  role: 'author' | 'artist' | 'studio'
  names: string
}) {
  const values = names.split(NAME_COMMA).map((n) => n.trim()).filter(Boolean)
  return (
      <Text size="sm" c="var(--ink-2)">
        {values.map((value, i) => (
            <span key={`${i}:${value}`}>
          {i > 0 && ', '}
              <Anchor component={Link} to={`/creator/${encodeURIComponent(value)}?role=${role}`} inherit underline="hover">
            {value}
          </Anchor>
        </span>
        ))}
      </Text>
  )
}

/** Every chapter row, split into whole-numbered chapters and extras when there are extras. */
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

/** One labelled line in the Metadata panel. Separated by a hairline, not boxed. */
function RecordRow({ label, wide, children }: { label: string; wide?: boolean; children: ReactNode }) {
  return (
      <div className="series-record" data-wide={wide || undefined}>
        <Text size="xs" c="var(--ink-3)">
          {label}
        </Text>
        <Text size="sm" c="var(--ink-2)" component="div">
          {children}
        </Text>
      </div>
  )
}
