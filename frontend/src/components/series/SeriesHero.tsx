import {type CSSProperties, type KeyboardEvent as ReactKeyboardEvent, type ReactNode, type Ref, useEffect, useMemo, useRef, useState} from 'react'
import { ActionIcon, Box, Group, Skeleton, Stack, Text, Title, VisuallyHidden } from '@mantine/core'
import { IconAlertTriangle, IconArrowLeft, IconBook, IconChartHistogram, IconCheck, IconChevronDown, IconCircleCheck, IconDownload, IconLayoutGrid } from '../../lib/icons'
import { Link } from 'react-router-dom'
import type { SeriesDto } from '../../api/types'
import { seriesProgressVisual } from '../ui/status'
import { HeroChips } from './HeroChips'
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
import { useCoverColour, useCoverTint } from '../../lib/coverTint'
import {HeroBackdrop} from './HeroBackdrop'
import { MetadataLock } from './MetadataLock'
import { TYPE_LABELS } from '../CatalogueFilters'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { OfflineBanner } from '../OfflineBanner'
import { SeriesChapterMap } from './SeriesChapterMap'
import { useChapterMapOpen } from './heroViews'
import { reduceMotion } from '../../lib/a11yPrefs'
import { fadeInImage } from '../../lib/useImageReveal'
import { Tooltip } from '../ui/Tooltip'

const LIBRARY_FALLBACK = { to: '/library', label: msg`Library` }

