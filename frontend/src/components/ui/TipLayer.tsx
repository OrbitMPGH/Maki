import { useEffect, useLayoutEffect, useReducer, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { tipTakesEscape } from './confirmEscape'
import { TIP_KEY_ATTR, TIP_TARGET, labelOf, tipStore, type TipEntry, type TipSide } from './tipStore'

/** Gap between the target and the bubble. */
const GAP = 8
/** Keep the bubble this far off the viewport edges. */
const EDGE = 8
/** How far the arrow stays from the bubble's corners. */
const ARROW_INSET = 10
/** How long a bubble waits after the pointer leaves its target, so the pointer can cross the gap onto it. */
const LEAVE_GRACE_MS = 150
/**
 * A tip reached within this long of the last one closing moves over from where that one was, and
 * skips its open delay, rather than fading in from nothing: crossing a short gap between two
 * targets reads as one tip travelling.
 */
const WARM_MS = 300
const TIP_ID = 'tip-layer'
/** After a control acts, how long its own tip stays shut against focus coming back to it. */
const ACTED_QUIET_MS = 1000
const ACTS_ON_CLICK = 'button, a[href], input, select, textarea, summary, [role="button"], [role="radio"], [role="tab"], [role="menuitem"], [role="switch"], [role="checkbox"]'
/** The controls a tap should run rather than explain; badges and disabled controls have nothing else to do. */
const CONTROL = 'button, a[href], input, select, textarea, [role="button"], [role="switch"]'
const DISABLED = ':disabled, [aria-disabled="true"], [data-disabled]'

type How = 'hover' | 'focus' | 'touch'
type By = 'pointer' | 'focus' | 'touch' | 'forced'
type Source = { key: string; entry: TipEntry } | { text: string; mono: boolean }
interface Target {
  el: Element
  src: Source
}
interface Shown extends Target {
  by: By
  /** Changes only when the content does, so the same tip reopened does not crossfade into itself. */
  serial: number
  /** Whether the bubble travels from where it was, or appears in place. */
  morph: boolean
  /** What the bubble describes: the target, or the control focused inside it. */
  about: Element
}

function tapShowsTip(el: Element) {
  const control = el.matches(CONTROL) ? el : el.querySelector(CONTROL)
  return !control || control.matches(DISABLED)
}

/** Keyboard focus, not the focus a mouse press or a closing dialog hands back. */
function focusVisible(el: EventTarget | null) {
  try {
    return el instanceof Element && el.matches(':focus-visible')
  } catch {
    return true
  }
}

function resolve(el: Element, how: How): Source | null {
  const key = el.getAttribute(TIP_KEY_ATTR)
  const entry = key ? tipStore.get(key) : undefined
  if (key && entry) {
    const allowed = how === 'touch' ? entry.touch === true || (entry.touch === 'auto' && tapShowsTip(el)) : entry[how]
    if (allowed) return { key, entry }
  }
  const text = el.getAttribute('data-tip')
  if (text && (how !== 'touch' || tapShowsTip(el))) return { text, mono: el.hasAttribute('data-tip-mono') }
  return null
}

/** The innermost target that has a tip for this kind of trigger; one that doesn't passes it on to its parent. */
function findTarget(start: EventTarget | null, how: How): Target | null {
  let el = (start as Element | null)?.closest?.(TIP_TARGET) ?? null
  while (el) {
    const src = resolve(el, how)
    if (src) return { el, src }
    el = el.parentElement?.closest(TIP_TARGET) ?? null
  }
  return null
}

const sameSource = (a: Source, b: Source) => ('key' in a && 'key' in b ? a.key === b.key : 'text' in a && 'text' in b && a.text === b.text && a.mono === b.mono)

function contentOf(src: Source): ReactNode {
  return 'key' in src ? labelOf(tipStore.get(src.key) ?? src.entry) : src.text
}

function describe(el: Element, on: boolean) {
  const ids = (el.getAttribute('aria-describedby') ?? '').split(/\s+/).filter((id) => id && id !== TIP_ID)
  if (on) ids.push(TIP_ID)
  if (ids.length) el.setAttribute('aria-describedby', ids.join(' '))
  else el.removeAttribute('aria-describedby')
}

const squash = (text: string) => text.replace(/\s+/g, ' ').trim()

/**
 * Whether the tip only repeats what the target already says: its `aria-label`, or its own text,
 * as when a tip shows the whole of a truncated title. Describing it again would read it twice.
 */
function repeatsName(el: Element, text: string): boolean {
  const tip = squash(text)
  const label = el.getAttribute('aria-label')
  if (label != null) return squash(label) === tip
  return squash(el.textContent ?? '').includes(tip)
}

function shouldDescribe(t: Target, about: Element) {
  if ('text' in t.src) return !repeatsName(about, t.src.text)
  if (t.src.entry.describedAtRest) return false
  const label = t.src.entry.label
  return typeof label !== 'string' || !repeatsName(about, label)
}

/** Where the bubble goes for a target rect and the bubble's size: the preferred side, or another one when it doesn't fit. */
function place(r: DOMRect, w: number, h: number, side: TipSide) {
  const vw = document.documentElement.clientWidth || window.innerWidth
  const vh = document.documentElement.clientHeight || window.innerHeight
  const clamp = (v: number, lo: number, hi: number) => Math.max(lo, Math.min(v, hi))
  let s = side
  // A side tip with room on neither side (a phone) goes above instead.
  if ((s === 'left' || s === 'right') && r.left - GAP - w < EDGE && r.right + GAP + w > vw - EDGE) s = 'top'
  if (s === 'top' && r.top - GAP - h < EDGE && r.bottom + GAP + h <= vh - EDGE) s = 'bottom'
  else if (s === 'bottom' && r.bottom + GAP + h > vh - EDGE && r.top - GAP - h >= EDGE) s = 'top'
  else if (s === 'left' && r.left - GAP - w < EDGE && r.right + GAP + w <= vw - EDGE) s = 'right'
  else if (s === 'right' && r.right + GAP + w > vw - EDGE && r.left - GAP - w >= EDGE) s = 'left'
  if (s === 'top' || s === 'bottom') {
    const cx = r.left + r.width / 2
    const x = clamp(cx - w / 2, EDGE, vw - w - EDGE)
    const y = s === 'top' ? r.top - GAP - h : r.bottom + GAP
    return { side: s, x, y, arrow: clamp(cx - x, ARROW_INSET, w - ARROW_INSET) }
  }
  const cy = r.top + r.height / 2
  const y = clamp(cy - h / 2, EDGE, vh - h - EDGE)
  const x = s === 'left' ? r.left - GAP - w : r.right + GAP
  return { side: s, x, y, arrow: clamp(cy - y, ARROW_INSET, h - ARROW_INSET) }
}

function layoutTip(b: HTMLElement, c: HTMLElement | null, s: Shown) {
  if (!c || !s.el.isConnected) return
  const w = c.offsetWidth
  const h = c.offsetHeight
  const p = place(s.el.getBoundingClientRect(), w, h, 'key' in s.src ? s.src.entry.side : 'top')
  b.dataset.side = p.side
  b.style.transform = `translate3d(${Math.round(p.x)}px, ${Math.round(p.y)}px, 0)`
  b.style.width = `${w}px`
  b.style.height = `${h}px`
  b.style.setProperty('--tip-arrow', `${Math.round(p.arrow)}px`)
}

/**
 * The app's one tooltip bubble. Every tip goes through it: `data-tip` attributes and `<Tooltip>`
 * targets alike, found by delegated listeners rather than one floating instance per target. So
 * there is only ever one tip on screen, and moving from one target to the next moves this bubble
 * across, resizing it to the new content while the old text fades under the new.
 *
 * It opens on hover, on keyboard focus, and on a tap where the target allows it; the target is
 * described by the bubble while it shows; Escape closes it; and the pointer can rest on the
 * bubble without it closing (WCAG 1.4.13), while a click on it still reaches whatever is underneath.
 *
 * Mounted once, in App. A library grid renders several hundred cards, and a floating-ui instance
 * per card, sitting idle, was a large part of what made the grid slow.
 */
export function TipLayer() {
  const [active, setActive] = useState(false)
  const [shown, setShown] = useState<Shown | null>(null)
  // Kept apart from `shown` so the bubble can fade out still showing its old text in its old place.
  const [open, setOpen] = useState(false)
  const [outgoing, setOutgoing] = useState<{ serial: number; content: ReactNode } | null>(null)
  const [, refresh] = useReducer((n: number) => n + 1, 0)
  const bubble = useRef<HTMLDivElement>(null)
  const body = useRef<HTMLDivElement>(null)
  const current = useRef<Shown | null>(null)
  const closeTip = useRef<(() => void) | null>(null)

  useEffect(() => {
    let serial = 0
    let hiddenAt = -Infinity
    const warm = () => current.current !== null || performance.now() - hiddenAt < WARM_MS
    let leaveTimer: number | undefined
    const cancelLeave = () => {
      window.clearTimeout(leaveTimer)
      leaveTimer = undefined
    }
    let releaseClosedTimer: number | undefined
    const cancelReleaseClosed = () => {
      window.clearTimeout(releaseClosedTimer)
      releaseClosedTimer = undefined
    }
    const scheduleReleaseClosed = () => {
      cancelReleaseClosed()
      // Release DOM target references after the fade-out and warm-morph window so a hidden tip
      // never retains detached subtrees across tab or route unmounts.
      releaseClosedTimer = window.setTimeout(() => {
        releaseClosedTimer = undefined
        if (current.current) return
        last = null
        setShown(null)
        setOutgoing(null)
      }, WARM_MS)
    }
    let waiting: Element | null = null
    // Set while a pointer press on a control is down; see onPointerDown.
    let pressingControl = false
    let showTimer: number | undefined
    const cancelShow = () => {
      window.clearTimeout(showTimer)
      waiting = null
    }
    // The bubble lets clicks through to what is under it, so resting on it is a hit test on its box.
    const overBubble = (e: PointerEvent) => {
      const b = bubble.current?.getBoundingClientRect()
      return !!b && e.clientX >= b.left && e.clientX <= b.right && e.clientY >= b.top && e.clientY <= b.bottom
    }
    // What the bubble last displayed, open or fading: reopening the same thing does not crossfade.
    // Cleared once WARM_MS elapses after hiding so unmounted pages are never retained via last.el.
    let last: Shown | null = null

    const show = (t: Target, by: By, about: Element = t.el) => {
      cancelLeave()
      cancelReleaseClosed()
      const cur = current.current
      // A controlled tip ("Copied") holds the bubble until its owner lets go.
      if (cur?.by === 'forced' && by !== 'forced') return
      if (cur && cur.el === t.el && sameSource(cur.src, t.src)) {
        cur.by = by
        if (cur.about !== about) {
          describe(cur.about, false)
          if (shouldDescribe(t, about)) describe(about, true)
          cur.about = about
        }
        return
      }
      if (cur) describe(cur.about, false)
      if (shouldDescribe(t, about)) describe(about, true)
      const morph = warm()
      const same = last !== null && last.el === t.el && sameSource(last.src, t.src)
      const next: Shown = { ...t, by, serial: same && last ? last.serial : ++serial, morph, about }
      setOutgoing(morph && last && !same ? { serial: last.serial, content: contentOf(last.src) } : null)
      current.current = next
      last = next
      setShown(next)
      setOpen(true)
    }
    const hide = () => {
      cancelLeave()
      const cur = current.current
      if (!cur) return
      describe(cur.about, false)
      current.current = null
      hiddenAt = performance.now()
      setOpen(false)
      scheduleReleaseClosed()
    }
    // Only a tip the pointer opened closes when the pointer leaves; one opened by keyboard focus
    // stays until focus moves.
    const hideSoon = () => {
      const by = current.current?.by
      if (by !== 'pointer') return
      cancelLeave()
      leaveTimer = window.setTimeout(hide, LEAVE_GRACE_MS)
    }
    // Pointer and focus changes close a tip; a controlled one stays until its owner lets go.
    const dismiss = () => {
      cancelShow()
      if (current.current?.by !== 'forced') hide()
    }
    const close = () => {
      cancelShow()
      hide()
    }
    closeTip.current = close
    // A scroll closes the tip rather than leaving it stranded, except one on the focused control:
    // tabbing scrolls each control into view, and that tip follows it.
    let followFrame = 0
    const onScroll = () => {
      const cur = current.current
      if (cur?.by !== 'focus' || !cur.el.isConnected) return close()
      if (followFrame) return
      followFrame = requestAnimationFrame(() => {
        followFrame = 0
        const b = bubble.current
        const now = current.current
        if (!b || !now) return
        b.setAttribute('data-snap', '')
        layoutTip(b, body.current, now)
        void b.offsetWidth
        b.removeAttribute('data-snap')
      })
    }

    const onOver = (e: PointerEvent) => {
      if (e.pointerType === 'touch') return
      const t = findTarget(e.target, 'hover')
      const cur = current.current
      if (cur && cur.by !== 'touch' && (t?.el === cur.el || (!t && overBubble(e)))) {
        // Back on the open tip: a show still pending for a target crossed on the way is dropped.
        cancelShow()
        cancelLeave()
      } else if (t && t.el === waiting) return
      else if (t) {
        cancelShow()
        const delay = warm() ? 0 : 'key' in t.src ? t.src.entry.openDelay : Number(t.el.getAttribute('data-tip-delay')) || 0
        if (delay > 0) {
          if (cur) hideSoon()
          waiting = t.el
          showTimer = window.setTimeout(() => {
            waiting = null
            const again = t.el.isConnected ? findTarget(t.el, 'hover') : null
            if (again) show(again, 'pointer')
          }, delay)
        } else show(t, 'pointer')
      } else {
        cancelShow()
        hideSoon()
      }
    }
    // Out of the window: no later pointerover would cancel a pending show, so drop it here.
    const onOut = (e: PointerEvent) => {
      if (e.relatedTarget || e.pointerType === 'touch') return
      cancelShow()
      if (current.current) hideSoon()
    }
    const onMove = (e: PointerEvent) => {
      const cur = current.current
      if (!cur || e.pointerType === 'touch') return
      if (!cur.el.isConnected) close()
      else if (overBubble(e) || cur.el.contains(e.target as Node)) cancelLeave()
      else if (leaveTimer === undefined) hideSoon()
    }
    const onKey = (e: KeyboardEvent) => {
      // A press released outside the window never sends pointerup; the keyboard is in use now.
      pressingControl = false
      if (e.key !== 'Escape') return
      cancelShow()
      // One under the pointer closes and lets the Escape through, as Mantine's tips did.
      if (current.current) hide()
    }
    // Pressing a control focuses it; its tip stays shut, or it would come straight back over
    // whatever the press opens. A tap on a badge or a disabled control shows its tip, and a second
    // tap on it closes it again.
    const onPointerDown = (e: PointerEvent) => {
      const before = current.current
      dismiss()
      pressingControl = !!(e.target as HTMLElement | null)?.closest?.(ACTS_ON_CLICK)
      if (e.pointerType !== 'touch') return
      const t = findTarget(e.target, 'touch')
      if (t && !(before?.by === 'touch' && before.el === t.el)) show(t, 'touch')
    }
    const onPointerUp = () => {
      pressingControl = false
    }
    const onBlur = () => {
      pressingControl = false
      dismiss()
    }
    // Copying over plain HTTP goes through a hidden textarea and hands focus back to the button,
    // which would reopen the tip the click just closed. Held weakly so clicked controls that unmount
    // on navigation are never retained.
    let actedOn: WeakRef<Element> | null = null
    let actedAt = 0
    const justActed = (el: Element) => actedOn?.deref() === el && performance.now() - actedAt < ACTED_QUIET_MS
    const onFocus = (e: Event) => {
      const t = findTarget(e.target, 'focus')
      const cur = current.current
      cancelShow()
      // Lifting the finger moves focus as well; that belongs to the tap that opened the tip.
      if (cur?.by === 'touch' && (t?.el === cur.el || !focusVisible(e.target))) return
      // A screen reader reads a description only off the focused element, not a wrapper round it.
      const focused = e.target instanceof Element && t?.el.contains(e.target) ? e.target : undefined
      if (t && !pressingControl && !justActed(t.el) && focusVisible(e.target)) show(t, 'focus', focused)
      else dismiss()
    }
    const onFocusOut = () => {
      if (current.current?.by === 'touch') cancelShow()
      else dismiss()
    }
    // Enter or Space on a focused control fires a click with no pointerdown. The control has acted,
    // so its tip goes rather than sitting over what it opened or over a copy button's "Copied".
    // A disabled control did nothing, so the tip a tap opened on it stays.
    const onClick = (e: MouseEvent) => {
      const control = (e.target as HTMLElement | null)?.closest?.(ACTS_ON_CLICK)
      if (!control || control.matches(DISABLED)) return
      actedOn = new WeakRef(control.closest(TIP_TARGET) ?? control)
      actedAt = performance.now()
      dismiss()
    }

    const release = tipStore.claim({
      refresh(key) {
        const cur = current.current
        if (cur && 'key' in cur.src && cur.src.key === key) refresh()
      },
      force(key, el) {
        const entry = tipStore.get(key)
        if (entry) show({ el, src: { key, entry } }, 'forced')
      },
      release(key) {
        const cur = current.current
        if (cur?.by === 'forced' && 'key' in cur.src && cur.src.key === key) hide()
      },
      drop(key) {
        const cur = current.current
        if (cur && 'key' in cur.src && cur.src.key === key) hide()
        if (last && 'key' in last.src && last.src.key === key) {
          last = null
          if (!current.current && releaseClosedTimer === undefined) scheduleReleaseClosed()
        }
      },
    })
    // Another TipLayer already drives the bubble (a story rendering one inside the app's providers).
    if (!release) return
    setActive(true)

    // A tip on the focused control takes the Escape, so the modal or drawer it sits in stays. Asked ahead of
    // those, which listen on the window.
    const stopEscape = tipTakesEscape(() => {
      if (current.current?.by !== 'focus') return false
      cancelShow()
      hide()
      return true
    })

    document.addEventListener('pointerover', onOver)
    document.addEventListener('pointerout', onOut)
    document.addEventListener('pointermove', onMove, { passive: true })
    document.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('pointerup', onPointerUp)
    // A touch the browser takes over for scrolling ends in pointercancel, never pointerup.
    document.addEventListener('pointercancel', onPointerUp)
    // Capture: the reader toolbar stops clicks from bubbling out of it.
    document.addEventListener('click', onClick, { capture: true })
    document.addEventListener('keydown', onKey, { capture: true })
    document.addEventListener('focusin', onFocus)
    document.addEventListener('focusout', onFocusOut)
    // Capture, so a scroll inside any nested scroller counts too. Passive: this fires on every
    // frame of every scroll in the app, including each Discover rail's own.
    window.addEventListener('scroll', onScroll, { capture: true, passive: true })
    window.addEventListener('blur', onBlur)

    return () => {
      release()
      stopEscape()
      setActive(false)
      setOpen(false)
      setShown(null)
      setOutgoing(null)
      cancelLeave()
      cancelReleaseClosed()
      cancelShow()
      last = null
      actedOn = null
      if (current.current) describe(current.current.about, false)
      current.current = null
      document.removeEventListener('pointerover', onOver)
      document.removeEventListener('pointerout', onOut)
      document.removeEventListener('pointermove', onMove)
      document.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('pointerup', onPointerUp)
      document.removeEventListener('pointercancel', onPointerUp)
      document.removeEventListener('click', onClick, { capture: true })
      document.removeEventListener('keydown', onKey, { capture: true })
      document.removeEventListener('focusin', onFocus)
      document.removeEventListener('focusout', onFocusOut)
      window.removeEventListener('scroll', onScroll, true)
      cancelAnimationFrame(followFrame)
      closeTip.current = null
      window.removeEventListener('blur', onBlur)
    }
  }, [])

  // Size and place the bubble from the content's natural size, before paint. A tip that appears
  // from nothing is put in place with its geometry transitions off, so only the fade shows; one
  // that follows another travels and resizes from where the last one was.
  const snapNext = useRef(false)
  useLayoutEffect(() => {
    if (shown && !shown.morph) snapNext.current = true
  }, [shown])
  useLayoutEffect(() => {
    const b = bubble.current
    if (!b || !shown) return
    if (snapNext.current) {
      snapNext.current = false
      b.setAttribute('data-snap', '')
      layoutTip(b, body.current, shown)
      void b.offsetWidth
      b.removeAttribute('data-snap')
    } else layoutTip(b, body.current, shown)
  })
  // Content that changes size while it shows (a label that updates, a lazy part that arrives) keeps
  // the bubble fitted. Watching the target too catches it leaving the page (a row re-rendered under
  // a tapped tip, which no pointer event would close). Disconnect immediately once closed so
  // detached targets are not kept alive by ResizeObserver.
  useEffect(() => {
    const b = bubble.current
    const c = body.current
    if (!open || !b || !c || !shown || typeof ResizeObserver === 'undefined') return
    const ro = new ResizeObserver(() => {
      if (shown.el.isConnected) layoutTip(b, c, shown)
      else if (current.current === shown) closeTip.current?.()
    })
    ro.observe(c)
    ro.observe(shown.el)
    // Focus handed on by `Reflow` lands on an item that is still sliding to its place.
    for (const slide of shown.el.closest('[data-reflow]')?.getAnimations() ?? []) {
      slide.finished.then(() => {
        if (current.current === shown) layoutTip(b, c, shown)
      }, () => {})
    }
    return () => ro.disconnect()
  }, [open, shown])

  if (!active) return null
  const src = shown?.src
  const mono = !!src && 'text' in src && src.mono
  const maxWidth = src && 'key' in src ? (tipStore.get(src.key) ?? src.entry).maxWidth : undefined
  // Rendered while idle too: a node that mounts already open has no opacity to fade from.
  return createPortal(
    <div
      ref={bubble}
      id={TIP_ID}
      className="tip"
      role="tooltip"
      aria-hidden={!open}
      data-open={open || undefined}
      data-mono={mono || undefined}
    >
      <span className="tip-arrow" aria-hidden="true" />
      <div className="tip-clip">
        {outgoing && outgoing.serial !== shown?.serial && (
          <div key={outgoing.serial} className="tip-body" data-leaving="" aria-hidden="true" onAnimationEnd={() => setOutgoing(null)}>
            {outgoing.content}
          </div>
        )}
        {shown && (
          <div
            key={shown.serial}
            ref={body}
            className="tip-body"
            data-entering={(shown.morph && outgoing !== null) || undefined}
            style={maxWidth !== undefined ? { maxWidth: `min(${typeof maxWidth === 'number' ? `${maxWidth}px` : maxWidth}, calc(100vw - ${EDGE * 2}px))` } : undefined}
          >
            {contentOf(shown.src)}
          </div>
        )}
      </div>
    </div>,
    document.body,
  )
}
