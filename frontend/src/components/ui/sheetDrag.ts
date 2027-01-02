import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { SWIPE_SLOP } from '../../lib/swipe'

/** How far a flick has to go, and how fast, to count: 24 px at half a pixel per ms. */
const FLICK_DISTANCE = 24
const FLICK_SPEED = 0.5
/** How far back the speed of a flick is measured, in ms. */
const FLICK_WINDOW = 100
/** How far a sheet gives when it is pulled up. */
const GIVE = 8

/** The grip and the title: the sheet comes along from here whatever stands under it. */
const HANDLE = '.sheet-grip, .mantine-Modal-header, .mantine-Drawer-header, .menu-sheet-head'
/** Things that need the finger for themselves. What is marked `touch-action: none` is found by that. */
const KEEPS_FINGER =
  'textarea, select, input:not([type="checkbox"], [type="radio"], [type="button"]), [contenteditable]:not([contenteditable="false"]), [role="slider"], [data-no-drag]'

/** Whether letting go here closes: past 40% of the height, or a flick downward. `speed` in px per ms. */
export function sheetGoesThrough(travel: number, height: number, speed: number): boolean {
  return travel > height * 0.4 || (speed >= FLICK_SPEED && travel >= FLICK_DISTANCE)
}

/** What a finger that has moved this far means: not clear yet, the sheet comes along, or leave it alone. */
export function sheetIntent(dx: number, dy: number, onHandle: boolean): 'wait' | 'take' | 'leave' {
  if (Math.hypot(dx, dy) < SWIPE_SLOP) return 'wait'
  return (onHandle ? Math.abs(dy) : dy) > Math.abs(dx) ? 'take' : 'leave'
}

/** Whether a finger down here can move the sheet: a list that has scrolled scrolls first. */
function mayStart(target: Element, sheet: HTMLElement, onHandle: boolean): boolean {
  if (target.closest(KEEPS_FINGER)) return false
  if (onHandle) return true
  for (let el: Element | null = target; el && el !== sheet.parentElement; el = el.parentElement) {
    const style = getComputedStyle(el)
    if (style.touchAction === 'none') return false
    if (el.scrollTop > 0 && /auto|scroll/.test(style.overflowY)) return false
  }
  return true
}

export interface SheetDragOptions {
  /** The sheet and the dim behind it, looked up when a finger goes down. Nothing while it can't be moved. */
  parts: () => { sheet: HTMLElement; dim: HTMLElement | null } | null
  /** Let go past the point. Answers false when it stays open: the sheet goes back. */
  onClose: () => boolean
  /** Whether it is open after all, asked a moment after `onClose`: a page can decline. */
  isOpen: () => boolean
}

/** Puts a sheet back where it stands, for one that opens again. */
export function resetSheet(sheet: HTMLElement | null, dim: HTMLElement | null) {
  if (sheet) {
    sheet.style.translate = ''
    delete sheet.dataset.dragging
  }
  if (dim) dim.style.filter = ''
}

/**
 * A finger moves the sheet inside `root` down, and lets go to close it. Only touch and pen: a mouse on a
 * narrow window has the X. The finger moves `translate`, which leaves `transform` to the sheet's own
 * way in and out, so one that is let go carries on from where it is.
 */
