import '../../styles/reader.css'
import { ActionIcon, Divider, Group, Progress, Text, Tooltip, VisuallyHidden } from '@mantine/core'
import {
  IconArrowLeft,
  IconBookmark,
  IconBookmarkFilled,
  IconChevronLeft,
  IconChevronRight,
  IconEyeOff,
  IconKeyboard,
  IconLayoutGrid,
  IconMaximize,
  IconMinimize,
  IconMinus,
  IconNote,
  IconPlayerPause,
  IconPlayerPlay,
  IconPlus,
  IconSettings,
  IconSquareHalf,
  IconZoomIn,
  IconZoomOut,
  IconZoomReset,
} from '../../lib/icons'
import { memo, Suspense, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { PrefsSource, ReaderManifest } from '../../api/reader'
import type { ReadingProfile } from '../../api/readingProfiles'
import type { PrefsSelection, ReaderPrefs } from './prefs'
import { setCompareHeld, useCompareHeld } from './compareHold'
import { useEnhanceEngine } from './enhanceRuntime'
import PageScrubber from './PageScrubber'
import { OVERLAY_Z } from './overlayZ'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyBoundary } from '../../components/LazyOverlay'

const LazyReaderSettings = retryableLazy(() => import('./ReaderSettings'))
import { isPendingPhase, useEnhancePhaseLabel, type EnhancePhase } from './ServerEnhanceStatus'
import { formatReadingTime, serverChapterLabel } from '../../format'
import { timeLeft } from './endScreen'
import { AUTO_SCROLL_MAX, AUTO_SCROLL_MIN } from './useAutoScroll'
import { useReaderBack } from './useReaderBack'
import { useShortcutBindings, type ShortcutActionId } from '../../lib/shortcuts'
import { useFormatCombo } from '../../lib/shortcutLabels'

/**
 * Props for a control that can't act right now. A native `disabled` button gets no hover or focus,
 * so its tooltip saying what it does could never open; this keeps both and makes a press do nothing.
 */
function inert(off: boolean, onClick: () => void) {
  return {
    'data-disabled': off || undefined,
    'aria-disabled': off || undefined,
    onClick: off ? undefined : onClick,
  }
}

export interface AutoScrollControls {
  on: boolean
  level: number
  onToggle: () => void
  onLevel: (level: number) => void
}