function titleWidth(title: string) {
    let width = 0
    for (const ch of title) width += /[ᄀ-ᇿ⺀-꓏가-힯豈-﫿＀-￯]/.test(ch) ? 2 : 1
    return width
}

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
                               strip,
                           }:  {
                             series: SeriesDto; onRate: (value: number | null) => void;
                             onSetReadingStatus?: (status: ReadingStatus) => void; onFinalize: () => void; actions: ReactNode;
                             actionsRef?: Ref<HTMLDivElement>; tabs: ReactNode; readUpTo?: number | null; nextChapter?: string | null;
                             noFileCount?: number; progressFoot?: ReactNode; bundlePending?: boolean;
                             map?:  { continueAt: { chapterId: number; page: number } | null; onShowChapter: (chapterId: number | null) => void };
                             strip?: { id: string; open: boolean; onClose: () => void; content: ReactNode };
                           }) {
    const { t } = useLingui()
    const readTracking = useReadTracking()
    const author = series.authorStory ?? series.authorArt
    const rating = shownRating(series)
    const soFar = isProvisional(series)
    const { data: chapterSummary, isPending: summaryPending } = useSeriesChapterSummary(series.id, !bundlePending)
    const { data: chapters } = useChapters(series.id, !bundlePending && !summaryPending && !chapterSummary)
    const back = useBackTarget(LIBRARY_FALLBACK)
    const label = useLabel()
    useCoverTint(series.coverUrl)
    const heroTint = useCoverColour(series.coverUrl)
    const [stripOpened, setStripOpened] = useState<string | null>(null)
    if (strip?.open && stripOpened !== strip.id) setStripOpened(strip.id)
    const sourceGap = useMemo(() => {
        const total = series?.totalChapters
        let highest: number | null = null
        if (chapters) {
            const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
            if (numbered.length > 0) highest = Math.max(...numbered)
        } else if (chapterSummary?.lastChapterNumber != null) { highest = chapterSummary.lastChapterNumber }
        if (!total || highest === null) return null
        const missing = Math.floor(total - highest)
        if (missing < 1) return null
        return { highest, total, missing }
    }, [series, chapters, chapterSummary?.lastChapterNumber])
    const numbering = useMemo(() => {
        if (chapters) {
            const numbered = chapters.map((c) => c.number).filter((n): n is number => n !== null)
            return { highest: numbered.length > 0 ? Math.max(...numbered) : null, offNumbering: chapters.filter((c) => c.number === null || !Number.isInteger(c.number)).length }
        }
        return { highest: chapterSummary?.lastChapterNumber ?? null, offNumbering: chapterSummary?.offNumberingCount ?? 0 }
    }, [chapters, chapterSummary?.lastChapterNumber, chapterSummary?.offNumberingCount])
    const missingWanted = useMemo(
        () => chapters ? chapters.filter((c) => c.wanted && !c.hasFile && !c.fileRemovedAt).length : (chapterSummary?.totalMissingWanted ?? 0),
        [chapters, chapterSummary?.totalMissingWanted],
    )
    const wantedSwitches = useMemo(() => (chapters ? chapters.filter((c) => c.wanted).length : (chapterSummary?.wantedCount ?? 0)), [chapters, chapterSummary?.wantedCount])
    const fileMissing = useMemo(() => (chapters ? chapters.filter((c) => c.fileMissing).length : (chapterSummary?.fileMissingCount ?? 0)), [chapters, chapterSummary?.fileMissingCount])
    const progress = useMemo(
        () => seriesProgressVisual(series ?? { wantedChapterCount: 0, knownChapterCount: 0, chapterFileCount: 0, readChapterCount: null }, readTracking),
        [series, readTracking],
    )
    const removed = series.removedChapterCount ?? 0
    const downloads = useMemo(
        () =>
            fileMissing === 0 && removed === 0
                ? progress
                : seriesProgressVisual(
                      {
                        ...series, chapterFileCount: Math.max(0, series.chapterFileCount - fileMissing), removedChapterCount: 0,
                        progressHave: Math.max(0, (series.progressHave ?? 0) - fileMissing - removed),
                      },
                      readTracking,
                  ),
        [progress, series, readTracking, fileMissing, removed],
    )
    const totalCount = downloads.total
    const scoped = (series.progressTotal ?? 0) > 0
    const notWanted = scoped ? (series.progressSkipped ?? 0) : progress.nothingWanted ? 0 : Math.max(0, series.knownChapterCount - totalCount)
    const readChapters = scoped && series.progressRead !== undefined ? series.progressRead : series.readChapterCount
    const haveCount = progress.readable
    const readCount = Math.min(readChapters ?? 0, haveCount)
    const { highest = 0, total: listed = 0, missing = 0 } = sourceGap ?? {}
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
    const typeLabel = series.type ? label(TYPE_LABELS[series.type] ?? series.type) : null
    const titleChars = titleWidth(series.displayTitle)
    const [mapOpen, setMapOpen] = useChapterMapOpen()
    const showMap = Boolean(map) && series.knownChapterCount > 0
    const [pulse, setPulse] = useState(0)
    const [entering, setEntering] = useState(false)
    const chipRef = useRef<HTMLButtonElement>(null)
    const [mapIntent, setMapIntent] = useState(false)
    useChapters(series.id, mapIntent)
    useEffect(() => {
        if (!entering) return
        const timer = window.setTimeout(() => setEntering(false), 520)
        return () => window.clearTimeout(timer)
    }, [entering])
    const toggleMap = (open: boolean) => {
        setMapOpen(open)
        if (open && !reduceMotion()) { setEntering(true); setPulse((n) => n + 1) }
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
        <Box className="series-hero" style={heroTint ? ({ '--hero-tint': heroTint } as CSSProperties) : undefined} data-pages={strip?.open || undefined}>
            <HeroBackdrop coverUrl={series.coverUrl} fullCover />
            <div className="series-hero-body">
                <OfflineBanner />
                <Text component={Link} to={back.to} onClick={back.onClick} className="series-hero-back" mb="md" size="sm" fw={600}><IconArrowLeft size={16} />{label(back.label)}</Text>
                <Group className={"series-hero-content"}>
                    <Group align="flex-end" gap={32} wrap="nowrap" className="series-hero-row">
                        {series.coverUrl && (<img {...fadeInImage} className="series-hero-poster" src={series.coverUrl} alt={series.displayTitle} fetchPriority="high" />)}
                        <div className="hero-column hero-continue" style={{ flex: 1, minWidth: 0 }}>
                            <Title
                              order={1} className="series-hero-title" title={series.title}
                              data-length={titleChars > 70 ? 'long' : undefined} style={{ '--title-chars': titleChars } as CSSProperties}
                            >
                                {series.displayTitle}
                                {series.lockedFields.includes('title') && <>{' '}<MetadataLock size={18} /></>}
                            </Title>
                            {author && (<Text component="div" className="hero-meta"> {author} </Text>)}
                            <HeroChips
                              status={series.status} contentRating={series.contentRating} typeLabel={typeLabel}
                              year={series.year != null && series.year > 0 ? series.year : null} hasAnime={series.hasAnime} animeName={series.animeName}
                            />
                            <div className="hero-yours">
                                <Group gap={8} wrap="nowrap" className="hero-rating">
                                    <RatingPanelOpener
                                      panel={{
                                        seriesId: series.id, value: rating, soFar: rating == null ? ratesProvisionally(series) : soFar, finished: series.finished ?? false,
                                        breakdown: series.ratingBreakdown ?? null, onChange: onRate, onClear: () => onRate(null), canEditCategories: true,
                                      }}
                                      target={(toggle, opened) => (<RatingPill value={rating} soFar={soFar} opened={opened} onClick={toggle} onRate={onRate} />)}
                                    />
                                    {rating ? (
                                        <>
                                            {soFar && (
                                                <>
                                                    <Tooltip label={t`Make this my rating`}>
                                                        <ActionIcon size="sm" variant="subtle" color="var(--neutral)" onClick={onFinalize} aria-label={t`Make this my rating`}>
                                                            <IconCheck size={16} />
                                                        </ActionIcon>
                                                    </Tooltip>
                                                </>
                                            )}
                                            <RatingHistoryButton seriesId={series.id} />
                                        </>
                                    ) : null}
                                </Group>
                                {onSetReadingStatus && (<ReadingStatusMenu status={series.readingStatus} auto={series.readingStatusAuto} onChange={onSetReadingStatus} />)}
                            </div>
                            <div ref={actionsRef} className="series-hero-actions hero-actions">{actions}</div>
                        </div>
                    </Group>
                    {strip && (
                        <div
                          className="dstrip-wrap" id={strip.id} data-open={strip.open || undefined} inert={!strip.open || undefined}
                          onKeyDown={(event) => {
                                if (event.key !== 'Escape' || event.defaultPrevented) return
                                event.preventDefault()
                                strip.onClose()
                            }}
                        >
                            <div className="dstrip-clip">{(strip.open || stripOpened === strip.id) && strip.content}</div>
                        </div>
                    )}
                    <Panel className="series-hero-aside series-progress" data-map={mapShown || undefined} data-map-entering={(mapShown && entering) || undefined}>
                        <div className="series-progress-head">
                            <PanelTitle order={2} icon={IconChartHistogram}><Trans>Progress</Trans></PanelTitle>
                            <span className="series-progress-tools">
                            {series.knownChapterCount > 0 && (
                                <ChapterCountsInfo
                                    counts={{
                                      listed: series.knownChapterCount, wanted: totalCount, nothingWanted: downloads.nothingWanted,
                                      notWanted, offNumbering: numbering.offNumbering, fileMissing, highestListed: numbering.highest,
                                      totalChapters: series.totalChapters, totalLocked: series.lockedFields.includes('totalChapters'),
                                      readCount: readTracking ? readChapters : null, readUpTo: readTracking ? readUpTo : null, nextChapter,
                                    }}
                                />
                            )}
                            {showMap && (
                                <button
                                  ref={chipRef} type="button" className="m-chip" data-toggle-map aria-label={t`Chapter map`} aria-expanded={mapShown} aria-controls={mapRegionId}
                                  onPointerEnter={() => setMapIntent(true)} onFocus={() => setMapIntent(true)} onClick={() => toggleMap(!mapShown)}
                                >
                                    {mapShown ? (<><IconChartHistogram size={13} aria-hidden /><Trans>Bars</Trans></>) : (<><IconLayoutGrid size={13} aria-hidden /><Trans>Map</Trans></>)}
                                </button>
                            )}
                            </span>
                        </div>
                        <div className="pv pv-bars" inert={mapShown || undefined}>
                        <div className="pv-in">
                        <div className="hero-bars" data-bars-click={showMap || undefined} onClick={showMap && !mapShown ? () => toggleMap(true) : undefined}>
                            {readTracking && readChapters != null && haveCount > 0 && (
                                <div className="hero-bar-row">
                                    <span className="hero-bar-label"><IconBook size={16} /><Trans>Read</Trans></span>
                                    <span className="hero-bar-figures">
                                        <span className="hero-bar-value tnum">
                                            <Trans>
                                                {readCount} /{' '}
                                                <Plural value={haveCount} one="# chapter" other="# chapters" />
                                            </Trans>
                                        </span>
                                    </span>
                                    <div className="hero-bar" role="progressbar" aria-label={t`Reading progress`} aria-valuemin={0} aria-valuemax={haveCount} aria-valuenow={readCount}>
                                        <div className="hero-bar-fill" data-read style={{ width: `${Math.min(100, (readCount / haveCount) * 100)}%` }} />
                                    </div>
                                </div>
                            )}
                            <div className="hero-bar-row">
                                <span className="hero-bar-label"><IconDownload size={16} /><Trans>On disk</Trans></span>
                                <span className="hero-bar-figures">
                                    {downloads.complete && series.knownChapterCount > 0 && (
                                        <Tooltip label={t`Every wanted chapter is already on disk`}>
                                            <span className="hero-bar-done" role="img" aria-label={t`Every wanted chapter is already on disk`} tabIndex={0}>
                                                <IconCircleCheck size={16} />
                                            </span>
                                        </Tooltip>
                                    )}
                                    <span className="hero-bar-value tnum">
                                        <DownloadsCount
                                          haveCount={downloads.have} totalCount={totalCount} nothingWanted={downloads.nothingWanted} notWanted={notWanted}
                                          allSwitchedOn={wantedSwitches >= totalCount} noneListed={series.knownChapterCount === 0}
                                        />
                                    </span>
                                </span>
                                <div
                                  className="hero-bar" role="progressbar" aria-label={t`Download progress`} aria-valuemin={0}
                                  aria-valuemax={100} aria-valuenow={Math.round(downloads.pct)}
                                >
                                    <div className="hero-bar-fill" data-complete={downloads.complete || undefined} style={{ width: `${downloads.pct}%` }} />
                                </div>
                                {missingWanted > 0 && (
                                    <span className="hero-bar-subline"><span className="hero-wanted tnum"><Plural value={missingWanted} one="# wanted" other="# wanted" /></span></span>
                                )}
                                {removed > 0 && (
                                    <span className="hero-bar-subline tnum">
                                        <Plural
                                            value={removed}
                                            one="# file deleted, not downloaded again"
                                            other="# files deleted, not downloaded again"
                                        />
                                    </span>
                                )}
                                {notWanted > 0 && (
                                    <span className="hero-bar-subline tnum">
                                        <Plural
                                            value={notWanted}
                                            one="# more listed, not wanted"
                                            other="# more listed, not wanted"
                                        />
                                    </span>
                                )}
                            </div>
                            {showMap && (<span className="bars-cue" aria-hidden><Trans>Show chapter map</Trans><IconChevronDown size={12} /></span>)}
                        </div>
                        </div>
                        </div>
                        {showMap && map && (
                            <div className="pv pv-map" id={mapRegionId} inert={!mapShown || undefined} onKeyDown={onMapKeyDown}>
                                <div className="pv-in">
                                    <SeriesChapterMap
                                      seriesId={series.id} open={mapShown} continueAt={map.continueAt}
                                      sourceGap={sourceGap ? { highest: sourceGap.highest, missing: sourceGap.missing } : null}
                                      figures={{
                                          readCount: readTracking && readChapters != null ? readCount : null, diskHave: downloads.have,
                                          diskTotal: totalCount, diskComplete: downloads.complete, missingWanted, notWanted,
                                        }}
                                      pulseKey={pulse} onShowChapter={map.onShowChapter}
                                    />
                                </div>
                            </div>
                        )}
                        {(noFileCount > 0 || sourceGap) && (
                            <Text component="div" size="xs" className="series-source-gap tnum">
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
                                        <Tooltip label={gapExplanation} maw={280} events={{ hover: true, focus: true, touch: true }}>
                                            <span className="series-source-gap-why" tabIndex={0}>
                                                {series.lockedFields.includes('totalChapters') ? (<Trans>Sources go up to ch. {highest}, your total is {listed}.</Trans>) : (<Trans>Sources go up to ch. {highest}, MangaBaka lists {listed}.</Trans>)}
                                                <VisuallyHidden> {gapExplanation}</VisuallyHidden>
                                            </span>
                                        </Tooltip>
                                    )}
                                </span>
                            </Text>
                        )}
                        {progressFoot}
                    </Panel>
                    <Box className="series-hero-tabs">{tabs}</Box>
                </Group>
            </div>
        </Box>
    )
}

