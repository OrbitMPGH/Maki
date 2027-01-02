import type { ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import type { PrefsSource, ReaderManifest } from '../../api/reader'
import type { ReadingProfile } from '../../api/readingProfiles'
import { useFormatCombo } from '../../lib/shortcutLabels'
import { useShortcutBindings, type ShortcutActionId } from '../../lib/shortcuts'
import type { PrefsSelection, ReaderPrefs } from './prefs'
import type { EnhancePhase } from './ServerEnhanceStatus'

// What the bars are told, in groups. Each one has to stay the same object until something in it
// changes: the bars compare the groups, not what is in them.

/** Where the reader is. Changes with every page, so hidden bars don't draw for it. */
export interface BarPlace {
  page: number
  /** The page counter's text: one number, or a range when a double-page spread is up. */
  pageLabel: string
  /** The last page on screen, past `page` when a spread shows two. */
  shownTo?: number
  /** The pages the reader shows when credit pages are left out: the first one's index and how many. */
  window?: { first: number; count: number }
  /** Thumbnail URL per page, shown above the slider under the pointer. */
  thumbs?: string[]
  /** Every bookmarked page of the chapter, flagged on the slider. */
  bookmarkedPages?: ReadonlySet<number>
  /** Pages the server has upscaled; the ones ahead are marked on the slider like a video's buffer. */
  enhancedPages?: ReadonlySet<number>
  /** Pages the server is upscaling right now, pulsing on the slider. */
  upscalingPages?: ReadonlySet<number>
  /** Whether this chapter is being counted as read on screen; ReaderPage owns the rule. */
  readingCounted: boolean
  /** Double page only: whether the pairs on screen are shifted. No `onToggle` where the page has none to pair with. */
  pairShift?: { on: boolean; onToggle: (() => void) | null } | null
  hasPrevious: boolean
  hasNext: boolean
  /** The numbers of the chapters before and after this one. Null for one without a number, or of another series. */
  previousNumber?: number | null
  nextNumber?: number | null
  onSeek: (page: number) => void
  onPrevChapter: () => void
  onNextChapter: () => void
}

export interface BarZoom {
  level: number
  max: number
  onIn: () => void
  onOut: () => void
  onReset: () => void
}

export interface BarBookmark {
  on: boolean
  /** Offline, or the chapter's bookmarks are still loading. */
  disabled: boolean
  /** A toggle cannot be queued and replayed safely. */
  offline: boolean
  onToggle: () => void
}

export interface BarNotes {
  /** Visible notes on this chapter, from the manifest. */
  count: number
  open: boolean
  onToggle: () => void
}

export interface BarEnhance {
  /** A server method is in use, so pages can show the server's upscale even without the browser engine. */
  server: boolean
  /** Where the server upscale of the pages on screen stands, shown on the compare button. */
  phase: EnhancePhase | null
}

export interface AutoScrollControls {
  on: boolean
  level: number
  onToggle: () => void
  onLevel: (level: number) => void
}

/** What only the settings panel needs, apart from the settings themselves. */
export interface BarSettings {
  onPrefs: (patch: Partial<ReaderPrefs>) => void
  /** The layout on screen was picked by webtoon detection, not by any setting. */
  autoLayout: boolean
  selection: PrefsSelection
  onSelection: (selection: PrefsSelection) => void
  source: PrefsSource
  autoProfileId: number | null
  profiles: ReadingProfile[]
  incognito: boolean
  onIncognito: (value: boolean) => void
  /** Credit pages left out of this chapter, and a way to show them. */
  hiddenCredits: { count: number; cut: boolean; onShow: () => void } | null
  /** The tap zone settings opened or closed, so the reader draws the zones on the page. */
  onTapZonesShown: (shown: boolean) => void
}

export interface BarTools {
  chaptersOpen: boolean
  onChapters: (open: boolean) => void
  /** A chapter picked in the list, with the name to say while it opens. */
  onOpenChapter: (chapterId: number, label: string, back: boolean) => void
  stripOpen: boolean
  onToggleStrip: () => void
  fullscreen: boolean
  onToggleFullscreen: () => void
  onShortcuts: () => void
}

/** The chapter list, as the title that opens it is told of it. */
export interface BarChapters {
  opened: boolean
  onOpen: () => void
  onClose: () => void
  onChoose: (chapterId: number, label: string, back: boolean) => void
  /** The page on screen while the list is open. Null incognito, where the list says nothing about this visit. */
  here: { page: number } | null
}

/** The bottom bar's props, the same on a desk and on a phone. */
export interface ReaderFootProps {
  manifest: ReaderManifest
  prefs: ReaderPrefs
  place: BarPlace
  zoom: BarZoom
  autoScroll?: AutoScrollControls
  tools: BarTools
  /** The settings: on a desk the button with its panel, on a phone only the sheet. */
  settings: ReactNode
}

/**
 * Props for a control that can't act right now. A native `disabled` button gets no hover or focus,
 * so its tooltip saying what it does could never open; this keeps both and makes a press do nothing.
 */
export function inert(off: boolean, onClick: () => void) {
  return {
    'data-disabled': off || undefined,
    'aria-disabled': off || undefined,
    onClick: off ? undefined : onClick,
  }
}

/** A tooltip names the first key bound to its action, or just the action once nothing is. */
export function useKeyLabel(rtl: boolean) {
  const { t } = useLingui()
  const shortcutBindings = useShortcutBindings()
  const formatCombo = useFormatCombo()
  return (label: string, id: ShortcutActionId) => {
    const combo = shortcutBindings[id][0]
    if (!combo) return label
    const key = formatCombo(combo, { rtl })
    return t({ message: `${label} (${key})`, comment: 'A button tooltip followed by the keyboard key that does the same' })
  }
}

/** One word for where the server's upscale of the page stands. */
export function usePhaseName() {
  const { t } = useLingui()
  return (phase: EnhancePhase | null) =>
    phase === null
      ? null
      : {
          queued: t`Waiting`,
          working: t`Upscaling`,
          loading: t`Loading`,
          done: t`Upscaled`,
          failed: t`Not upscaled`,
        }[phase]
}