function ReaderToolbar({
  manifest,
  page,
  pageLabel,
  onSeek,
  onPrevChapter,
  onNextChapter,
  prefs,
  onPrefs,
  autoLayout = false,
  selection,
  onSelection,
  source,
  autoProfileId,
  profiles,
  fullscreen,
  onToggleFullscreen,
  zoom,
  zoomMax,
  onZoomIn,
  onZoomOut,
  onZoomReset,
  incognito,
  onIncognito,
  readingCounted,
  bookmarked,
  bookmarkedPages,
  bookmarkDisabled,
  onToggleBookmark,
  noteCount,
  notesOpen,
  onToggleNotes,
  stripOpen,
  onToggleStrip,
  visible,
  onHold,
  onTapZonesShown,
  onReveal,
  onShortcuts,
  serverEnhancing = false,
  enhancedPages,
  upscalingPages,
  enhancePhase = null,
  thumbs = [],
  shownTo,
  autoScroll,
  pageWindow,
  hiddenCredits,
}: {
  manifest: ReaderManifest
  page: number
  /** The page counter's text: one number, or a range when a double-page spread is up. */
  pageLabel: string
  onSeek: (page: number) => void
  onPrevChapter: () => void
  onNextChapter: () => void
  prefs: ReaderPrefs
  onPrefs: (patch: Partial<ReaderPrefs>) => void
  /** The layout on screen was picked by webtoon detection, not by any setting. */
  autoLayout?: boolean
  selection: PrefsSelection
  onSelection: (selection: PrefsSelection) => void
  source: PrefsSource
  autoProfileId: number | null
  profiles: ReadingProfile[]
  fullscreen: boolean
  onToggleFullscreen: () => void
  zoom: number
  zoomMax: number
  onZoomIn: () => void
  onZoomOut: () => void
  onZoomReset: () => void
  incognito: boolean
  onIncognito: (value: boolean) => void
  /** Whether this chapter is being counted as read on screen; ReaderPage owns the rule. */
  readingCounted: boolean
  bookmarked: boolean
  /** Every bookmarked page of the chapter, flagged on the slider. */
  bookmarkedPages?: ReadonlySet<number>
  /** Offline: a toggle cannot be queued and replayed safely. */
  bookmarkDisabled: boolean
  onToggleBookmark: () => void
  /** Visible notes on this chapter, from the manifest. */
  noteCount: number
  notesOpen: boolean
  onToggleNotes: () => void
  stripOpen: boolean
  onToggleStrip: () => void
  visible: boolean
  /** Keeps the auto-hide from pulling the chrome out from under an open menu or the cursor. */
  onHold: (held: boolean) => void
  /** The tap zone settings opened or closed, so the reader draws the zones on the page. */
  onTapZonesShown?: (shown: boolean) => void
  /** Brings the chrome up; called when a keyboard user tabs onto a control while it is hidden. */
  onReveal: () => void
  onShortcuts: () => void
  /** A server method is in use, so pages can show the server's upscale even without the browser engine. */
  serverEnhancing?: boolean
  /** Pages the server has upscaled; the ones ahead are marked on the slider like a video's buffer. */
  enhancedPages?: ReadonlySet<number>
  /** Pages the server is upscaling right now, pulsing on the slider. */
  upscalingPages?: ReadonlySet<number>
  /** Where the server upscale of the pages on screen stands, shown on the compare button. */
  enhancePhase?: EnhancePhase | null
  /** Thumbnail URL per page, shown above the slider under the pointer. */
  thumbs?: string[]
  /** The last page on screen, past `page` when a spread shows two. */
  shownTo?: number
  /** Continuous mode's auto-scroll, which takes the zoom buttons' place there. */
  autoScroll?: AutoScrollControls
  /** The pages the reader shows when credit pages are left out: the first one's index and how many. */
  pageWindow?: { first: number; count: number }
  /** Credit pages left out of this chapter, and a way to show them, for the settings panel. */
  hiddenCredits?: { count: number; cut: boolean; onShow: () => void } | null
}) {
  const { t } = useLingui()
  const shortcutBindings = useShortcutBindings()
  const formatCombo = useFormatCombo()
  // A tooltip names the first key bound to its action, or just the action once nothing is.
  const withKey = (label: string, id: ShortcutActionId) => {
    const combo = shortcutBindings[id][0]
    if (!combo) return label
    const key = formatCombo(combo, { rtl: prefs.direction === 'rtl' })
    return t({ message: `${label} (${key})`, comment: 'A button tooltip followed by the keyboard key that does the same' })
  }

  // The slider and the chapter chevrons mirror in RTL: the left chevron goes to the next chapter,
  // so each chevron's disabled state follows the chapter it actually opens.
  const rtl = prefs.direction === 'rtl'
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [settingsLoaded, setSettingsLoaded] = useState(false)
  const handleSettingsOpenChange = (open: boolean) => {
    if (open) setSettingsLoaded(true)
    setSettingsOpen(open)
  }

  const enhanceOn = prefs.enhance !== 'off'
  const engineStatus = useEnhanceEngine(enhanceOn).status
  const compareHeld = useCompareHeld()
  const phaseLabel = useEnhancePhaseLabel()
  const phaseShort = enhancePhase
    ? {
        queued: t`Waiting`,
        working: t`Upscaling`,
        loading: t`Loading`,
        done: t`Upscaled`,
        failed: t`Not upscaled`,
      }[enhancePhase]
    : null

  // Shared between the tooltip and the icon button's own aria-label, which say the same thing.
  const backChapterLabel = rtl ? t`Next chapter` : t`Previous chapter`
  const forwardChapterLabel = rtl ? t`Previous chapter` : t`Next chapter`

  // The cursor over a bar, keyboard focus inside one, or the settings popover all keep it up.
  const [hovered, setHovered] = useState(false)
  const [focused, setFocused] = useState(false)
  useEffect(() => {
    onHold(hovered || focused || settingsOpen)
  }, [hovered, focused, settingsOpen, onHold])

  // On a phone the scrubber has a row of its own above the tools (reader.css). It renders first
  // there so Tab order matches the rows.
  const stacked = useMediaQuery('(max-width: 36em)')
  // What sits above the bottom bar clears it by --reader-bottom-bar. On a phone a crowded tools
  // row wraps and the bar grows, so the variable follows the bar's measured height.
  const bottomBar = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const bar = bottomBar.current
    if (!bar || typeof ResizeObserver === 'undefined') return
    const root = document.documentElement
    const publish = () => {
      const below = parseFloat(getComputedStyle(bar).paddingBottom) || 0
      root.style.setProperty('--reader-bottom-bar', `${Math.round(bar.offsetHeight - below)}px`)
    }
    publish()
    const observer = new ResizeObserver(publish)
    observer.observe(bar)
    return () => {
      observer.disconnect()
      root.style.removeProperty('--reader-bottom-bar')
    }
  }, [])

  // Only keyboard focus counts: a button clicked with the mouse keeps focus, and holding the chrome
  // for that would stop it ever auto-hiding again.
  const barFocus = {
    onFocus: (event: React.FocusEvent) => {
      if (!(event.target as HTMLElement).matches(':focus-visible')) return
      setFocused(true)
      onReveal()
    },
    onBlur: (event: React.FocusEvent<HTMLElement>) => {
      if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setFocused(false)
    },
  }

  const left = timeLeft(manifest, page)
  const chapterLeft = left ? formatReadingTime(left.chapter) : ''
  const seriesLeft = left?.series != null ? formatReadingTime(left.series) : null

  // How much of the series is left, on the same footing as the series page: downloaded chapters as
  // the denominator, completed ones as the numerator.
  const chaptersRead = Math.min(
    manifest.seriesChapterCount,
    manifest.seriesReadCount + (readingCounted ? 1 : 0),
  )
  // Only worth saying when the series is longer than what's on disk; otherwise it just repeats the
  // denominator next to it.
  const moreInSeries = manifest.seriesWantedCount > manifest.seriesChapterCount
  const { seriesChapterCount, seriesWantedCount } = manifest
  const seriesProgressTooltip = moreInSeries
    ? t`${chaptersRead} of ${seriesChapterCount} downloaded chapters read, ${seriesWantedCount} in the series`
    : t`${chaptersRead} of ${seriesChapterCount} downloaded chapters read`

  const notedPages = useMemo(() => new Set(manifest.notedPages ?? []), [manifest.notedPages])
  const back = useReaderBack(manifest.seriesId)

  // Clicks on the bars must not fall through to the page-turn zones behind them.
  const stop = (event: React.MouseEvent) => event.stopPropagation()

  const scrubber = (
    <PageScrubber
      count={pageWindow?.count ?? manifest.pageCount}
      first={pageWindow?.first}
      page={page}
      shownTo={shownTo ?? page}
      rtl={rtl}
      onSeek={onSeek}
      enhanced={enhancedPages}
      upscaling={upscalingPages}
      noted={notedPages}
      bookmarked={bookmarkedPages}
      thumbs={thumbs}
    />
  )

  return (
    <>
      <div
        className="reader-bar reader-bar-top"
        data-visible={visible}
        onClick={stop}
        onMouseEnter={() => setHovered(true)}
        onMouseLeave={() => setHovered(false)}
        {...barFocus}
      >
        <Group gap="var(--reader-top-gap)" wrap="nowrap" px={{ base: 'xs', xs: 'md' }} h="100%">
          <ActionIcon
            component={Link}
            to={back.to}
            onClick={back.onClick}
            variant="subtle"
            color="gray"
            aria-label={back.label}
          >
            <IconArrowLeft size={20} />
          </ActionIcon>
          <div style={{ minWidth: 0, flex: 1 }}>
            <Text fz="var(--type-body)" fw={600} truncate>
              {manifest.seriesTitle}
            </Text>
            <Group gap={8} wrap="nowrap" align="center" className="reader-bar-subtitle" style={{ minWidth: 0 }}>
              <Text fz="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
                {serverChapterLabel(manifest.label)}
              </Text>
              {manifest.seriesChapterCount > 0 && (
                <Tooltip label={seriesProgressTooltip} withArrow zIndex={OVERLAY_Z}>
                  {/* The series meter, not the page one: the bottom bar's slider is this chapter. */}
                  <Group gap={6} wrap="nowrap" align="center" className="reader-series-readout" style={{ minWidth: 0 }}>
                    <Divider orientation="vertical" mr={2} />
                    {/* On a phone the count says what it counts instead: the word and a bare count
                        ran under the notes button. */}
                    <Text
                      fz="xs"
                      c="var(--ink-2)"
                      fw={600}
                      visibleFrom="xs"
                      hiddenFrom="sm"
                      style={{ whiteSpace: 'nowrap' }}
                    >
                      <Trans>Series</Trans>
                    </Text>
                    <Text fz="xs" c="var(--ink-2)" fw={600} visibleFrom="sm" style={{ whiteSpace: 'nowrap' }}>
                      <Trans>Series progress</Trans>
                    </Text>
                    <Progress
                      value={(chaptersRead / manifest.seriesChapterCount) * 100}
                      color="var(--brand)"
                      size="xs"
                      className="reader-series-meter"
                      aria-label={t`Chapters read in this series`}
                    />
                    <Text fz="xs" c="var(--ink-3)" hiddenFrom="xs" className="tnum" style={{ whiteSpace: 'nowrap' }}>
                      {chaptersRead < seriesChapterCount ? (
                        plural(seriesChapterCount, {
                          one: `${chaptersRead}/# read`,
                          other: `${chaptersRead}/# read`,
                        })
                      ) : (
                        <Plural value={seriesChapterCount} one="all # read" other="all # read" />
                      )}
                    </Text>
                    <Text fz="xs" c="var(--ink-3)" visibleFrom="xs" truncate className="tnum">
                      {chaptersRead < seriesChapterCount ? (
                        plural(seriesChapterCount, {
                          one: `${chaptersRead} of # read`,
                          other: `${chaptersRead} of # read`,
                        })
                      ) : (
                        <Plural value={seriesChapterCount} one="all # read" other="all # read" />
                      )}
                      {moreInSeries && (
                        <>
                          {', '}
                          <Plural value={seriesWantedCount} one="# in series" other="# in series" />
                        </>
                      )}
                    </Text>
                  </Group>
                </Tooltip>
              )}
            </Group>
          </div>
          {enhanceOn && (serverEnhancing || (engineStatus !== 'unsupported' && engineStatus !== 'broken')) && (
            <Group gap={6} wrap="nowrap" className="reader-compare" data-phase={enhancePhase ?? undefined}>
              {phaseShort && (
                <Text visibleFrom="sm" fz="xs" c="var(--ink-3)" className="reader-compare-phase" aria-hidden>
                  {phaseShort}
                </Text>
              )}
              <Tooltip
                label={
                  enhancePhase ? (
                    <>
                      <div>{phaseLabel(enhancePhase)}</div>
                      <div>{withKey(t`Hold to compare with the original`, 'reader.compare')}</div>
                    </>
                  ) : (
                    withKey(t`Hold to compare with the original`, 'reader.compare')
                  )
                }
                withArrow
                zIndex={OVERLAY_Z}
              >
                <ActionIcon
                  className="reader-compare-button"
                  data-busy={isPendingPhase(enhancePhase) || undefined}
                  variant={compareHeld ? 'light' : 'subtle'}
                  color="gray"
                  aria-label={t`Hold to compare`}
                  aria-pressed={compareHeld}
                  style={{ touchAction: 'none', userSelect: 'none', WebkitTouchCallout: 'none' }}
                  onPointerDown={(event) => {
                    event.currentTarget.setPointerCapture?.(event.pointerId)
                    setCompareHeld(true)
                  }}
                  onPointerUp={() => setCompareHeld(false)}
                  onPointerCancel={() => setCompareHeld(false)}
                  onLostPointerCapture={() => setCompareHeld(false)}
                  onPointerLeave={() => setCompareHeld(false)}
                  onKeyDown={(event) => {
                    if ((event.key === ' ' || event.key === 'Enter') && !event.repeat) {
                      event.preventDefault()
                      setCompareHeld(true)
                    }
                  }}
                  onKeyUp={(event) => {
                    if (event.key === ' ' || event.key === 'Enter') setCompareHeld(false)
                  }}
                  onBlur={() => setCompareHeld(false)}
                  onContextMenu={(event) => event.preventDefault()}
                >
                  <IconSquareHalf size={20} />
                </ActionIcon>
              </Tooltip>
            </Group>
          )}
          {incognito && (
            <Tooltip label={t`Incognito, this session isn't being recorded`} withArrow zIndex={OVERLAY_Z}>
              <IconEyeOff size={20} opacity={0.7} />
            </Tooltip>
          )}
          <Tooltip label={t`Notes`} withArrow zIndex={OVERLAY_Z}>
            <ActionIcon
              variant={notesOpen ? 'light' : 'subtle'}
              color="gray"
              w="auto"
              miw={28}
              px={noteCount > 0 ? 6 : 0}
              onClick={onToggleNotes}
              aria-label={noteCount > 0 ? t`Notes (${noteCount})` : t`Notes`}
              aria-expanded={notesOpen}
            >
              <IconNote size={18} />
              {noteCount > 0 && (
                <span className="tnum" style={{ marginInlineStart: 4, fontSize: 12 }}>
                  {noteCount}
                </span>
              )}
            </ActionIcon>
          </Tooltip>
          <Tooltip
            label={
              bookmarkDisabled
                ? t`Bookmarks need a connection`
                : bookmarked
                  ? t`Remove bookmark`
                  : t`Bookmark this page`
            }
            withArrow
            zIndex={OVERLAY_Z}
          >
            <ActionIcon
              variant="subtle"
              color={bookmarked ? 'var(--brand)' : 'gray'}
              {...inert(bookmarkDisabled, onToggleBookmark)}
              aria-label={t`Toggle bookmark`}
            >
              {bookmarked ? <IconBookmarkFilled size={20} /> : <IconBookmark size={20} />}
            </ActionIcon>
          </Tooltip>
        </Group>
      </div>

      <div
        ref={bottomBar}
        className="reader-bar reader-bar-bottom"
        data-visible={visible}
        onClick={stop}
        onMouseEnter={() => setHovered(true)}
        onMouseLeave={() => setHovered(false)}
        {...barFocus}
      >
        <Group className="reader-bar-row" gap="var(--reader-bar-gap)" wrap="nowrap" px="md" h="100%">
          {stacked && scrubber}
          <Tooltip label={backChapterLabel} withArrow zIndex={OVERLAY_Z}>
            <ActionIcon
              variant="subtle"
              color="gray"
              {...inert(
                (rtl ? manifest.nextChapterId : manifest.previousChapterId) === null,
                rtl ? onNextChapter : onPrevChapter,
              )}
              aria-label={backChapterLabel}
            >
              <IconChevronLeft size={20} />
            </ActionIcon>
          </Tooltip>

          {!stacked && scrubber}

          {/* Hidden on a phone when the zoom pair is up: the tools row has no room left for it, and
              the scrubber row above already shows the page. */}
          <Tooltip
            label={
              left && (
                <>
                  <div>{t`About ${chapterLeft} left in this chapter`}</div>
                  {seriesLeft != null && <div>{t`About ${seriesLeft} left in the series`}</div>}
                </>
              )
            }
            disabled={!left}
            withArrow
            zIndex={OVERLAY_Z}
          >
            <Text
              visibleFrom={prefs.mode !== 'vertical' ? 'xs' : undefined}
              fz="xs"
              c="var(--ink-3)"
              style={{ whiteSpace: 'nowrap', fontVariantNumeric: 'tabular-nums' }}
            >
              {pageLabel} / {pageWindow?.count ?? manifest.pageCount}
            </Text>
          </Tooltip>

          <Tooltip label={forwardChapterLabel} withArrow zIndex={OVERLAY_Z}>
            <ActionIcon
              variant="subtle"
              color="gray"
              {...inert(
                (rtl ? manifest.previousChapterId : manifest.nextChapterId) === null,
                rtl ? onPrevChapter : onNextChapter,
              )}
              aria-label={forwardChapterLabel}
            >
              <IconChevronRight size={20} />
            </ActionIcon>
          </Tooltip>

          <Tooltip label={withKey(t`Page thumbnails`, 'reader.thumbnails')} withArrow zIndex={OVERLAY_Z}>
            <ActionIcon
              variant={stripOpen ? 'light' : 'subtle'}
              color="gray"
              onClick={onToggleStrip}
              aria-label={t`Toggle page thumbnails`}
            >
              <IconLayoutGrid size={20} />
            </ActionIcon>
          </Tooltip>

          {settingsLoaded ? (
            <LazyBoundary
              onError={() => {
                setSettingsLoaded(false)
                setSettingsOpen(false)
              }}
            >
              <Suspense
                fallback={
                  <ActionIcon variant={settingsOpen ? 'light' : 'subtle'} color="gray" aria-label={t`Reader settings`}>
                    <IconSettings size={20} />
                  </ActionIcon>
                }
              >
                <LazyReaderSettings
                  opened={settingsOpen}
                  onOpenedChange={handleSettingsOpenChange}
                  manifest={manifest}
                  prefs={prefs}
                  onPrefs={onPrefs}
                  autoLayout={autoLayout}
                  selection={selection}
                  onSelection={onSelection}
                  source={source}
                  autoProfileId={autoProfileId}
                  profiles={profiles}
                  incognito={incognito}
                  onIncognito={onIncognito}
                  previewSrc={thumbs[page]}
                  onTapZonesShown={onTapZonesShown}
                  hiddenCredits={hiddenCredits}
                />
              </Suspense>
            </LazyBoundary>
          ) : (
            <ActionIcon
              variant="subtle"
              color="gray"
              onClick={() => handleSettingsOpenChange(true)}
              aria-label={t`Reader settings`}
            >
              <IconSettings size={20} />
            </ActionIcon>
          )}

          {/* No keyboard on a touch screen, so nothing for this to list there. */}
          <Tooltip label={withKey(t`Keyboard shortcuts`, 'reader.shortcuts')} withArrow zIndex={OVERLAY_Z}>
            <ActionIcon
              variant="subtle"
              color="gray"
              className="reader-shortcuts-button"
              onClick={onShortcuts}
              aria-label={t`Keyboard shortcuts`}
            >
              <IconKeyboard size={20} />
            </ActionIcon>
          </Tooltip>

          {prefs.mode === 'vertical' && autoScroll && (
            <Group gap={2} wrap="nowrap">
              {autoScroll.on && (
                <Tooltip label={withKey(t`Slower`, 'reader.autoScrollSlower')} withArrow zIndex={OVERLAY_Z}>
                  <ActionIcon
                    variant="subtle"
                    color="gray"
                    {...inert(autoScroll.level <= AUTO_SCROLL_MIN, () => autoScroll.onLevel(autoScroll.level - 1))}
                    aria-label={t`Scroll slower`}
                  >
                    <IconMinus size={18} />
                  </ActionIcon>
                </Tooltip>
              )}
              <Tooltip label={withKey(autoScroll.on ? t`Stop auto-scroll` : t`Auto-scroll`, 'reader.autoScroll')} withArrow zIndex={OVERLAY_Z}>
                <ActionIcon
                  variant={autoScroll.on ? 'light' : 'subtle'}
                  color="gray"
                  onClick={autoScroll.onToggle}
                  aria-label={autoScroll.on ? t`Stop auto-scroll` : t`Auto-scroll`}
                  aria-pressed={autoScroll.on}
                >
                  {autoScroll.on ? <IconPlayerPause size={20} /> : <IconPlayerPlay size={20} />}
                </ActionIcon>
              </Tooltip>
              {autoScroll.on && (
                <>
                  <Text
                    fz="xs"
                    c="var(--ink-3)"
                    w="2ch"
                    ta="center"
                    style={{ fontVariantNumeric: 'tabular-nums' }}
                  >
                    <span aria-hidden>{autoScroll.level}</span>
                    <VisuallyHidden>{t`Speed ${autoScroll.level} of ${AUTO_SCROLL_MAX}`}</VisuallyHidden>
                  </Text>
                  <Tooltip label={withKey(t`Faster`, 'reader.autoScrollFaster')} withArrow zIndex={OVERLAY_Z}>
                    <ActionIcon
                      variant="subtle"
                      color="gray"
                      {...inert(autoScroll.level >= AUTO_SCROLL_MAX, () => autoScroll.onLevel(autoScroll.level + 1))}
                      aria-label={t`Scroll faster`}
                    >
                      <IconPlus size={18} />
                    </ActionIcon>
                  </Tooltip>
                </>
              )}
            </Group>
          )}

          {/* Continuous has no zoom buttons, only a way back from a pinch. */}
          {zoom !== 1 && (
            <Tooltip label={withKey(t`Reset zoom`, 'reader.zoomReset')} withArrow zIndex={OVERLAY_Z}>
              <ActionIcon variant="light" color="gray" onClick={onZoomReset} aria-label={t`Reset zoom`}>
                <IconZoomReset size={20} />
              </ActionIcon>
            </Tooltip>
          )}
          {prefs.mode !== 'vertical' && (
            <>
              <Tooltip label={withKey(t`Zoom out`, 'reader.zoomOut')} withArrow zIndex={OVERLAY_Z}>
                <ActionIcon
                  variant="subtle"
                  color="gray"
                  {...inert(zoom <= 1, onZoomOut)}
                  aria-label={t`Zoom out`}
                >
                  <IconZoomOut size={20} />
                </ActionIcon>
              </Tooltip>
              <Tooltip label={withKey(t`Zoom in`, 'reader.zoomIn')} withArrow zIndex={OVERLAY_Z}>
                <ActionIcon
                  variant="subtle"
                  color="gray"
                  {...inert(zoom >= zoomMax, onZoomIn)}
                  aria-label={t`Zoom in`}
                >
                  <IconZoomIn size={20} />
                </ActionIcon>
              </Tooltip>
            </>
          )}

          {document.fullscreenEnabled && (
            <Tooltip label={withKey(fullscreen ? t`Exit full screen` : t`Full screen`, 'reader.fullscreen')} withArrow zIndex={OVERLAY_Z}>
              <ActionIcon
                variant="subtle"
                color="gray"
                onClick={onToggleFullscreen}
                aria-label={t`Toggle full screen`}
              >
                {fullscreen ? <IconMinimize size={20} /> : <IconMaximize size={20} />}
              </ActionIcon>
            </Tooltip>
          )}
        </Group>
      </div>
    </>
  )
}

