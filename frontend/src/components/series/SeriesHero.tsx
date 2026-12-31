import {type CSSProperties, type KeyboardEvent as ReactKeyboardEvent, type ReactNode, type Ref, useEffect, useLayoutEffect, useMemo, useRef, useState} from 'react'
import { ActionIcon, Box, Group, Skeleton, Stack, Text, Title, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { IconAlertTriangle, IconArrowLeft, IconBook, IconChartHistogram, IconCheck, IconChevronDown, IconCircleCheck, IconDownload, IconLayoutGrid } from '../../lib/icons'
import { Link } from 'react-router-dom'
import type { SeriesDto } from '../../api/types'
import { seriesProgressVisual } from '../ui/status'
import { HeroChips } from './HeroChips'
import { HeroPoster, type HandedCover } from './HeroPoster'
import { ChapterCountsInfo } from './ChapterCountsInfo'
import { useReadTracking } from '../../api/reader'
import { useChapters } from '../../api/hooks'
import { useSeriesChapterSummary } from '../../api/bundles'
import { isProvisional, ratesProvisionally, shownRating } from '../../lib/rating'
import { RatingPill } from './RatingPill'
import { RatingPanelOpener } from './RatingPanelOpener'
import { RatingHistoryButton } from './RatingHistoryButton'
import { ReadingStatusMenu } from './ReadingStatus'
import type { ReadingStatus } from '../ui/status'
import { msg } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useLabel } from '../../i18n-context'
import { useBackTarget } from '../../lib/navHistory'
import { useCoverTint, useSampledCover } from '../../lib/coverTint'
import {HeroBackdrop} from './HeroBackdrop'
import { MetadataLock } from './MetadataLock'
import { TYPE_LABELS } from '../CatalogueFilters'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { OfflineBanner } from '../OfflineBanner'
import { SeriesChapterMap } from './SeriesChapterMap'
import { useChapterMapOpen } from './heroViews'
import { reduceMotion } from '../../lib/a11yPrefs'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { Tooltip } from '../ui/Tooltip'
import { ProgressBar } from '../ui/ProgressBar'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { FinishedFigures, ReadingSpans } from './FinishedPanel'
import { ReadBar, SwapText } from './ReadMove'
import type { ReadingShown } from './readingShown'

/** Where the back link points for a series nobody navigated to: a bookmark, or a pasted link. */
const LIBRARY_FALLBACK = { to: '/library', label: msg`Library` }

/**
 * Wherever you came from, not a fixed destination: reached from Discover with a panel full of
 * filters, this walks back to that panel with the filters still on it. The library is only the
 * fallback for a series opened cold, from a bookmark or a fresh tab.
 */
function HeroBack() {
    const label = useLabel()
    const back = useBackTarget(LIBRARY_FALLBACK)
    return (
        // Arrow inside the link, not beside it: the arrow is the part of this people aim at.
        <Text
            component={Link}
            to={back.to}
            onClick={back.onClick}
            className="series-hero-back"
            mb="md"
            size="sm"
            fw={600}
        >
            <IconArrowLeft size={16} />
            {label(back.label)}
        </Text>
    )
}

/** A title's length in half-em units: CJK and full-width characters set about twice as wide as Latin ones. */
function titleWidth(title: string) {
    let width = 0
    for (const ch of title) width += /[ᄀ-ᇿ⺀-꓏가-힯豈-﫿＀-￯]/.test(ch) ? 2 : 1
    return width
}

/**
 * The masthead of a series page: the art, the poster, the identity, and the row of actions and
 * tabs that sit under it.
 *
 * Deliberately presentational. `actions` and `tabs` arrive as nodes so every mutation, permission
 * check and modal stays in pages/series, which is what keeps this file readable while the page
 * it serves is not.
 *
 * The backdrop is the series' own poster filled to the band and lightly blurred, with a corner
 * falloff and two scrims over it rather than one flat wash. The recipe, and the reason a flat wash
 * looks like a smudge, are in docs/agent-notes/design-system.md.
 */
