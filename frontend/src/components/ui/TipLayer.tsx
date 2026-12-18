import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'

/** Gap between the target and the tooltip, and the room needed above before it flips under. */
const GAP = 8
const FLIP_THRESHOLD = 44
/** Keep the bubble this far off the viewport edges. */
const EDGE = 8
/** How long a bubble waits after the pointer leaves its target, so the pointer can cross the gap onto it. */
const LEAVE_GRACE_MS = 150
const TIP_ID = 'tip-layer'
/** After a control acts, how long its own tip stays shut against focus coming back to it. */
const ACTED_QUIET_MS = 1000
const ACTS_ON_CLICK = 'button, a[href], input, select, textarea, summary, [role="button"], [role="radio"], [role="tab"], [role="menuitem"], [role="switch"], [role="checkbox"]'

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

interface TipState {
  text: string
  /** Viewport x of the target's centre, where the arrow wants to point. */
  anchorX: number
  y: number
  below: boolean
  /** The target's bottom edge, for flipping a bubble too tall to fit above it. */
  targetBottom: number
  /** From `data-tip-mono`: a machine string, set in the monospace face and allowed a wider bubble. */
  mono: boolean
}

/**
 * One delegated tooltip for the whole app: any element carrying `data-tip` gets it on hover or
 * keyboard focus, styled like Mantine's. The target is described by the bubble while it shows,
 * Escape dismisses it, and the pointer can rest on the bubble without it closing (WCAG 1.4.13)
 * while a click on it still reaches whatever is underneath.
 *
 * Mounted once, in App. That's the entire point: a library grid renders several hundred cards,
 * and giving each one its own `<Tooltip>` meant hundreds of floating-ui instances mounted just to
 * sit idle, which is a large part of what made the grid slow. Delegating costs one listener and
 * one node no matter how many targets are on screen.
 */
