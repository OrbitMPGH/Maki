import { startTransition, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useParams, useSearchParams } from 'react-router-dom'
import { plural, t as staticT } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { useMediaQuery } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { useSeriesAnimeResume } from '../../api/animeResume'
import { invalidateKeys } from '../../api/apiHelpers'
import { useSeriesChapterSummary, useSeriesPageBundle } from '../../api/bundles'
import {
  useChapters,
  useRecommendationDetail,
  useRootFolders,
  useSeriesAfter,
  useSeriesDetail,
  useSeriesFilesSummary,
  useSeriesQueue,
  useSeriesQueueChapters,
  useSourceMappings,
  useSources,
  useUiSettings,
} from '../../api/hooks'
import { useSeriesNoteCounts } from '../../api/notes'
import { useSeriesConversion } from '../../api/pageConversion'
import { queueByChapter, queueChapterIds } from '../../api/queuePatch'
import { useContinueReading, useReadTracking, useSeriesReadProgress, warmReaderCredits } from '../../api/reader'
import { useSeriesReadingStats } from '../../api/seriesReadingStats'
import type { ChapterDto } from '../../api/types'
import {
  scanReasonSummary,
  useSeriesUpgradeScanStatus,
  useTorrentProposals,
  useUpgradeProfiles,
} from '../../api/upgrades'
import { useAuth } from '../../auth/AuthProvider'
import {
  chapterLabel,
  finishedHighWater,
  isSkipped,
  readLanguagesOf,
  readStateOf,
  volumeQueueState,
  type VolumeQueueState,
} from '../../components/series/chapterTable'
import { useSeriesLastPages } from '../../components/series/SeriesLastPages'
import { seriesProgressVisual } from '../../components/ui/status'
import { formatDateTime, formatDecimal } from '../../format'
import { useLabel } from '../../i18n-context'
import { useConnectivity } from '../../lib/connectivity'
import { useDocumentTitle } from '../../lib/documentTitle'
import { usePageLabel } from '../../lib/navHistory'
import { pwaSupported } from '../../lib/pwa/serviceWorker'
import { whenIdle } from '../../lib/routePreload'
import { notifications } from '../../lib/toast'
import { useOfflineChapters } from '../../pwa/offlineChapters'
import { caughtUpHere } from '../reader/endScreen'
import { chapterFilters, isSpecial } from './chapterFilters'
import { LazySeriesFilesSection, type Tab, TABS } from './shared'
import { useReadingReturn } from './useReadingReturn'

const NO_CHAPTER_IDS: number[] = []

/**
 * What the parts of the series page share: the address, the open tab, everything the server answers,
 * who may do what, and the few things worked out from it that more than one part shows.
 *
 * Every request of the page itself is made here, in this order, so a part never decides when something loads.
 */