export function SeriesHero({
                               series,
                               onRate,
                               onSetReadingStatus,
                               onFinalize,
                               actions,
                               actionsRef,
                               tabs,
                               readUpTo = null,
                               nextChapter = null,
                               noFileCount = 0,
                               progressFoot = null,
                               bundlePending = false,
                               map,
                               onShowMissing,
                               strip,
                               handed,
                               reading,
                           }: {
    series: SeriesDto
    onRate: (value: number | null) => void
    /** Sets the user's reading status; omitted, the status chip is not drawn. */
    onSetReadingStatus?: (status: ReadingStatus) => void
    /** Makes a "so far" score the rating. */
    onFinalize: () => void
    actions: ReactNode
    /** The row the actions sit in, for measuring whether they fit on one line. */
    actionsRef?: Ref<HTMLDivElement>
    tabs: ReactNode
    /** Highest chapter number read, for the counts popover. */
    readUpTo?: number | null
    /** Label of the chapter the Read button opens. */
    nextChapter?: string | null
    /** Chapters whose file is gone from disk, for the Progress card's warning line. */
    noFileCount?: number
    /** The Progress card's last line: how long you have been reading and how long is left. */
    progressFoot?: ReactNode
    /** True while the series page bundle is still in flight, so chapter fallback waits. */
    bundlePending?: boolean
    /** Offers the chapter map in the Progress card. `continueAt` is where Read opens. */
    map?: {
        continueAt: { chapterId: number; page: number } | null
        onShowChapter: (chapterId: number | null) => void
    }
    /** Opens the Chapters tab on the chapters without a file, or on those whose file is gone. */
    onShowMissing?: (filter: 'missing' | 'fileMissing') => void
    /** The Last pages strip under the title column; its toggle is the segment on the Read button. */
    strip?: { id: string; open: boolean; onClose: () => void; content: ReactNode }
    /** What the page before this one showed of the series, until the real cover is there. */
    handed?: HandedCover | null
    /** The reading progress to draw, for the page that moves it. Without it the panel counts from `series`. */
    reading?: ReadingShown
}) {
    const { t } = useLingui()
    const phone = usePhoneWidth()
    const readTracking = useReadTracking()
    const author = series.authorStory ?? series.authorArt
    const rating = shownRating(series)
    const soFar = isProvisional(series)
    const { data: chapterSummary, isPending: summaryPending } = useSeriesChapterSummary(series.id, !bundlePending)
    const { data: chapters } = useChapters(series.id, !bundlePending && !summaryPending && !chapterSummary)
    const label = useLabel()
    useCoverTint(series.coverUrl)
    // The band's own tint, on every ground: the Cover tint ground's --ground-tint is only set when
    // that ground is chosen.
    const sampled = useSampledCover(series.coverUrl)
    const heroTint = sampled?.tint ?? null
    // The strip's pages load only once it is first opened, then stay so closing it can animate.
    const [stripOpened, setStripOpened] = useState<string | null>(null)
    if (strip?.open && stripOpened !== strip.id) setStripOpened(strip.id)

    /**
     * How far the linked sources fall short of the chapter count MangaBaka reports.
     *
     * The progress total includes the gap (it is MangaBaka's total), so this line says why the
     * Downloads bar cannot reach 100% from the sources linked here.
     *
     * Compared by highest chapter NUMBER, never the row count: sources list specials and one-shots
     * MangaBaka doesn't count, so a count reads "ahead" (365 rows against a reported 119) on a
     * series that is really three chapters short.
     */
    const sourceGap = useMemo(() => {
        const total = series?.totalChapters
        let highest: number | null = null
        if (chapters) {
            const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
            if (numbered.length > 0) highest = Math.max(...numbered)
        } else if (chapterSummary?.lastChapterNumber != null) {
            highest = chapterSummary.lastChapterNumber
        }
        if (!total || highest === null) return null

        // Under a whole chapter short is not a gap: a source ending on 6.5 against a listed 7 is the
        // same run, and the warning would otherwise say "roughly 0 chapters" are missing.
        const missing = Math.floor(total - highest)
        if (missing < 1) return null

        return { highest, total, missing }
    }, [series, chapters, chapterSummary?.lastChapterNumber])

    const numbering = useMemo(() => {
        if (chapters) {
            const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
            return {
                highest: numbered.length > 0 ? Math.max(...numbered) : null,
                offNumbering: chapters.filter((c) => c.number === null || !Number.isInteger(c.number)).length,
            }
        }
        return {
            highest: chapterSummary?.lastChapterNumber ?? null,
            offNumbering: chapterSummary?.offNumberingCount ?? 0,
        }
    }, [chapters, chapterSummary?.lastChapterNumber, chapterSummary?.offNumberingCount])

    // Wanted chapters with no file yet, queued or not; the page's download button excludes the queued ones.
    const missingWanted = useMemo(
        () =>
            chapters
                ? chapters.filter((c) => c.wanted && !c.hasFile && !c.fileRemovedAt).length
                : (chapterSummary?.totalMissingWanted ?? 0),
        [chapters, chapterSummary?.totalMissingWanted],
    )

    // The total also counts chapters that have (or had) a file with Wanted off, so it only says
    // "wanted" when every one of them has the switch on, or it disagrees with the Wanted filter.
    const wantedSwitches = useMemo(
        () => (chapters ? chapters.filter((c) => c.wanted).length : (chapterSummary?.wantedCount ?? 0)),
        [chapters, chapterSummary?.wantedCount],
    )

    // The server counts a file the health scan found missing as obtained; the Chapters tab does not.
    const fileMissing = useMemo(
        () => (chapters ? chapters.filter((c) => c.fileMissing).length : (chapterSummary?.fileMissingCount ?? 0)),
        [chapters, chapterSummary?.fileMissingCount],
    )
    const progress = useMemo(
        () =>
            seriesProgressVisual(
                series ?? { wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null },
                readTracking,
            ),
        [series, readTracking],
    )
    // On disk leaves those chapters out; reading progress still counts them.
    const removed = series.removedChapterCount ?? 0
    const downloads = useMemo(
        () =>
            fileMissing === 0
                ? progress
                : seriesProgressVisual(
                      {
                          ...series,
                          chapterFileCount: Math.max(0, series.chapterFileCount - fileMissing),
                          progressHave: Math.max(0, (series.progressHave ?? 0) - fileMissing),
                      },
                      readTracking,
                  ),
        [progress, series, readTracking, fileMissing],
    )

    // Hoisted out of the JSX below: Lingui names a placeholder after the expression only when that
    // expression is a plain identifier, so `progress.have` would extract as {0} and tell a translator
    // nothing about what goes in the slot. The defaults on the gap are never rendered, since every
    // use of them sits behind `sourceGap &&`; they are here to keep the destructure typed as numbers.
    const totalCount = downloads.total
    const scoped = (series.progressTotal ?? 0) > 0
    // The scoped total leaves out what was switched off and says how many; the wanted-total fallback
    // has to work it out, or a series with unwanted chapters reads 100% beside a longer Chapters tab.
    const notWanted = scoped
        ? (series.progressSkipped ?? 0)
        : progress.nothingWanted
          ? 0
          : Math.max(0, series.knownChapterCount - totalCount)
    const readChapters = scoped && series.progressRead !== undefined ? series.progressRead : series.readChapterCount
    // Reading counts what is downloaded, as the reader's own progress does, less chapters switched
    // off and not read; On disk below says how many are wanted, and the reader's tooltip how many
    // are in the series.
    const haveCount = reading?.readable ?? progress.readable
    // A chapter read whose file has since gone is still read, but not among the downloaded ones.
    const readCount = reading?.read ?? Math.min(readChapters ?? 0, haveCount)
    const readBefore = reading?.from ?? null
    const ending = reading?.ending ?? null
    const stage = reading?.stage ?? 3
    const finished = ending?.state === 'finished'
    // The panel of a finished series, once the moment that leads to it is that far.
    const finishedRows = finished && stage >= 2
    const panelRef = useRef<HTMLDivElement>(null)
    const heightBefore = useRef(0)
    const growing = useRef<Animation | null>(null)
    useLayoutEffect(() => {
        const panel = panelRef.current
        if (!reading?.finishing || !panel) {
            heightBefore.current = 0
            return
        }
        const running = growing.current?.playState === 'running'
        const from = running ? panel.offsetHeight : heightBefore.current
        growing.current?.cancel()
        const height = panel.offsetHeight
        heightBefore.current = height
        if (from === 0 || from === height) return
        growing.current = panel.animate(
            [
                { height: `${from}px`, overflow: 'clip' },
                { height: `${height}px`, overflow: 'clip' },
            ],
            { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS },
        )
    }, [reading?.finishing, stage])
    const { highest = 0, total: listed = 0, missing = 0 } = sourceGap ?? {}
    // Named as the Chapters tab names it, so both lines share one translated message.
    const fileMissingFilterCount = noFileCount
    const gapExplanation = series.lockedFields.includes('totalChapters') ? (
        <Trans>
            Your sources only reach chapter {highest}, but the total you set is {listed}. Roughly{' '}
            <Plural value={missing} one="# chapter" other="# chapters" /> can't be downloaded from the
            sources linked here. Link another source to close the gap.
        </Trans>
    ) : (
        <Trans>
            Your sources only reach chapter {highest}, but MangaBaka lists {listed}. Roughly{' '}
            <Plural value={missing} one="# chapter" other="# chapters" /> can't be downloaded from the
            sources linked here. Link another source to close the gap.
        </Trans>
    )

    // Through the same label map as the Discover modal, so the type reads the same (and in the
    // reader's language) on a result and on the series it becomes.
    const typeLabel = series.type ? label(TYPE_LABELS[series.type] ?? series.type) : null

    const titleChars = titleWidth(series.displayTitle)

    // Map or Bars, one choice for every series. Opening it from here pulses the current cell once
    // and staggers the rows in; a page that loads with it open just shows it.
    const [mapOpen, setMapOpen] = useChapterMapOpen()
    const showMap = Boolean(map) && series.knownChapterCount > 0
    const [pulse, setPulse] = useState(0)
    const [entering, setEntering] = useState(false)
    const chipRef = useRef<HTMLButtonElement>(null)
    // Fetched when a pointer or focus reaches the chip, so the map usually opens on its cells
    // rather than on a placeholder that resizes the panel a second time.
    const [mapIntent, setMapIntent] = useState(false)
    useChapters(series.id, mapIntent)
    useEffect(() => {
        if (!entering) return
        const timer = window.setTimeout(() => setEntering(false), 520)
        return () => window.clearTimeout(timer)
    }, [entering])
    const toggleMap = (open: boolean) => {
        setMapOpen(open)
        if (open && !reduceMotion()) {
            setEntering(true)
            setPulse((n) => n + 1)
        }
    }
    const onMapKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
        if (event.key !== 'Escape' || event.defaultPrevented) return
        event.preventDefault()
        toggleMap(false)
        chipRef.current?.focus()
    }
    const mapRegionId = `chapter-map-${series.id}`
    const mapShown = showMap && mapOpen

    return (
        <Box
            className="series-hero"
            style={heroTint ? ({ '--hero-tint': heroTint } as CSSProperties) : undefined}
            data-tint-late={sampled?.late || undefined}
            data-pages={strip?.open || undefined}
        >
            <div className="series-hero-ground">
                <HeroBackdrop coverUrl={series.coverUrl} fullCover />
            </div>

            <div className="series-hero-body">
                <OfflineBanner />
                <HeroBack />

                <Group className={"series-hero-content"}>

                    <Group align="flex-end" gap={32} wrap="nowrap" className="series-hero-row">
                        <HeroPoster cover={series.coverUrl ?? null} title={series.displayTitle} handed={handed} />

                        <div className="hero-column hero-continue" style={{ flex: 1, minWidth: 0 }}>
                            <Title
                                order={1}
                                className="series-hero-title"
                                title={series.title}
                                data-length={titleChars > 70 ? 'long' : undefined}
                                style={{ '--title-chars': titleChars } as CSSProperties}
                            >
                                {series.displayTitle}
                                {series.lockedFields.includes('title') && <>{' '}<MetadataLock size={18} /></>}
                            </Title>

                            {author && (
                                <Text component="div" className="hero-meta">
                                    {author}
                                </Text>
                            )}

                            <HeroChips
                                status={series.status}
                                contentRating={series.contentRating}
                                typeLabel={typeLabel}
                                year={series.year != null && series.year > 0 ? series.year : null}
                                hasAnime={series.hasAnime}
                                animeName={series.animeName}
                            />

                            <div className="hero-yours">
                                <Group gap={8} wrap="nowrap" className="hero-rating">
                                    <RatingPanelOpener
                                        panel={{
                                            seriesId: series.id,
                                            value: rating,
                                            soFar: rating == null ? ratesProvisionally(series) : soFar,
                                            finished: series.finished ?? false,
                                            breakdown: series.ratingBreakdown ?? null,
                                            onChange: onRate,
                                            onClear: () => onRate(null),
                                            canEditCategories: true,
                                        }}
                                        target={(toggle, opened) => (
                                            <RatingPill value={rating} soFar={soFar} opened={opened} onClick={toggle} onRate={onRate} />
                                        )}
                                    />
                                    {rating ? (
                                        <>
                                            {soFar && (
                                                <>
                                                    <Tooltip label={t`Make this my rating`}>
                                                        <ActionIcon
                                                            size="sm"
                                                            variant="subtle"
                                                            color="var(--neutral)"
                                                            onClick={onFinalize}
                                                            aria-label={t`Make this my rating`}
                                                        >
                                                            <IconCheck size={16} />
                                                        </ActionIcon>
                                                    </Tooltip>
                                                </>
                                            )}
                                            <RatingHistoryButton seriesId={series.id} />
                                        </>
                                    ) : null}
                                </Group>
                                {onSetReadingStatus && (
                                    <ReadingStatusMenu
                                        status={series.readingStatus}
                                        auto={series.readingStatusAuto}
                                        onChange={onSetReadingStatus}
                                    />
                                )}
                            </div>

                            <div ref={actionsRef} className="series-hero-actions hero-actions">{actions}</div>
                        </div>
                    </Group>
                    {strip && (
                        <div
                            className="dstrip-wrap"
                            id={strip.id}
                            data-open={strip.open || undefined}
                            inert={!strip.open || undefined}
                            onKeyDown={(event) => {
                                if (event.key !== 'Escape' || event.defaultPrevented) return
                                event.preventDefault()
                                strip.onClose()
                            }}
                        >
                            <div className="dstrip-clip">{(strip.open || stripOpened === strip.id) && strip.content}</div>
                        </div>
                    )}
                    {/* Your state on the series, beside its identity the way the Discover modal puts the
                        add card: what you have read, what is on disk, and anything wrong with either. */}
                    <Panel
                        ref={panelRef}
                        className="series-hero-aside series-progress"
                        data-map={mapShown || undefined}
                        data-map-entering={(mapShown && entering) || undefined}
                        data-ending={ending?.state}
                        data-finishing={reading?.finishing || undefined}
                    >
                        <div className="panel-title-row series-progress-head">
                            {finished ? (
                                <PanelTitle key="finished" order={2} icon={IconCircleCheck}>
                                    <Trans>Finished</Trans>
                                </PanelTitle>
                            ) : ending ? (
                                <PanelTitle key="again" order={2} icon={IconBook}>
                                    <Trans>Reading again</Trans>
                                </PanelTitle>
                            ) : (
                                <PanelTitle key="progress" order={2} icon={IconChartHistogram}>
                                    <Trans>Progress</Trans>
                                </PanelTitle>
                            )}
                            <span className="series-progress-tools">
                            {series.knownChapterCount > 0 && (
                                <ChapterCountsInfo
                                    counts={{
                                        listed: series.knownChapterCount,
                                        wanted: totalCount,
                                        nothingWanted: downloads.nothingWanted,
                                        notWanted,
                                        offNumbering: numbering.offNumbering,
                                        fileMissing,
                                        highestListed: numbering.highest,
                                        totalChapters: series.totalChapters,
                                        totalLocked: series.lockedFields.includes('totalChapters'),
                                        readCount: readTracking ? readChapters : null,
                                        readUpTo: readTracking ? readUpTo : null,
                                        nextChapter,
                                    }}
                                />
                            )}
                            {showMap && (
                                <button
                                    ref={chipRef}
                                    type="button"
                                    className="m-chip"
                                    data-toggle-map
                                    aria-label={t`Chapter map`}
                                    aria-expanded={mapShown}
                                    aria-controls={mapRegionId}
                                    onPointerEnter={() => setMapIntent(true)}
                                    onFocus={() => setMapIntent(true)}
                                    onClick={() => toggleMap(!mapShown)}
                                >
                                    {mapShown ? (
                                        <>
                                            <IconChartHistogram size={13} aria-hidden />
                                            <Trans>Bars</Trans>
                                        </>
                                    ) : (
                                        <>
                                            <IconLayoutGrid size={13} aria-hidden />
                                            <Trans>Map</Trans>
                                        </>
                                    )}
                                </button>
                            )}
                            </span>
                        </div>
                        <div className="pv pv-bars" inert={mapShown || undefined}>
                        <div className="pv-in">
                        <div
                            className="hero-bars"
                            data-bars-click={showMap || undefined}
                            onClick={showMap && !mapShown ? () => toggleMap(true) : undefined}
                        >
                            {(reading ? reading.read !== null : readTracking && readChapters != null) && haveCount > 0 && (
                                <div className="hero-bar-row">
                                    <span className="hero-bar-label">
                                        <IconBook size={16} />
                                        <Trans>Read</Trans>
                                    </span>
                                    <span className="hero-bar-figures">
                                        <span className="hero-bar-value">
                                            {finishedRows ? (
                                                <Plural value={haveCount} one="# chapter" other="# chapters" />
                                            ) : (
                                                <SwapText
                                                    old={
                                                        readBefore === null ? null : (
                                                            <ReadCount readCount={readBefore} haveCount={haveCount} />
                                                        )
                                                    }
                                                >
                                                    <ReadCount readCount={readCount} haveCount={haveCount} />
                                                </SwapText>
                                            )}
                                        </span>
                                    </span>
                                    <ReadBar value={readCount} max={haveCount} from={readBefore} size={6} className="hero-bar" />
                                </div>
                            )}
                            {finishedRows && ending && <FinishedFigures ending={ending} />}
                            {!finishedRows && <div className="hero-bar-row">
                                <span className="hero-bar-label">
                                    <IconDownload size={16} />
                                    <Trans>On disk</Trans>
                                </span>
                                <span className="hero-bar-figures">
                                    {downloads.complete && series.knownChapterCount > 0 && (
                                        <Tooltip label={t`Every wanted chapter is already on disk`}>
                                            <span className="hero-bar-done" role="img" aria-label={t`Every wanted chapter is already on disk`} tabIndex={0}>
                                                <IconCircleCheck size={16} />
                                            </span>
                                        </Tooltip>
                                    )}
                                    <span className="hero-bar-value">
                                        <DownloadsCount
                                            haveCount={downloads.have}
                                            totalCount={totalCount}
                                            nothingWanted={downloads.nothingWanted}
                                            notWanted={notWanted}
                                            allSwitchedOn={wantedSwitches >= totalCount}
                                            noneListed={series.knownChapterCount === 0}
                                        />
                                    </span>
                                </span>
                                <ProgressBar
                                    kind="disk"
                                    value={downloads.have}
                                    max={totalCount}
                                    rest={series.monitored ? missingWanted : 0}
                                    size={6}
                                    className="hero-bar"
                                />
                                {missingWanted > 0 && (
                                    <span className="hero-bar-subline">
                                        <span className="hero-wanted">
                                            <Plural value={missingWanted} one="# wanted" other="# wanted" />
                                        </span>
                                    </span>
                                )}
                                {removed > 0 && (
                                    <span className="hero-bar-subline">
                                        <Plural
                                            value={removed}
                                            one="# file deleted, not downloaded again"
                                            other="# files deleted, not downloaded again"
                                        />
                                    </span>
                                )}
                                {notWanted > 0 && (
                                    <span className="hero-bar-subline">
                                        <Plural
                                            value={notWanted}
                                            one="# more listed, not wanted"
                                            other="# more listed, not wanted"
                                        />
                                    </span>
                                )}
                            </div>}
                            {showMap && (
                                <span className="bars-cue" aria-hidden>
                                    <Trans>Show chapter map</Trans>
                                    <IconChevronDown size={12} />
                                </span>
                            )}
                        </div>
                        </div>
                        </div>
                        {showMap && map && (
                            <div className="pv pv-map" id={mapRegionId} inert={!mapShown || undefined} onKeyDown={onMapKeyDown}>
                                <div className="pv-in">
                                    <SeriesChapterMap
                                        seriesId={series.id}
                                        open={mapShown}
                                        continueAt={map.continueAt}
                                        sourceGap={sourceGap ? { highest: sourceGap.highest, missing: sourceGap.missing } : null}
                                        figures={{
                                            readCount: readTracking && readChapters != null ? readCount : null,
                                            readTotal: haveCount,
                                            diskHave: downloads.have,
                                            diskTotal: totalCount,
                                            diskComplete: downloads.complete,
                                            diskWanted: !downloads.nothingWanted && wantedSwitches >= totalCount,
                                            missingWanted,
                                            notWanted,
                                        }}
                                        pulseKey={pulse}
                                        onShowChapter={map.onShowChapter}
                                    />
                                    {removed > 0 && (
                                        <p className="series-map-removed">
                                            <Plural
                                                value={removed}
                                                one="# file deleted, not downloaded again"
                                                other="# files deleted, not downloaded again"
                                            />
                                        </p>
                                    )}
                                </div>
                            </div>
                        )}
                        {/* A phone's card leaves out the lines under the bars, except what waits on you. */}
                        {phone && onShowMissing && !finishedRows && (missingWanted > 0 || noFileCount > 0) && (
                            <div className="series-attention">
                                {missingWanted > 0 && (
                                    <UnstyledButton onClick={() => onShowMissing('missing')}>
                                        <IconDownload size={16} aria-hidden />
                                        <Plural value={missingWanted} one="# wanted" other="# wanted" />
                                    </UnstyledButton>
                                )}
                                {noFileCount > 0 && (
                                    <UnstyledButton onClick={() => onShowMissing('fileMissing')}>
                                        <IconAlertTriangle size={16} aria-hidden />
                                        <span>
                                            <Plural
                                                value={fileMissingFilterCount}
                                                one="# chapter has no file on disk."
                                                other="# chapters have no file on disk."
                                            />
                                        </span>
                                    </UnstyledButton>
                                )}
                            </div>
                        )}
                        {/* One line for everything wrong with the files, not a card: a one-chapter gap
                            was the loudest block on the page. The why of the gap is a hover or tap away. */}
                        {!finishedRows && (noFileCount > 0 || sourceGap) && (
                            <Text component="div" size="xs" className="series-source-gap">
                                <IconAlertTriangle size={16} aria-hidden />
                                <span>
                                    {noFileCount > 0 && (
                                        <Plural
                                            value={fileMissingFilterCount}
                                            one="# chapter has no file on disk."
                                            other="# chapters have no file on disk."
                                        />
                                    )}
                                    {noFileCount > 0 && sourceGap && ' '}
                                    {sourceGap && (
                                        <Tooltip
                                            label={gapExplanation}
                                            maw={280}
                                            events={{ hover: true, focus: true, touch: true }}
                                        >
                                            <span className="series-source-gap-why" tabIndex={0}>
                                                {series.lockedFields.includes('totalChapters') ? (
                                                    <Trans>Sources go up to ch. {highest}, your total is {listed}.</Trans>
                                                ) : (
                                                    <Trans>Sources go up to ch. {highest}, MangaBaka lists {listed}.</Trans>
                                                )}
                                                <VisuallyHidden> {gapExplanation}</VisuallyHidden>
                                            </span>
                                        </Tooltip>
                                    )}
                                </span>
                            </Text>
                        )}
                        {ending && (finishedRows || !finished) ? <ReadingSpans ending={ending} /> : progressFoot}
                    </Panel>
                    {/* After the panel, not inside the title column: once the panel stacks, the tabs
                        have to sit on the content they switch, not above the panel. */}
                    <Box className="series-hero-tabs">{tabs}</Box>
                </Group>
            </div>
        </Box>
    )
}

