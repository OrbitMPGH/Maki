import { useEffect, useMemo, useRef } from 'react'
import type { ReaderManifest } from '../../api/reader'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { actionFor, buildKeyMap, comboFromEvent, parseCombo, useShortcutBindings } from '../../lib/shortcuts'
import { adaptiveDebug, isAdaptiveDebugEnabled, type TurnTrigger } from './adaptiveDebug'
import { adjacentBookmark } from './bookmarkSteps'
import { escapeStep, isInsideOverlay, overlayOpen } from './overlayKeys'
import type { ReaderPrefs } from './prefs'
import { STRIP_BOTTOM_EPSILON } from './stripPosition'

/** How much of the screen Space and Page Down move within a tall page. */
const PAGE_SCROLL_SHARE = 0.9

/**
 * The reader's keys. Escape takes one step per press, the overlay or notes on top of the page first;
 * a key an overlay or a text field has the use of is left to it.
 */
export function useReaderKeys({
  surface,
  manifest,
  chapterOpen,
  mode,
  prefs,
  pageCount,
  shownFrom,
  shownTo,
  chrome,
  setChrome,
  stripOpen,
  setStripOpen,
  shortcutsOpen,
  setShortcutsOpen,
  chaptersOpen,
  showChapters,
  atEnd,
  setAtEnd,
  endEarly,
  leave,
  next,
  previous,
  stepStrip,
  seekToPage,
  autoScrollLevel,
  setAutoScrollLevel,
  toggleAutoScroll,
  toggleFullscreen,
  bookmarkedPages,
  bookmarkDisabled,
  toggleBookmark,
  update,
  edit,
  shiftPairs,
  toggleAlwaysEnhance,
  zoomIn,
  zoomOut,
  zoomReset,
}: {
  surface: HTMLDivElement | null
  manifest: ReaderManifest | undefined
  /** The chapter in the address is loaded and at its place. */
  chapterOpen: boolean
  mode: ReaderPrefs['mode']
  prefs: ReaderPrefs
  pageCount: number
  shownFrom: number
  shownTo: number
  chrome: boolean
  setChrome: (visible: boolean) => void
  stripOpen: boolean
  setStripOpen: (open: boolean | ((open: boolean) => boolean)) => void
  shortcutsOpen: boolean
  setShortcutsOpen: (open: boolean) => void
  chaptersOpen: boolean
  showChapters: (open: boolean) => void
  atEnd: boolean
  setAtEnd: (atEnd: boolean) => void
  endEarly: boolean
  /** Out of the reader, as its back arrow goes. */
  leave: () => void
  next: () => void
  previous: () => void
  stepStrip: (direction: 1 | -1, trigger?: TurnTrigger) => void
  seekToPage: (index: number) => void
  autoScrollLevel: number
  setAutoScrollLevel: (level: number) => void
  toggleAutoScroll: () => void
  toggleFullscreen: () => void
  bookmarkedPages: ReadonlySet<number>
  bookmarkDisabled: boolean
  toggleBookmark: () => void
  /** Changes a setting where it is kept; `edit` also counts it as a layout picked by hand. */
  update: (patch: Partial<ReaderPrefs>) => void
  edit: (patch: Partial<ReaderPrefs>) => void
  shiftPairs: () => void
  toggleAlwaysEnhance: () => void
  zoomIn: () => void
  zoomOut: () => void
  zoomReset: () => void
}) {
  /** Moves most of a screen up or down a page taller than the screen; false once there is no more of it. */
  const scrollPage = (direction: 1 | -1): boolean => {
    if (!surface) return false
    const { scrollTop, scrollHeight, clientHeight } = surface
    const left = direction > 0 ? scrollHeight - clientHeight - scrollTop : scrollTop
    if (left <= STRIP_BOTTOM_EPSILON) return false
    surface.scrollBy({ top: direction * clientHeight * PAGE_SCROLL_SHARE, behavior: scrollBehavior() })
    return true
  }

  // The listener is registered once and reads the latest handler, so it is not torn down and
  // re-added on every render (a page change in continuous mode re-renders on each scroll step).
  const shortcutBindings = useShortcutBindings()
  const keyMap = useMemo(() => buildKeyMap(shortcutBindings, prefs.direction === 'rtl'), [shortcutBindings, prefs.direction])

  const onKey = useRef<(event: KeyboardEvent) => void>(() => {})
  onKey.current = (event: KeyboardEvent) => {
    const isScrollKey =
      event.key === 'ArrowDown' ||
      event.key === 'ArrowUp' ||
      event.key === ' ' ||
      event.key === 'PageDown' ||
      event.key === 'PageUp'
    if (event.defaultPrevented) {
      if (isScrollKey && isAdaptiveDebugEnabled()) {
        adaptiveDebug.recordEvent('keydown-defaultPrevented', {
          key: event.key,
          code: event.code,
          repeat: event.repeat,
          timeStamp: Math.round(event.timeStamp * 10) / 10,
          targetTag: event.target instanceof HTMLElement ? event.target.tagName : null,
        })
      }
      return
    }
    const target = event.target instanceof HTMLElement ? event.target : null
    const typing = target !== null && ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName)
    // Escape in the chapter list's search closes the list, whatever is typed.
    if (typing && !(chaptersOpen && event.key === 'Escape' && !event.isComposing)) return
    // Keys inside the notes belong to them, not to the page behind.
    if (target?.closest('.notes-surface')) return
    const combo = comboFromEvent(event)
    if (!combo) return
    // Space or Enter on a control reached by keyboard presses that control, it does not turn the page.
    const { key } = parseCombo(combo)
    if (
      (key === 'Space' || key === 'Enter') &&
      target?.matches(':focus-visible') &&
      target.closest('button, a, [role="button"], [role="slider"], [contenteditable="true"]')
    ) {
      return
    }
    const action = actionFor(keyMap, combo)

    // The sheet is read, not driven: while it is up the only keys that do anything close it.
    if (shortcutsOpen) {
      if (combo === 'Escape' || action === 'reader.shortcuts') {
        event.preventDefault()
        setShortcutsOpen(false)
      }
      return
    }

    // The chapter list has its own keys. Here it only closes, before anything under it does.
    if (chaptersOpen) {
      if (combo === 'Escape' || action === 'reader.chapters') {
        event.preventDefault()
        if (!event.repeat) showChapters(false)
      }
      return
    }

    // The reader's own settings panel keeps the page keys; any other overlay over the page takes them.
    if (!target?.closest('.reader-settings') && (isInsideOverlay(event.target) || overlayOpen())) return

    if (combo === 'Escape') {
      // One step per press: a held key would run through all of them and leave.
      if (event.repeat || document.fullscreenElement || !manifest) return
      const step = escapeStep({ bars: chrome, strip: stripOpen, earlyEnd: atEnd && endEarly })
      if (step === 'strip') setStripOpen(false)
      else if (step === 'bars') setChrome(false)
      else if (step === 'end') setAtEnd(false)
      else leave()
      return
    }
    if (!action) {
      // The page is the only thing here that scrolls, and the arrows scroll what has the focus: without
      // this they do nothing until the first click on it.
      if ((combo === 'ArrowDown' || combo === 'ArrowUp') && !target?.matches(':focus-visible') && !target?.closest('.reader-settings')) {
        surface?.focus({ preventScroll: true })
      }
      if (isScrollKey && isAdaptiveDebugEnabled()) {
        adaptiveDebug.recordEvent('keydown-unbound', {
          key: event.key,
          code: event.code,
          combo,
          repeat: event.repeat,
          timeStamp: Math.round(event.timeStamp * 10) / 10,
        })
      }
      return
    }

    // Until the chapter has resumed, `page` is still the last one's and the layout may be too.
    if (!chapterOpen && action !== 'reader.fullscreen') {
      event.preventDefault()
      return
    }

    switch (action) {
      case 'reader.next':
        event.preventDefault()
        next()
        break
      case 'reader.previous':
        event.preventDefault()
        previous()
        break
      case 'reader.screenDown':
      case 'reader.screenUp': {
        event.preventDefault()
        const up = action === 'reader.screenUp'
        if (mode === 'vertical' && !atEnd) {
          stepStrip(up ? -1 : 1, {
            source: 'key',
            key: event.key,
            code: event.code,
            combo,
            repeat: event.repeat,
            timeStamp: Math.round(event.timeStamp * 10) / 10,
            targetTag: target?.tagName,
          })
        } else if (!atEnd && scrollPage(up ? -1 : 1)) break
        else if (up) previous()
        else next()
        break
      }
      case 'reader.autoScroll':
      case 'reader.autoScrollSlower':
      case 'reader.autoScrollFaster':
        // Outside Continuous these do nothing, so the key keeps whatever the browser does with it.
        if (mode !== 'vertical') break
        event.preventDefault()
        if (action === 'reader.autoScroll') toggleAutoScroll()
        else setAutoScrollLevel(autoScrollLevel + (action === 'reader.autoScrollFaster' ? 1 : -1))
        break
      case 'reader.first':
        event.preventDefault()
        setAtEnd(false)
        seekToPage(0)
        break
      case 'reader.last':
        event.preventDefault()
        setAtEnd(false)
        seekToPage(Math.max(0, pageCount - 1))
        break
      case 'reader.fullscreen':
        event.preventDefault()
        toggleFullscreen()
        break
      case 'reader.direction':
        event.preventDefault()
        update({ direction: prefs.direction === 'rtl' ? 'ltr' : 'rtl' })
        break
      case 'reader.bookmark':
        if (bookmarkDisabled) break
        event.preventDefault()
        toggleBookmark()
        break
      case 'reader.chapters':
        event.preventDefault()
        if (!event.repeat) showChapters(true)
        break
      case 'reader.thumbnails':
        event.preventDefault()
        setStripOpen((open) => !open)
        break
      case 'reader.previousBookmark':
      case 'reader.nextBookmark': {
        const toward = action === 'reader.previousBookmark' ? -1 : 1
        const target = adjacentBookmark(bookmarkedPages, shownFrom, shownTo, toward)
        if (target !== null) {
          event.preventDefault()
          setAtEnd(false)
          seekToPage(target)
        }
        break
      }
      case 'reader.single':
      case 'reader.double':
      case 'reader.continuous':
        event.preventDefault()
        edit({ mode: action === 'reader.single' ? 'paged' : action === 'reader.double' ? 'double' : 'vertical' })
        break
      case 'reader.shiftPairs':
        if (mode !== 'double') break
        event.preventDefault()
        shiftPairs()
        break
      case 'reader.crop':
        event.preventDefault()
        update({ cropBorders: !prefs.cropBorders })
        break
      case 'reader.enhance':
        event.preventDefault()
        toggleAlwaysEnhance()
        break
      case 'reader.zoomIn':
        event.preventDefault()
        zoomIn()
        break
      case 'reader.zoomOut':
        event.preventDefault()
        zoomOut()
        break
      case 'reader.zoomReset':
        event.preventDefault()
        zoomReset()
        break
      case 'reader.shortcuts':
        event.preventDefault()
        setShortcutsOpen(true)
        break
    }
  }

  useEffect(() => {
    const listener = (event: KeyboardEvent) => onKey.current(event)
    window.addEventListener('keydown', listener)
    return () => window.removeEventListener('keydown', listener)
  }, [])
}
