import '../../styles/reader'
import { ActionIcon, Button, Text, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import {
  IconMaximize,
  IconMinimize,
  IconMinus,
  IconPlayerPause,
  IconPlayerPlay,
  IconPlus,
  IconSquareHalf,
  IconZoomIn,
  IconZoomOut,
} from '../../lib/icons'
import { inert, usePhaseName, type AutoScrollControls, type BarTools, type BarZoom } from './barParts'
import { COMPARE_STYLE, compareHandlers, useCompareHeld } from './compareHold'
import type { EnhancePhase } from './ServerEnhanceStatus'
import { AUTO_SCROLL_MAX, AUTO_SCROLL_MIN } from './useAutoScroll'

// What a phone's View sheet has that the settings of a desk leave to the bar.

/** Continuous has no zoom steps, only a way back from a pinch. Nothing at all where full screen is missing too. */
export function ViewZoom({ zoom, tools, paged }: { zoom: BarZoom; tools: BarTools; paged: boolean }) {
  const { t } = useLingui()
  const zoomed = zoom.level !== 1
  const fullscreen = document.fullscreenEnabled
  if (!paged && !zoomed && !fullscreen) return null
  const percent = Math.round(zoom.level * 100)
  return (
    <div className="reader-view-line">
      {(paged || zoomed) && (
        <>
          <span className="reader-view-label">
            <Trans>Zoom</Trans>
          </span>
          {paged && (
            <ActionIcon variant="subtle" color="gray" {...inert(zoom.level <= 1, zoom.onOut)} aria-label={t`Zoom out`}>
              <IconZoomOut size={20} />
            </ActionIcon>
          )}
          {zoomed ? (
            <UnstyledButton className="reader-view-figure" data-on onClick={zoom.onReset} aria-label={t`Reset zoom`}>
              {percent}%
            </UnstyledButton>
          ) : (
            <span className="reader-view-figure">{percent}%</span>
          )}
          {paged && (
            <ActionIcon variant="subtle" color="gray" {...inert(zoom.level >= zoom.max, zoom.onIn)} aria-label={t`Zoom in`}>
              <IconZoomIn size={20} />
            </ActionIcon>
          )}
        </>
      )}
      {fullscreen && (
        <Button
          className="reader-view-end"
          size="xs"
          variant="default"
          leftSection={tools.fullscreen ? <IconMinimize size={16} /> : <IconMaximize size={16} />}
          onClick={tools.onToggleFullscreen}
        >
          {tools.fullscreen ? <Trans>Exit full screen</Trans> : <Trans>Full screen</Trans>}
        </Button>
      )}
    </div>
  )
}

export function ViewAutoScroll({ autoScroll, onStarted }: { autoScroll: AutoScrollControls; onStarted: () => void }) {
  const { t } = useLingui()
  const { on, level, onLevel, onToggle } = autoScroll
  return (
    <div className="reader-view-line">
      <span className="reader-view-label">
        <Trans>Auto-scroll</Trans>
      </span>
      <ActionIcon
        variant="subtle"
        color="gray"
        {...inert(level <= AUTO_SCROLL_MIN, () => onLevel(level - 1))}
        aria-label={t`Scroll slower`}
      >
        <IconMinus size={20} />
      </ActionIcon>
      <span className="reader-view-figure">
        <span aria-hidden>{level}</span>
        <VisuallyHidden>{t`Speed ${autoScroll.level} of ${AUTO_SCROLL_MAX}`}</VisuallyHidden>
      </span>
      <ActionIcon
        variant="subtle"
        color="gray"
        {...inert(level >= AUTO_SCROLL_MAX, () => onLevel(level + 1))}
        aria-label={t`Scroll faster`}
      >
        <IconPlus size={20} />
      </ActionIcon>
      <Button
        className="reader-view-end"
        size="xs"
        variant={on ? 'default' : 'filled'}
        leftSection={on ? <IconPlayerPause size={16} /> : <IconPlayerPlay size={16} />}
        onClick={() => {
          onToggle()
          if (!on) onStarted()
        }}
      >
        {on ? <Trans>Stop</Trans> : <Trans>Start</Trans>}
      </Button>
    </div>
  )
}

/** Shows the originals while it is held; the sheet is out of sight meanwhile (reader-bars.css). */
export function ViewCompare({ phase }: { phase: EnhancePhase | null }) {
  const held = useCompareHeld()
  const phaseName = usePhaseName()(phase)
  return (
    <UnstyledButton className="reader-view-compare" aria-pressed={held} style={COMPARE_STYLE} data-no-drag {...compareHandlers}>
      <IconSquareHalf size={16} aria-hidden />
      <span>
        <Trans>Hold to compare with the original</Trans>
      </span>
      {phaseName && (
        <Text component="span" fz="xs" c="var(--ink-3)">
          {phaseName}
        </Text>
      )}
    </UnstyledButton>
  )
}