function ReadCount({ readCount, haveCount }: { readCount: number; haveCount: number }) {
    return (
        <Trans>
            {readCount} /{' '}
            <Plural value={haveCount} one="# chapter" other="# chapters" />
        </Trans>
    )
}

/** The Downloads line. Its own component so its counts keep the names the catalogue knows them by. */
function DownloadsCount({
    haveCount,
    totalCount,
    nothingWanted,
    notWanted,
    allSwitchedOn,
    noneListed,
}: {
    haveCount: number
    totalCount: number
    nothingWanted: boolean
    notWanted: number
    allSwitchedOn: boolean
    noneListed: boolean
}) {
    if (noneListed) return <Trans>No chapters listed</Trans>
    if (nothingWanted) {
        return (
            <Trans>
                {haveCount} /{' '}
                <Plural value={totalCount} one="# chapter" other="# chapters" />{' '}
                listed, none wanted
            </Trans>
        )
    }
    if (notWanted > 0 && allSwitchedOn) {
        return (
            <Trans>
                {haveCount} /{' '}
                <Plural value={totalCount} one="# wanted" other="# wanted" />
            </Trans>
        )
    }
    return (
        <Trans>
            {haveCount} /{' '}
            <Plural value={totalCount} one="# chapter" other="# chapters" />
        </Trans>
    )
}

