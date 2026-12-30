import '../../styles/reader'
import { Suspense, useMemo } from 'react'
import { ActionIcon, Group, Text, VisuallyHidden } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { ReaderManifest } from '../../api/reader'
import { LazyBoundary } from '../../components/LazyOverlay'
import { Tooltip } from '../../components/ui/Tooltip'
import { formatReadingTime } from '../../format'
import {
  IconChevronLeft,
  IconChevronRight,
  IconKeyboard,
  IconLayoutGrid,
  IconMaximize,
  IconMinimize,
  IconMinus,
  IconPlayerPause,
  IconPlayerPlay,
  IconPlus,
  IconSettings,
  IconZoomIn,
  IconZoomOut,
  IconZoomReset,
} from '../../lib/icons'
import { retryableLazy, useLoaded } from '../../lib/retryableLazy'
import {
  inert,
  useKeyLabel,
  type AutoScrollControls,
  type BarEnhance,
  type BarPlace,
  type BarSettings,
  type BarTools,
  type BarZoom,
} from './barParts'
import { timeLeft } from './endScreen'
import PageScrubber from './PageScrubber'
import type { ReaderPrefs } from './prefs'
import { AUTO_SCROLL_MAX, AUTO_SCROLL_MIN } from './useAutoScroll'

const LazyReaderSettings = retryableLazy(() => import('./ReaderSettings'))
const NO_THUMBS: string[] = []

// The controls of the bottom bar, which the desk's and the phone's put in their own order.

export function FootScrubber({ manifest, rtl, place }: { manifest: ReaderManifest; rtl: boolean; place: BarPlace }) {
  const noted = useMemo(() => new Set(manifest.notedPages ?? []), [manifest.notedPages])
  return (
    <PageScrubber
      count={place.window?.count ?? manifest.pageCount}
      first={place.window?.first}
      page={place.page}
      shownTo={place.shownTo ?? place.page}
      rtl={rtl}
      onSeek={place.onSeek}
      enhanced={place.enhancedPages}
      upscaling={place.upscalingPages}
      noted={noted}
      bookmarked={place.bookmarkedPages}
      thumbs={place.thumbs ?? NO_THUMBS}
    />
  )
}

/**
 * The slider and the chapter chevrons mirror in RTL: the left chevron goes to the next chapter,
 * so each chevron's disabled state follows the chapter it actually opens.
 */
export function ChapterArrow({ side, rtl, place }: { side: 'left' | 'right'; rtl: boolean; place: BarPlace }) {
  const { t } = useLingui()
  const forward = (side === 'right') !== rtl
  const label = forward ? t`Next chapter` : t`Previous chapter`
  const act = forward ? inert(!place.hasNext, place.onNextChapter) : inert(!place.hasPrevious, place.onPrevChapter)
  return (
    <Tooltip label={label}>
      <ActionIcon variant="subtle" color="gray" {...act} aria-label={label}>
        {side === 'left' ? <IconChevronLeft size={20} /> : <IconChevronRight size={20} />}
      </ActionIcon>
    </Tooltip>
  )
}

export function FootPageCount({ manifest, place }: { manifest: ReaderManifest; place: BarPlace }) {
  const { t } = useLingui()
  const left = timeLeft(manifest, place.page)
  const chapterLeft = left ? formatReadingTime(left.chapter) : ''
  const seriesLeft = left?.series != null ? formatReadingTime(left.series) : null
  return (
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
    >
      <Text
        fz="xs"
        c="var(--ink-3)"
        style={{ whiteSpace: 'nowrap', fontVariantNumeric: 'tabular-nums' }}
      >
        {place.pageLabel} / {place.window?.count ?? manifest.pageCount}
      </Text>
    </Tooltip>
  )
}

export function ThumbnailsButton({ rtl, tools }: { rtl: boolean; tools: BarTools }) {
  const { t } = useLingui()
  const withKey = useKeyLabel(rtl)
  return (
    <Tooltip label={withKey(t`Page thumbnails`, 'reader.thumbnails')}>
      <ActionIcon
        variant={tools.stripOpen ? 'light' : 'subtle'}
        color="gray"
        onClick={tools.onToggleStrip}
        aria-label={t`Toggle page thumbnails`}
      >
        <IconLayoutGrid size={20} />
      </ActionIcon>
    </Tooltip>
  )
}

/** No keyboard on a touch screen, so nothing for this to list there: reader-bars.css hides it. */
export function ShortcutsButton({ rtl, tools }: { rtl: boolean; tools: BarTools }) {
  const { t } = useLingui()
  const withKey = useKeyLabel(rtl)
  return (
    <Tooltip label={withKey(t`Keyboard shortcuts`, 'reader.shortcuts')}>
      <ActionIcon
        variant="subtle"
        color="gray"
        className="reader-shortcuts-button"
        onClick={tools.onShortcuts}
        aria-label={t`Keyboard shortcuts`}
      >
        <IconKeyboard size={20} />
      </ActionIcon>
    </Tooltip>
  )
}