function DownloadsCount({ haveCount, totalCount, nothingWanted, notWanted, allSwitchedOn, noneListed }:  { haveCount: number; totalCount: number; nothingWanted: boolean; notWanted: number; allSwitchedOn: boolean; noneListed: boolean }) {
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

export function SeriesHeroSkeleton() {
    return (
        <div aria-hidden>
        <Box className="series-hero" data-loading>
            <div className="series-hero-body">
                <OfflineBanner />
                <Skeleton h={14} w={84} mb="md" />
                <Group className="series-hero-content">
                    <Group align="stretch" gap={32} wrap="nowrap" className="series-hero-row">
                        <Skeleton className="series-hero-poster" radius="var(--radius-hero)" />
                        <Stack gap={0} style={{ flex: 1, minWidth: 0 }}>
                            <Skeleton h={58} w="62%" mt="auto" />
                            <Skeleton h={14} w="38%" mt="md" />
                            <Group gap={8} mt="md">{[84, 64, 72].map((w) => (<Skeleton key={w} h={28} w={w} radius="var(--radius-control)" />))}</Group>
                            <Skeleton h={36} w={360} maw="100%" mt={20} radius="var(--radius-control)" />
                        </Stack>
                    </Group>
                    <Panel className="series-hero-aside">
                        <Skeleton h={16} w={110} />
                        {[0, 1].map((i) => (
                            <div key={i}>
                                <Group justify="space-between" mt="lg"> <Skeleton h={12} w={64} /> <Skeleton h={12} w={96} /> </Group>
                                <Skeleton h={5} mt={10} radius="xl" />
                            </div>
                        ))}
                        <Skeleton h={12} w="60%" mt="lg" />
                    </Panel>
                    <Group gap={28} className="series-hero-tabs" pb={12}>{[72, 86, 64, 58, 70].map((w) => (<Skeleton key={w} h={12} w={w} />))}</Group>
                </Group>
            </div>
        </Box>
        <div className="series-tab-stage">
        <div className="series-body">
            <div className="series-split">
                <Panel><Skeleton h={16} w={96} mb="lg" />{['96%', '88%', '92%', '80%', '90%', '54%'].map((w, i) => (<Skeleton key={i} h={10} w={w} mb={12} />))}</Panel>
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