export function attachSheetDrag(root: HTMLElement, { parts, onClose, isOpen }: SheetDragOptions): () => void {
  let touch: {
    id: number
    x: number
    y: number
    sheet: HTMLElement
    dim: HTMLElement | null
    height: number
    onHandle: boolean
    taken: boolean
    travel: number
    trail: { at: number; travel: number }[]
  } | null = null
  let settling = false
  let swallowClick = false

  const place = (t: NonNullable<typeof touch>) => {
    t.sheet.style.translate = `0 ${t.travel}px`
    if (t.dim) t.dim.style.filter = `opacity(${1 - Math.max(0, t.travel) / t.height})`
  }

  const back = (sheet: HTMLElement, dim: HTMLElement | null) => {
    const from = { translate: sheet.style.translate, filter: dim?.style.filter }
    const done = () => {
      settling = false
      delete sheet.dataset.dragging
    }
    sheet.style.translate = ''
    if (dim) dim.style.filter = ''
    if (reduceMotion() || typeof sheet.animate !== 'function') return done()
    settling = true
    const timing = { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS }
    if (dim && from.filter) dim.animate([{ filter: from.filter }, { filter: 'opacity(1)' }], timing)
    const run = sheet.animate([{ translate: from.translate }, { translate: '0 0' }], timing)
    run.onfinish = done
    run.oncancel = done
  }

  const down = (e: PointerEvent) => {
    if (e.pointerType === 'mouse') return
    if (!e.isPrimary) {
      // A second finger means something else.
      const t = touch
      touch = null
      if (t?.taken) back(t.sheet, t.dim)
      return
    }
    touch = null
    swallowClick = false
    const found = settling ? null : parts()
    const target = e.target instanceof Element ? e.target : null
    if (!found || !target || !found.sheet.contains(target)) return
    const onHandle = target.closest(HANDLE) !== null
    if (!mayStart(target, found.sheet, onHandle)) return
    const height = found.sheet.offsetHeight || 1
    touch = { id: e.pointerId, x: e.clientX, y: e.clientY, ...found, height, onHandle, taken: false, travel: 0, trail: [] }
  }

  const move = (e: PointerEvent) => {
    const t = touch
    if (!t || t.id !== e.pointerId) return
    const dy = e.clientY - t.y
    if (!t.taken) {
      const intent = sheetIntent(e.clientX - t.x, dy, t.onHandle)
      if (intent === 'leave') touch = null
      if (intent !== 'take') return
      t.taken = true
      swallowClick = true
      t.sheet.setPointerCapture?.(e.pointerId)
      t.sheet.dataset.dragging = ''
    }
    t.travel = dy > 0 ? Math.max(0, dy - SWIPE_SLOP) : Math.max(-GIVE, dy / 8)
    t.trail.push({ at: e.timeStamp, travel: t.travel })
    while (t.trail.length > 1 && e.timeStamp - t.trail[0].at > FLICK_WINDOW) t.trail.shift()
    place(t)
  }

  const up = (e: PointerEvent) => {
    const t = touch
    if (!t || t.id !== e.pointerId) return
    touch = null
    if (!t.taken) return
    // The click that follows a drag is not a press on what lay under the finger.
    window.setTimeout(() => {
      swallowClick = false
    }, 300)
    const first = t.trail[0]
    const elapsed = e.timeStamp - first.at
    const speed = elapsed > 0 ? (t.travel - first.travel) / elapsed : 0
    if (e.type === 'pointercancel' || !sheetGoesThrough(t.travel, t.height, speed) || !onClose()) return back(t.sheet, t.dim)
    window.setTimeout(() => {
      if (isOpen() && !touch && t.sheet.style.translate) back(t.sheet, t.dim)
    }, 60)
  }

  // Kept from the browser before it starts to scroll or to pull the page down: it asks once, at the
  // first move, and takes the finger away for good otherwise.
  const touchMove = (e: TouchEvent) => {
    const t = touch
    if (!t || !e.cancelable || e.touches.length !== 1) return
    const dy = e.touches[0].clientY - t.y
    if (t.taken || (!t.onHandle && dy > Math.abs(e.touches[0].clientX - t.x))) e.preventDefault()
  }

  const click = (e: MouseEvent) => {
    if (!swallowClick) return
    swallowClick = false
    e.preventDefault()
    e.stopPropagation()
  }

  root.addEventListener('pointerdown', down)
  root.addEventListener('pointermove', move)
  root.addEventListener('pointerup', up)
  root.addEventListener('pointercancel', up)
  root.addEventListener('touchmove', touchMove, { passive: false })
  root.addEventListener('click', click, { capture: true })
  return () => {
    root.removeEventListener('pointerdown', down)
    root.removeEventListener('pointermove', move)
    root.removeEventListener('pointerup', up)
    root.removeEventListener('pointercancel', up)
    root.removeEventListener('touchmove', touchMove)
    root.removeEventListener('click', click, { capture: true })
  }
}