/** Continuous only, where it takes the zoom buttons' place. */
export function AutoScrollButtons({ rtl, autoScroll }: { rtl: boolean; autoScroll: AutoScrollControls }) {
  const { t } = useLingui()
  const withKey = useKeyLabel(rtl)
  return (
    <Group gap={2} wrap="nowrap">
      {autoScroll.on && (
        <Tooltip label={withKey(t`Slower`, 'reader.autoScrollSlower')}>
          <ActionIcon
            variant="subtle"
            color="gray"
            {...inert(autoScroll.level <= AUTO_SCROLL_MIN, () => autoScroll.onLevel(autoScroll.level - 1))}
            aria-label={t`Scroll slower`}
          >
            <IconMinus size={20} />
          </ActionIcon>
        </Tooltip>
      )}
      <Tooltip label={withKey(autoScroll.on ? t`Stop auto-scroll` : t`Auto-scroll`, 'reader.autoScroll')}>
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
          <Tooltip label={withKey(t`Faster`, 'reader.autoScrollFaster')}>
            <ActionIcon
              variant="subtle"
              color="gray"
              {...inert(autoScroll.level >= AUTO_SCROLL_MAX, () => autoScroll.onLevel(autoScroll.level + 1))}
              aria-label={t`Scroll faster`}
            >
              <IconPlus size={20} />
            </ActionIcon>
          </Tooltip>
        </>
      )}
    </Group>
  )
}

/** Continuous has no zoom buttons, only a way back from a pinch. */
export function ZoomButtons({ prefs, zoom }: { prefs: ReaderPrefs; zoom: BarZoom }) {
  const { t } = useLingui()
  const withKey = useKeyLabel(prefs.direction === 'rtl')
  return (
    <>
      {zoom.level !== 1 && (
        <Tooltip label={withKey(t`Reset zoom`, 'reader.zoomReset')}>
          <ActionIcon variant="light" color="gray" onClick={zoom.onReset} aria-label={t`Reset zoom`}>
            <IconZoomReset size={20} />
          </ActionIcon>
        </Tooltip>
      )}
      {prefs.mode !== 'vertical' && (
        <>
          <Tooltip label={withKey(t`Zoom out`, 'reader.zoomOut')}>
            <ActionIcon
              variant="subtle"
              color="gray"
              {...inert(zoom.level <= 1, zoom.onOut)}
              aria-label={t`Zoom out`}
            >
              <IconZoomOut size={20} />
            </ActionIcon>
          </Tooltip>
          <Tooltip label={withKey(t`Zoom in`, 'reader.zoomIn')}>
            <ActionIcon
              variant="subtle"
              color="gray"
              {...inert(zoom.level >= zoom.max, zoom.onIn)}
              aria-label={t`Zoom in`}
            >
              <IconZoomIn size={20} />
            </ActionIcon>
          </Tooltip>
        </>
      )}
    </>
  )
}

export function FullscreenButton({ rtl, tools }: { rtl: boolean; tools: BarTools }) {
  const { t } = useLingui()
  const withKey = useKeyLabel(rtl)
  if (!document.fullscreenEnabled) return null
  return (
    <Tooltip label={withKey(tools.fullscreen ? t`Exit full screen` : t`Full screen`, 'reader.fullscreen')}>
      <ActionIcon
        variant="subtle"
        color="gray"
        onClick={tools.onToggleFullscreen}
        aria-label={t`Toggle full screen`}
      >
        {tools.fullscreen ? <IconMinimize size={20} /> : <IconMaximize size={20} />}
      </ActionIcon>
    </Tooltip>
  )
}

interface SettingsPanelProps {
  opened: boolean
  onOpenedChange: (opened: boolean) => void
  manifest: ReaderManifest
  prefs: ReaderPrefs
  settings: BarSettings
  place: BarPlace
}

/** Starts on the panel's code before it is asked for. */
export const loadSettings = () => LazyReaderSettings.preload()

/** The settings button. The panel's code loads on the first press. */
export function SettingsButton({ opened, onOpenedChange, manifest, prefs, settings, place }: SettingsPanelProps) {
  const { t } = useLingui()
  const [loaded, failed] = useLoaded(LazyReaderSettings, opened)
  const button = (
    <ActionIcon
      variant={opened ? 'light' : 'subtle'}
      color="gray"
      onPointerDown={loadSettings}
      onClick={() => onOpenedChange(!opened)}
      aria-label={t`Reader settings`}
    >
      <IconSettings size={20} />
    </ActionIcon>
  )
  if (!loaded) return button
  return (
    <LazyBoundary
      onError={() => {
        failed()
        onOpenedChange(false)
      }}
    >
      <Suspense fallback={button}>
        <LazyReaderSettings
          opened={opened}
          onOpenedChange={onOpenedChange}
          manifest={manifest}
          prefs={prefs}
          {...settings}
          previewSrc={place.thumbs?.[place.page]}
          pairShift={place.pairShift}
        />
      </Suspense>
    </LazyBoundary>
  )
}

/** The same settings as a phone's sheet, with what the bar of a desk holds itself: zoom, full screen, auto-scroll and compare. */
export function ViewSheet({
  opened,
  onOpenedChange,
  manifest,
  prefs,
  settings,
  place,
  ...bar
}: SettingsPanelProps & { zoom: BarZoom; autoScroll?: AutoScrollControls; tools: BarTools; enhance: BarEnhance }) {
  const [loaded, failed] = useLoaded(LazyReaderSettings, opened)
  if (!loaded) return null
  return (
    <LazyBoundary
      onError={() => {
        failed()
        onOpenedChange(false)
      }}
    >
      <Suspense fallback={null}>
        <LazyReaderSettings
          opened={opened}
          onOpenedChange={onOpenedChange}
          manifest={manifest}
          prefs={prefs}
          {...settings}
          previewSrc={place.thumbs?.[place.page]}
          pairShift={place.pairShift}
          bar={bar}
        />
      </Suspense>
    </LazyBoundary>
  )
}
