import { useEffect, useRef, type Dispatch, type MouseEvent, type PointerEvent, type RefObject, type SetStateAction } from 'react'
import type { TurnTrigger } from './adaptiveDebug'
import type { ReaderPrefs } from './prefs'
import { stripTapActionAt, tapActionAt } from './tapZones'

const DOUBLE_TAP_ZOOM = 2
// Two taps closer together than this, and within this many pixels, are a double tap. A toolbar-toggling
// tap waits this long on touch screens so it can tell the two apart; page-turning taps never wait.
const DOUBLE_TAP_MS = 250
const DOUBLE_TAP_SLOP = 40

/** What a click or tap on the page does: tap zones, the bars, and double tap to zoom. */
export function useReaderTaps({
  surface,
  mode,
  prefs,
  zoom,
  setZoom,
  zoomFocus,
  zoomAnimate,
  setChrome,
  next,
  previous,
  stepStrip,
  onOutside,
}: {
  surface: HTMLDivElement | null
  mode: ReaderPrefs['mode']
  prefs: ReaderPrefs
  zoom: number
  setZoom: Dispatch<SetStateAction<number>>
  zoomFocus: RefObject<{ x: number; y: number } | null>
  zoomAnimate: RefObject<boolean>
  setChrome: Dispatch<SetStateAction<boolean>>
  next: () => void
  previous: () => void
  stepStrip: (direction: 1 | -1, trigger?: TurnTrigger) => void
  /** Set while something beside the page closes on a tap outside it. */
  onOutside: (() => void) | null
}) {
  const tapAction = (clientX: number, clientY: number, bounds: DOMRect) =>
    tapActionAt(
      prefs.tapLayout,
      prefs.tapWidth,
      prefs.tapInvert,
      prefs.direction === 'rtl',
      (clientX - bounds.left) / bounds.width,
      (clientY - bounds.top) / bounds.height,
    )

  /** Tap zones: the paged layouts follow the chosen zone layout. Continuous mode splits top to bottom in thirds. */
  const handleTap = (clientX: number, clientY: number, bounds: DOMRect) => {
    if (prefs.tapZones && mode === 'vertical') {
      const yShare = (clientY - bounds.top) / bounds.height
      const action = stripTapActionAt(prefs.tapWidth, prefs.tapInvert, yShare)
      const tapTrigger: TurnTrigger = {
        source: 'tap',
        pointerType: pointerKind.current,
        clientX: Math.round(clientX),
        clientY: Math.round(clientY),
        yShare: Math.round(yShare * 1000) / 1000,
      }
      if (action === 'previous' && surface && surface.scrollTop > 0) stepStrip(-1, tapTrigger)
      else if (action === 'next') stepStrip(1, tapTrigger)
      else setChrome((visible) => !visible)
      return
    }
    if (!prefs.tapZones || mode === 'vertical' || zoom !== 1) {
      setChrome((visible) => !visible)
      return
    }

    const action = tapAction(clientX, clientY, bounds)
    if (action === 'next') next()
    else if (action === 'previous') previous()
    else setChrome((visible) => !visible)
  }

  // Read through a ref so the delayed single tap acts on the state at the time it fires.
  const tapRef = useRef(handleTap)
  tapRef.current = handleTap
  const pointerKind = useRef('mouse')
  const pendingTap = useRef<{
    timer: ReturnType<typeof setTimeout>
    x: number
    y: number
    bounds: DOMRect
  } | null>(null)
  useEffect(
    () => () => {
      if (pendingTap.current) clearTimeout(pendingTap.current.timer)
    },
    [],
  )

  /**
   * A mouse click acts at once, and so does a touch tap in a page-turning side zone. Only a touch
   * tap that toggles the toolbar (the centre zone, or anywhere while zoomed or without tap zones)
   * waits a moment for a second tap, which toggles zoom instead.
   */
  const onSurfaceClick = (event: MouseEvent<HTMLDivElement>) => {
    // A tap on the page is a tap outside the notes dropdown; it closes and the tap still counts.
    onOutside?.()
    const bounds = event.currentTarget.getBoundingClientRect()
    if (pointerKind.current !== 'touch' || mode === 'vertical') {
      handleTap(event.clientX, event.clientY, bounds)
      return
    }

    const { clientX, clientY } = event
    if (zoom === 1 && prefs.tapZones && tapAction(clientX, clientY, bounds) !== 'menu') {
      handleTap(clientX, clientY, bounds)
      return
    }

    const first = pendingTap.current
    if (first) {
      clearTimeout(first.timer)
      pendingTap.current = null
      if (Math.hypot(clientX - first.x, clientY - first.y) <= DOUBLE_TAP_SLOP) {
        zoomFocus.current = { x: clientX, y: clientY }
        setZoom((z) => {
          const next = z === 1 ? DOUBLE_TAP_ZOOM : 1
          if (next !== z) zoomAnimate.current = true
          return next
        })
        return
      }
      tapRef.current(first.x, first.y, first.bounds)
    }
    const timer = setTimeout(() => {
      pendingTap.current = null
      tapRef.current(clientX, clientY, bounds)
    }, DOUBLE_TAP_MS)
    pendingTap.current = { timer, x: clientX, y: clientY, bounds }
  }

  const onPointerDown = (event: PointerEvent<HTMLDivElement>) => {
    pointerKind.current = event.pointerType
  }

  return { onPointerDown, onSurfaceClick }
}
