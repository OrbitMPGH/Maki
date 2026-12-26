import { useRef, useState, type ComponentPropsWithoutRef, type MouseEvent, type PointerEvent, type ReactNode } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { SWIPE_SLOP, swipeGoesThrough, swipeIntent, swipeMayStart, swipeTravel } from '../../lib/swipe'

interface Touch {
  id: number
  x: number
  y: number
  rtl: boolean
  taken: boolean
  travel: number
  /** The finger's last places, for how fast it was going when it let go. */
  trail: { at: number; travel: number }[]
}

/** How far back the speed of a flick is measured, in ms. */
const FLICK_WINDOW = 100

/**
 * A row a finger can swipe away toward the start edge. Touch only: a mouse and a keyboard need another
 * way to the same thing, which the row has to offer itself. `onSwipe` runs once the row is out of sight,
 * and is expected to take it out of the list.
 */
export function SwipeRow({
  behind,
  onSwipe,
  children,
  className,
  ...rest
}: {
  /** What stands behind the row while it moves: the action's icon and its word. */
  behind: ReactNode
  onSwipe: () => void
} & ComponentPropsWithoutRef<'div'>) {
  const front = useRef<HTMLDivElement>(null)
  const touch = useRef<Touch | null>(null)
  const settling = useRef(false)
  const swallowClick = useRef(false)
  const [swiping, setSwiping] = useState(false)

  const place = (t: Touch) => {
    if (front.current) front.current.style.translate = `${t.rtl ? t.travel : -t.travel}px 0`
  }

  const down = (e: PointerEvent) => {
    if (e.pointerType !== 'touch' || !e.isPrimary || settling.current) return
    swallowClick.current = false
    if (!swipeMayStart(e.clientX, window.innerWidth)) return
    const rtl = getComputedStyle(e.currentTarget).direction === 'rtl'
    touch.current = { id: e.pointerId, x: e.clientX, y: e.clientY, rtl, taken: false, travel: 0, trail: [] }
  }

  const move = (e: PointerEvent) => {
    const t = touch.current
    if (!t || t.id !== e.pointerId) return
    const dx = e.clientX - t.x
    if (!t.taken) {
      const intent = swipeIntent(dx, e.clientY - t.y, t.rtl)
      if (intent === 'leave') touch.current = null
      if (intent !== 'take') return
      t.taken = true
      swallowClick.current = true
      e.currentTarget.setPointerCapture(e.pointerId)
      setSwiping(true)
    }
    t.travel = Math.max(0, swipeTravel(dx, t.rtl) - SWIPE_SLOP)
    t.trail.push({ at: e.timeStamp, travel: t.travel })
    while (t.trail.length > 1 && e.timeStamp - t.trail[0].at > FLICK_WINDOW) t.trail.shift()
    place(t)
  }

  const settle = (t: Touch, gone: boolean) => {
    const el = front.current
    if (!el) return
    const from = el.style.translate
    const width = el.offsetWidth
    const done = () => {
      settling.current = false
      if (gone) onSwipe()
      else {
        el.style.translate = ''
        setSwiping(false)
      }
    }
    el.style.translate = gone ? `${t.rtl ? width : -width}px 0` : '0px 0'
    if (reduceMotion()) return done()
    settling.current = true
    const run = el.animate([{ translate: from }, { translate: el.style.translate }], {
      duration: pacedMs(DUR.medium),
      easing: EASE_MOVE_CSS,
    })
    run.onfinish = done
    run.oncancel = done
  }

  const up = (e: PointerEvent, cancelled: boolean) => {
    const t = touch.current
    if (!t || t.id !== e.pointerId) return
    touch.current = null
    if (!t.taken) return
    // The click that follows a swipe is not a press on the row. It comes at once, if it comes.
    window.setTimeout(() => {
      swallowClick.current = false
    }, 300)
    const first = t.trail[0]
    const elapsed = e.timeStamp - first.at
    const speed = elapsed > 0 ? (t.travel - first.travel) / elapsed : 0
    settle(t, !cancelled && swipeGoesThrough(t.travel, e.currentTarget.clientWidth, speed))
  }

  const click = (e: MouseEvent) => {
    if (!swallowClick.current) return
    swallowClick.current = false
    e.preventDefault()
    e.stopPropagation()
  }

  return (
    <div
      {...rest}
      className={className ? `swipe-row ${className}` : 'swipe-row'}
      data-swiping={swiping || undefined}
      onPointerDown={down}
      onPointerMove={move}
      onPointerUp={(e) => up(e, false)}
      onPointerCancel={(e) => up(e, true)}
      onClickCapture={click}
    >
      {swiping && (
        <div className="swipe-row-behind" aria-hidden>
          {behind}
        </div>
      )}
      <div className="swipe-row-front" ref={front}>
        {children}
      </div>
    </div>
  )
}