export function TipLayer() {
  const [tip, setTip] = useState<TipState | null>(null)
  // Kept apart from `tip` so the bubble can fade *out* still showing its old text in its old
  // place. Clearing `tip` on hide would blank the thing mid-fade.
  const [open, setOpen] = useState(false)
  const [pos, setPos] = useState<{ left: number; arrow: number } | null>(null)
  const target = useRef<Element | null>(null)
  const bubble = useRef<HTMLDivElement>(null)

  useEffect(() => {
    let leaveTimer: number | undefined
    const cancelLeave = () => {
      window.clearTimeout(leaveTimer)
      leaveTimer = undefined
    }
    // A target with `data-tip-delay` (ms) waits that long under the pointer before it shows.
    let waiting: Element | null = null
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

    const show = (el: Element) => {
      const text = el.getAttribute('data-tip')
      if (!text) return
      cancelLeave()
      if (target.current && target.current !== el) describe(target.current, false)
      target.current = el
      if (!repeatsName(el, text)) describe(el, true)
      const r = el.getBoundingClientRect()
      const below = r.top < FLIP_THRESHOLD
      setPos(null)
      setTip({
        text,
        anchorX: r.left + r.width / 2,
        y: below ? r.bottom + GAP : r.top - GAP,
        below,
        targetBottom: r.bottom,
        mono: el.hasAttribute('data-tip-mono'),
      })
      setOpen(true)
    }

    const hide = () => {
      cancelLeave()
      if (!target.current) return
      describe(target.current, false)
      target.current = null
      setOpen(false)
    }
    const hideSoon = () => {
      cancelLeave()
      leaveTimer = window.setTimeout(hide, LEAVE_GRACE_MS)
    }
    const dismiss = () => {
      cancelShow()
      hide()
    }

    const onOver = (e: PointerEvent) => {
      const el = (e.target as HTMLElement | null)?.closest?.('[data-tip]')
      if (target.current && (el === target.current || overBubble(e))) {
        // Back on the open tip: a show still pending for a target crossed on the way is dropped.
        cancelShow()
        cancelLeave()
      } else if (el && el === waiting) return
      else if (el) {
        cancelShow()
        const delay = Number(el.getAttribute('data-tip-delay'))
        if (delay > 0) {
          if (target.current) hideSoon()
          waiting = el
          showTimer = window.setTimeout(() => {
            waiting = null
            if (el.isConnected) show(el)
          }, delay)
        } else show(el)
      } else {
        cancelShow()
        hideSoon()
      }
    }
    // Out of the window: no later pointerover would cancel a pending show, so drop it here.
    const onOut = (e: PointerEvent) => {
      if (e.relatedTarget) return
      cancelShow()
      if (target.current) hideSoon()
    }
    const onMove = (e: PointerEvent) => {
      if (!target.current) return
      if (overBubble(e) || target.current.contains(e.target as Node)) cancelLeave()
      else if (leaveTimer === undefined) hideSoon()
    }
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return
      cancelShow()
      if (!target.current) return
      // Only the tip closes, not a modal or drawer the target sits in.
      e.stopPropagation()
      hide()
    }
    // Pressing a control focuses it; its tip stays shut, or it would come straight back over
    // whatever the press opens. A tap on a focusable read-only target (a heatmap cell) still shows
    // its tip, which is the only way to read it on touch.
    let pressingControl = false
    const onPointerDown = (e: PointerEvent) => {
      dismiss()
      pressingControl = !!(e.target as HTMLElement | null)?.closest?.(ACTS_ON_CLICK)
    }
    const onPointerUp = () => {
      pressingControl = false
    }
    // Copying over plain HTTP goes through a hidden textarea and hands focus back to the button,
    // which would reopen the tip the click just closed.
    let actedOn: Element | null = null
    let actedAt = 0
    const justActed = (el: Element) => el === actedOn && performance.now() - actedAt < ACTED_QUIET_MS
    const onFocus = (e: Event) => {
      const el = (e.target as HTMLElement | null)?.closest?.('[data-tip]')
      cancelShow()
      if (el && !pressingControl && !justActed(el)) show(el)
      else hide()
    }
    // Enter or Space on a focused control fires a click with no pointerdown. The control has acted,
    // so its tip goes rather than sitting over what it opened or over a copy button's "Copied".
    const onClick = (e: MouseEvent) => {
      const control = (e.target as HTMLElement | null)?.closest?.(ACTS_ON_CLICK)
      if (!control) return
      actedOn = control.closest('[data-tip]') ?? control
      actedAt = performance.now()
      dismiss()
    }

    document.addEventListener('pointerover', onOver)
    document.addEventListener('pointerout', onOut)
    document.addEventListener('pointermove', onMove, { passive: true })
    document.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('pointerup', onPointerUp)
    // A touch the browser takes over for scrolling ends in pointercancel, never pointerup.
    document.addEventListener('pointercancel', onPointerUp)
    document.addEventListener('click', onClick)
    document.addEventListener('keydown', onKey, { capture: true })
    document.addEventListener('focusin', onFocus)
    document.addEventListener('focusout', dismiss)
    // Capture, so a scroll inside any nested scroller dismisses too rather than leaving the
    // bubble stranded next to where the target used to be. Passive: this fires on every frame of
    // every scroll in the app, including each Discover rail's own.
    window.addEventListener('scroll', dismiss, { capture: true, passive: true })
    window.addEventListener('blur', dismiss)

    return () => {
      document.removeEventListener('pointerover', onOver)
      document.removeEventListener('pointerout', onOut)
      document.removeEventListener('pointermove', onMove)
      cancelLeave()
      cancelShow()
      if (target.current) describe(target.current, false)
      document.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('pointerup', onPointerUp)
      document.removeEventListener('pointercancel', onPointerUp)
      document.removeEventListener('click', onClick)
      document.removeEventListener('keydown', onKey, { capture: true })
      document.removeEventListener('focusin', onFocus)
      document.removeEventListener('focusout', dismiss)
      window.removeEventListener('scroll', dismiss, true)
      window.removeEventListener('blur', dismiss)
    }
  }, [])

  // Clamp to the viewport once the bubble's real width is known: a card on the left edge of the
  // grid would otherwise centre its tooltip off-screen. The arrow keeps pointing at the target.
  useLayoutEffect(() => {
    if (!tip || !bubble.current) return
    // A long wrapped path can be taller than the room above its target; it goes underneath instead.
    if (!tip.below && tip.y - bubble.current.offsetHeight < EDGE) {
      setTip({ ...tip, below: true, y: tip.targetBottom + GAP })
      return
    }
    const w = bubble.current.offsetWidth
    const viewportW = document.documentElement.clientWidth || window.innerWidth
    const left = Math.min(Math.max(tip.anchorX - w / 2, EDGE), viewportW - w - EDGE)
    setPos({ left, arrow: tip.anchorX - left })
  }, [tip])

  // Rendered unconditionally rather than mounted on demand: a node that mounts already open has
  // no previous opacity to animate from, so the first tooltip of the session would pop in while
  // every later one faded. Idle it costs one empty, transparent, non-interactive div.
  return createPortal(
    <div
      ref={bubble}
      id={TIP_ID}
      className="tip"
      role="tooltip"
      aria-hidden={!open}
      data-open={open || undefined}
      data-below={tip?.below || undefined}
      data-mono={tip?.mono || undefined}
      style={{
        top: tip?.y ?? -9999,
        // Rendered off-screen for the first frame so its width can be measured without a flash
        // of the bubble sitting in the wrong place.
        left: pos ? pos.left : -9999,
        transform: tip?.below ? undefined : 'translateY(-100%)',
        ...(pos ? { '--tip-arrow': `${pos.arrow}px` } : {}),
      } as React.CSSProperties}
    >
      {tip?.text}
    </div>,
    document.body,
  )
}