export function useSeriesPage() {
  const renderLabel = useLabel()
  const { t, i18n } = useLingui()
  const { id } = useParams()
  const seriesId = Number(id)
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
  const changeTab = (value: string | null) => {
    if (!value || !TABS.includes(value as Tab)) return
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
  const {
    data: series,
    isLoading: seriesQueryLoading,
    isPlaceholderData: onlyListRow,
    error: seriesError,
    refetch: refetchSeries,
  } = useSeriesDetail(seriesId, bundleReady)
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
  // Registered sources are cached with staleTime Infinity, so this is a lookup, not a fetch per row.
  const { data: sources } = useSources()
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
  const isLoading = (seriesQueryLoading || pageBundlePending) && !series
  // The library's row of the series draws the page at once, but it can't say where the reader is or what
  // is wanted: the first button would be another one for a moment. What depends on that waits, except
  // offline, where the row may be all there is.
  const offline = useConnectivity() === 'offline'
  const settled = offline || !(onlyListRow || (pageBundlePending && (!continueKnown || !(chapterSummary || chapters))))
  const lastPages = useSeriesLastPages(seriesId, series?.contentRating, bundleReady && Boolean(continueAt))
  // Read opens this chapter, so its credit page search starts while the page is looked at.
  useEffect(() => {
    if (continueAt?.chapterId != null) warmReaderCredits(continueAt.chapterId)
  }, [continueAt?.chapterId])
  const { data: filesSummary } = useSeriesFilesSummary(seriesId, bundleReady)
  // Fetched once the page settles, so a switch to Files does not leave a blank gap while it loads.
  useEffect(() => (bundleReady ? whenIdle(LazySeriesFilesSection.preload) : undefined), [bundleReady])
  // Only worth asking once there is an anime to have finished, and only meaningful with read
  // tracking on: the callout's own "Read ch. N" action needs somewhere to record progress.
  const { data: animeResume } = useSeriesAnimeResume(
      seriesId,
      bundleReady && readTracking && Boolean(series?.animeStart || series?.animeEnd),
  )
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
  const canSaveOffline = pwaSupported()
  const { records: offlineRecords, progress: offlineProgress } = useOfflineChapters()
  const { offlineSaved, offlineBytes } = useMemo(() => {
    const mine = [...offlineRecords.values()].filter((r) => r.seriesId === seriesId)
    return { offlineSaved: mine.length, offlineBytes: mine.reduce((sum, r) => sum + r.bytes, 0) }
  }, [offlineRecords, seriesId])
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
  const { data: rootFolders } = useRootFolders()
  const { data: upgradeProfiles } = useUpgradeProfiles()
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
  const { can, me, singleUser } = useAuth()
  const { data: conversionHistory } = useSeriesConversion(seriesId, bundleReady && can('Admin'))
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
  // Already in cache: the sources section below this page fetches the same query. Two enabled
  // mappings is the floor for "find better copy" having anything to show.
  const canManageSources = can('ManageSources')
  const { data: sourceMappings } = useSourceMappings(seriesId, bundleReady && canManageSources)
  const enabledMappings = (sourceMappings ?? []).filter((m) => m.enabled).length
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

  /** Highest chapter number the library knows about, null when nothing is numbered yet. */
  const lastChapterNumber = useMemo(() => {
    if (chapters === undefined) return chapterSummary?.lastChapterNumber ?? null
    const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
    return numbered.length === 0 ? null : Math.max(...numbered)
  }, [chapters, chapterSummary?.lastChapterNumber])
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

  const readingStarted = readTracking && ((series?.progressRead ?? series?.readChapterCount ?? 0) > 0 || (continueAt?.page ?? 0) > 0)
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

  const fileMissingFilterCount = filterCounts.fileMissing
  // Nothing left to read here, by the reader's own rule, so no time to finish either: the estimate
  // counts on to the series' full length.
  const readable = series?.progressReadable ?? 0
  const stillWanted =
      chapters !== undefined
        ? chapters.filter((c) => c.wanted && !c.hasFile && !c.fileRemovedAt).length
        : (chapterSummary?.totalMissingWanted ?? 0)
  const caughtUp = readable > 0 && caughtUpHere(readable - (series?.progressRead ?? 0), readable, readable + stillWanted)
  const readTimeEstimate = caughtUp ? null : (series?.readTimeEstimate ?? null)
  const archived = series?.archivedAt != null
  const archivedReason = archived ? t`Archived series are not checked against sources. Restore it first.` : null
  const readName =
    continueAt && continueAt.page > 0
      ? nextChapter
        ? t`Continue reading ${nextChapter}`
        : t`Continue reading`
      : nextChapter
        ? t`Read ${nextChapter}`
        : t({ message: 'Read', context: 'open to read' })
  const readOfDownloaded = progress.read === null ? null : Math.min(progress.read, progress.readable)

  // While the series is read again, the bar and its count are about that reading. Read marks keep their own.
  const ending = series?.ending ?? null
  const reading = useReadingReturn({
    seriesId,
    ready: series !== undefined && continueKnown,
    read: ending?.reread && readOfDownloaded !== null ? ending.reread.read : readOfDownloaded,
    readable: ending?.reread?.total ?? progress.readable,
    continueAt: continueAt ?? null,
    readName,
    nextChapter,
    foot: { finishedAt: caughtUp && series?.finished ? (readingStats?.lastReadAt ?? null) : null, estimate: readTimeEstimate },
    ending,
  })
  const { data: afterKnown, isFetching: afterAsked } = useSeriesAfter(
    seriesId,
    ending?.last?.finishedAt ?? null,
    bundleReady && ending?.state === 'finished',
  )
  // Null from when the page opened says nothing about a series finished since.
  const afterThis = afterKnown === null && afterAsked ? undefined : afterKnown
  const { data: ui } = useUiSettings()
  // The rails these two come from can be switched off under Settings.
  const showStory = ui?.seriesSections?.related !== false
  const showFeel = ui?.seriesSections?.similar !== false
  /** What to read after it: undefined while it is asked for, null when there is nothing. */
  const after = useMemo(() => {
    if (!afterThis) return afterThis
    const picks = afterThis.picks.filter((p) => (p.kind === 'story' ? showStory : p.kind === 'feel' ? showFeel : true))
    return picks.length > 0 ? { ...afterThis, picks } : null
  }, [afterThis, showStory, showFeel])

  return {
    id,
    seriesId,
    tab,
    changeTab,
    isMobile,
    pageBundlePending,
    bundleReady,
    belowFoldReady,
    chapters,
    chaptersFailed,
    chaptersError,
    refetchChapters,
    series,
    seriesError,
    refetchSeries,
    isLoading,
    settled,
    providerDetail,
    providerTags,
    sources,
    readTracking,
    readingStats,
    progressRows,
    continueAt,
    continueKnown,
    lastPages,
    filesSummary,
    animeResume,
    readProgress,
    readStateFor,
    noteCounts,
    canSaveOffline,
    offlineRecords,
    offlineProgress,
    offlineSaved,
    offlineBytes,
    queueByChapterId,
    volumeQueueStates,
    torrentDownloads,
    rootFolders,
    upgradeProfiles,
    scanning,
    can,
    me,
    singleUser,
    conversionHistory,
    canDownload,
    canEditMetadata,
    // With one library folder there is nowhere to move it to.
    canChangeFolder: canEditMetadata && (rootFolders?.length ?? 0) > 1,
    canDelete,
    canArchive,
    pendingProposal,
    volumeHold,
    holdUntil,
    holdThrough,
    canManageSources,
    sourceMappings,
    enabledMappings,
    hasGroupSource,
    filters,
    progress,
    hasSpecials,
    unlinkedFilesOnDisk,
    missingWanted,
    allWantedOnDisk,
    lastChapterNumber,
    highestReadChapter,
    readingStarted,
    nextChapter,
    filterCounts,
    fileMissingFilterCount,
    readTimeEstimate,
    archived,
    archivedReason,
    readName,
    readOfDownloaded,
    reading,
    after,
  }
}

export type SeriesPage = ReturnType<typeof useSeriesPage>