// While the chrome is hidden (`visible={false}`), page turns and continuous scroll updates only
// change hidden-only props (`page`, `pageLabel`, `shownTo`, `pageWindow`, `thumbs`, `enhancedPages`,
// `upscalingPages`, `bookmarkedPages`, and inline callbacks). Skip re-rendering the hidden bars
// when every prop that can affect floating controls or status pills is unchanged.
export default memo(
  ReaderToolbar,
  (prev, next) =>
    !prev.visible &&
    !next.visible &&
    prev.manifest === next.manifest &&
    prev.prefs === next.prefs &&
    prev.zoom === next.zoom &&
    prev.enhancePhase === next.enhancePhase &&
    prev.serverEnhancing === next.serverEnhancing &&
    prev.stripOpen === next.stripOpen &&
    prev.notesOpen === next.notesOpen &&
    prev.noteCount === next.noteCount &&
    prev.bookmarked === next.bookmarked &&
    prev.bookmarkDisabled === next.bookmarkDisabled &&
    prev.fullscreen === next.fullscreen &&
    prev.incognito === next.incognito &&
    prev.hiddenCredits === next.hiddenCredits &&
    prev.autoScroll?.on === next.autoScroll?.on &&
    prev.autoScroll?.level === next.autoScroll?.level,
)