/**
 * The band's own shape while the series loads, so the page lands in place instead of jumping from a
 * spinner. The way back and, when the last page handed them over, the cover and the title are there already.
 */
export function SeriesHeroSkeleton({ handed }: { handed?: HandedCover | null } = {}) {
    return (
        <div>
        <Box className="series-hero" data-loading>
            <div className="series-hero-body">
                <OfflineBanner />
                <HeroBack />
                <Group className="series-hero-content" aria-hidden={!handed?.title}>
                    <Group align="stretch" gap={32} wrap="nowrap" className="series-hero-row">
                        <HeroPoster cover={undefined} handed={handed} />
                        <Stack gap={0} className="hero-column" style={{ flex: 1, minWidth: 0 }}>
                            {handed?.title ? (
                                <Title
                                    order={1}
                                    className="series-hero-title"
                                    mt="auto"
                                    data-length={titleWidth(handed.title) > 70 ? 'long' : undefined}
                                    style={{ '--title-chars': titleWidth(handed.title) } as CSSProperties}
                                >
                                    {handed.title}
                                </Title>
                            ) : (
                                <Skeleton h={58} w="62%" mt="auto" />
                            )}
                            <Skeleton h={14} w="38%" mt="md" />
                            <Group gap={8} mt="md" className="hero-chips">
                                {[84, 64, 72].map((w) => (
                                    <Skeleton key={w} h={28} w={w} radius="var(--radius-control)" />
                                ))}
                            </Group>
                            <Skeleton h={36} w={360} maw="100%" mt={20} radius="var(--radius-control)" visibleFrom="sm" />
                            {/* Rating and status, Read, and the row of side actions, as a phone has them. */}
                            <Box hiddenFrom="sm" style={{ clear: 'both' }}>
                                {[46, 44, 42].map((h) => (
                                    <Skeleton key={h} h={h} mt={h === 46 ? 14 : 8} radius="var(--radius-control)" />
                                ))}
                            </Box>
                        </Stack>
                    </Group>
                    <Panel className="series-hero-aside">
                        <Skeleton h={16} w={110} visibleFrom="sm" />
                        {[0, 1].map((i) => (
                            <div key={i}>
                                <Group justify="space-between" mt="lg">
                                    <Skeleton h={12} w={64} />
                                    <Skeleton h={12} w={96} />
                                </Group>
                                <Skeleton h={5} mt={10} radius="xl" />
                            </div>
                        ))}
                        <Skeleton h={12} w="60%" mt="lg" />
                    </Panel>
                    <Group gap={28} className="series-hero-tabs" pb={12}>
                        {[72, 86, 64].map((w) => (
                            <Skeleton key={w} h={12} w={w} />
                        ))}
                    </Group>
                </Group>
            </div>
        </Box>
        <div className="series-tab-stage" aria-hidden>
        <div className="series-body">
            <div className="series-split">
                <Panel>
                    <Skeleton h={16} w={96} mb="lg" />
                    {['96%', '88%', '92%', '80%', '90%', '54%'].map((w, i) => (
                        <Skeleton key={i} h={10} w={w} mb={12} />
                    ))}
                </Panel>
                <Panel>
                    <Skeleton h={16} w={84} mb="lg" />
                    {[0, 1, 2].map((i) => (
                        <Group key={i} justify="space-between" py="sm" wrap="nowrap">
                            <Skeleton h={10} w="22%" />
                            <Skeleton h={10} w="26%" />
                            <Skeleton h={10} w="8%" />
                            <Skeleton h={18} w={32} radius="xl" />
                        </Group>
                    ))}
                </Panel>
            </div>
        </div>
        </div>
        </div>
    )
}
