import {
  Children,
  isValidElement,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type HTMLAttributes,
  type ReactNode,
} from 'react'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { afterPaint } from '../../lib/afterPaint'
import { IconChevronLeft, IconChevronRight } from '../../lib/icons'
import { useLingui } from '@lingui/react/macro'
import { Reflow } from './Reflow'

const RAIL_GAP = 14
/** How long after its last scroll event a rail counts as having arrived. */
const SETTLED_MS = 150

export interface RailReach {
  /** Cards are hidden before the first one in view, in reading order. */
  back: boolean
  /** Cards are hidden after the last one in view. */
  on: boolean
}

/** What lies out of view on each side. A right-to-left scroller counts down from zero. */
export function railReach(scrollLeft: number, max: number): RailReach & { backPx: number; onPx: number } {
  const at = Math.abs(scrollLeft)
  return {
    back: at > 1 && max > 1,
    on: max > 1 && at < max - 1,
    backPx: Math.round(Math.min(at, Math.max(0, max))),
    onPx: Math.round(Math.max(0, max - at)),
  }
}

/** Where one press leads: a screenful of whole cards on, at least two, from `at`. */
export function railStop(at: number, direction: -1 | 1, step: number, visible: number, max: number): number {
  // About 85% of what shows, so the card the eye stopped at stays in view.
  const cards = Math.max(2, Math.floor((visible * 0.85) / step))
  const clamp = (px: number) => Math.min(max, Math.max(0, px))
  const card = direction > 0 ? Math.floor((at + 2) / step) : Math.ceil((at - 2) / step)
  const snapped = clamp((card + direction * cards) * step)
  return Math.abs(snapped - at) < 2 ? clamp(at + direction * cards * step) : snapped
}

type RailMeasureEntry = {
  rail: HTMLDivElement
  apply: (reach: RailReach, middle: number) => void
  lastLeftPx: number
  lastRightPx: number
}

// Coalesce all Rail geometry reads before any CSS custom-property writes. Initial post-mount
// measurements defer via afterPaint so they never block FCP; interactive scroll/resize updates
// flush on the next animation frame so edge fades stay responsive.
const pendingRails = new Map<HTMLDivElement, RailMeasureEntry>()
let cancelBatch: (() => void) | null = null
let batchUrgent = false

/** The middle of the covers, from the top of the box the arrows stand in. */
function coverMiddle(rail: HTMLElement, first: Element | null): number {
  const box = rail.parentElement
  if (!first || !box) return 0
  const top = first.getBoundingClientRect().top - box.getBoundingClientRect().top
  // offsetHeight, so a card lifted under the pointer doesn't move the arrows.
  const cover = first.querySelector<HTMLElement>('.cover-poster') ?? (first as HTMLElement)
  return Math.round(top + cover.offsetHeight / 2)
}

function flushRailBatch() {
  cancelBatch = null
  batchUrgent = false
  const entries = [...pendingRails.values()]
  pendingRails.clear()

  const measurements: Array<{
    entry: RailMeasureEntry
    leftPx: number
    rightPx: number
    reach: RailReach
    middle: number
  }> = []

  // Read phase: measure all rails while styles are clean.
  for (const entry of entries) {
    const { rail } = entry
    if (!rail.isConnected) continue
    const first = rail.firstElementChild
    if (first?.checkVisibility && !first.checkVisibility({ contentVisibilityAuto: true })) continue
    const max = rail.scrollWidth - rail.clientWidth
    const { backPx, onPx, back, on } = railReach(rail.scrollLeft, max)
    measurements.push({
      entry,
      leftPx: backPx,
      rightPx: onPx,
      reach: { back, on },
      middle: back || on ? coverMiddle(rail, first) : 0,
    })
  }

  // Write phase: update CSS variables only when changed, then sync React arrow reach state.
  for (const m of measurements) {
    const { entry, leftPx, rightPx, reach, middle } = m
    if (entry.lastLeftPx !== leftPx) {
      entry.lastLeftPx = leftPx
      entry.rail.style.setProperty('--rail-left', `${leftPx}px`)
    }
    if (entry.lastRightPx !== rightPx) {
      entry.lastRightPx = rightPx
      entry.rail.style.setProperty('--rail-right', `${rightPx}px`)
    }
    entry.apply(reach, middle)
  }
}

function enqueueRailMeasure(entry: RailMeasureEntry, urgent: boolean) {
  pendingRails.set(entry.rail, entry)
  if (urgent && !batchUrgent && cancelBatch) {
    cancelBatch()
    cancelBatch = null
  }
  if (!cancelBatch) {
    batchUrgent = urgent
    if (urgent) {
      const id = requestAnimationFrame(flushRailBatch)
      cancelBatch = () => cancelAnimationFrame(id)
    } else {
      cancelBatch = afterPaint(flushRailBatch)
    }
  }
}

// Shared module-level observers and window resize listener across every mounted Rail so Home and
// Discover don't allocate a separate ResizeObserver, IntersectionObserver, and window listener per rail.
const activeRails = new Set<RailMeasureEntry>()
const resizeTargets = new WeakMap<Element, RailMeasureEntry>()
const visibleTargets = new WeakMap<Element, RailMeasureEntry>()
let sharedResizeObserver: ResizeObserver | null = null
let sharedIntersectionObserver: IntersectionObserver | null = null

function onWindowResize() {
  for (const entry of activeRails) enqueueRailMeasure(entry, true)
}

function getSharedResizeObserver(): ResizeObserver | null {
  if (typeof ResizeObserver === 'undefined') return null
  sharedResizeObserver ??= new ResizeObserver((entries) => {
    for (const r of entries) {
      const entry = resizeTargets.get(r.target)
      if (entry) enqueueRailMeasure(entry, false)
    }
  })
  return sharedResizeObserver
}

function getSharedIntersectionObserver(): IntersectionObserver | null {
  if (typeof IntersectionObserver === 'undefined') return null
  sharedIntersectionObserver ??= new IntersectionObserver((entries) => {
    for (const r of entries) {
      const entry = visibleTargets.get(r.target)
      if (entry) enqueueRailMeasure(entry, false)
    }
  })
  return sharedIntersectionObserver
}

function observeRail(entry: RailMeasureEntry): () => void {
  const { rail } = entry
  const firstChild = rail.firstElementChild
  if (activeRails.size === 0) window.addEventListener('resize', onWindowResize)
  activeRails.add(entry)

  const ro = getSharedResizeObserver()
  if (ro) {
    resizeTargets.set(rail, entry)
    ro.observe(rail)
    if (firstChild) {
      resizeTargets.set(firstChild, entry)
      ro.observe(firstChild)
    }
  }
  const io = getSharedIntersectionObserver()
  if (io) {
    visibleTargets.set(rail, entry)
    io.observe(rail)
  }

  return () => {
    pendingRails.delete(rail)
    activeRails.delete(entry)
    if (activeRails.size === 0) window.removeEventListener('resize', onWindowResize)
    if (ro) {
      ro.unobserve(rail)
      resizeTargets.delete(rail)
      if (firstChild) {
        ro.unobserve(firstChild)
        resizeTargets.delete(firstChild)
      }
    }
    if (io) {
      io.unobserve(rail)
      visibleTargets.delete(rail)
    }
  }
}

/**
 * The scroller behind every horizontal rail. An edge with more behind it fades and carries a round
 * button at the middle of the covers, shown while the pointer is over the rail or its heading, or the
 * focus is inside. A rail that fits has neither, and a touch screen has no buttons.
 */
export function Rail({
  engine,
  className,
  children,
  end,
  ...rest
}: HTMLAttributes<HTMLDivElement> & {
  engine?: boolean
  /** Stands after the last card, at a card's width, and slides with the cards. */
  end?: ReactNode
}) {
  const { t } = useLingui()
  const ref = useRef<HTMLDivElement>(null)
  const backRef = useRef<HTMLButtonElement>(null)
  const onRef = useRef<HTMLButtonElement>(null)
  const [{ back, on, middle }, setReach] = useState({ back: false, on: false, middle: 0 })
  // Where the running scroll leads, so quick presses add up instead of each starting from where the
  // rail happens to be.
  const aim = useRef<number | null>(null)
  const settle = useRef<ReturnType<typeof setTimeout>>(undefined)
  const entryRef = useRef<RailMeasureEntry | null>(null)
  // Read before the ends change: with no fade to wait for, a button that goes has lost its focus by
  // the time the effect runs.
  const focused = useRef<Element | null>(null)
  // `children` is a new array every render; the effects below only care when the set of cards changes.
  const childKeys = Children.toArray(children)
    .map((child) => (isValidElement(child) ? child.key : ''))
    .join('|')
  const ends = Boolean(end)

  const getEntry = useCallback((rail: HTMLDivElement): RailMeasureEntry => {
    if (!entryRef.current || entryRef.current.rail !== rail) {
      entryRef.current = {
        rail,
        lastLeftPx: -1,
        lastRightPx: -1,
        apply: (reach, middle) => {
          setReach((prev) => {
            if (prev.back === reach.back && prev.on === reach.on && prev.middle === middle) return prev
            if (prev.back !== reach.back || prev.on !== reach.on) focused.current = document.activeElement
            return { ...reach, middle }
          })
        },
      }
    }
    return entryRef.current
  }, [])

  const scheduleImmediate = useCallback(() => {
    const rail = ref.current
    if (rail) enqueueRailMeasure(getEntry(rail), true)
  }, [getEntry])

  const settleSoon = useCallback(() => {
    clearTimeout(settle.current)
    settle.current = setTimeout(() => (aim.current = null), SETTLED_MS)
  }, [])
  useEffect(() => () => clearTimeout(settle.current), [])

  // Offscreen rails are content-visibility: auto, so their scrollWidth is only real once they have
  // been laid out. Batch measurements through the shared read-then-write queue so multiple rails
  // never interleave reads and writes.
  useEffect(() => {
    const rail = ref.current
    if (!rail) return
    const entry = getEntry(rail)
    enqueueRailMeasure(entry, false)
    const onScroll = () => {
      if (aim.current !== null) settleSoon()
      scheduleImmediate()
    }
    // A hand on the rail takes it over from the button.
    const takeOver = () => (aim.current = null)
    rail.addEventListener('scroll', onScroll, { passive: true })
    rail.addEventListener('wheel', takeOver, { passive: true })
    rail.addEventListener('pointerdown', takeOver, { passive: true })
    rail.addEventListener('contentvisibilityautostatechange', scheduleImmediate)
    const unobserve = observeRail(entry)
    return () => {
      rail.removeEventListener('scroll', onScroll)
      rail.removeEventListener('wheel', takeOver)
      rail.removeEventListener('pointerdown', takeOver)
      rail.removeEventListener('contentvisibilityautostatechange', scheduleImmediate)
      unobserve()
    }
  }, [getEntry, scheduleImmediate, settleSoon, childKeys, ends])

  const move = (direction: -1 | 1) => {
    const rail = ref.current
    if (!rail) return
    const first = rail.firstElementChild
    const second = first?.nextElementSibling
    const cardWidth = first?.getBoundingClientRect().width ?? 180
    const style = getComputedStyle(rail)
    const gap = parseFloat(style.columnGap || style.gap) || RAIL_GAP
    const step =
      first && second
        ? Math.max(1, Math.abs(second.getBoundingClientRect().left - first.getBoundingClientRect().left))
        : cardWidth + gap
    const max = Math.max(0, rail.scrollWidth - rail.clientWidth)
    const next = railStop(aim.current ?? Math.abs(rail.scrollLeft), direction, step, rail.clientWidth, max)
    aim.current = next
    settleSoon()
    rail.scrollTo({ left: style.direction === 'rtl' ? -next : next, behavior: scrollBehavior() })
  }

  // The button at an end that was just reached goes. The focus it held moves to the other one.
  useLayoutEffect(() => {
    const active = focused.current
    focused.current = null
    if (!active) return
    if (!on && back && active === onRef.current) backRef.current?.focus({ preventScroll: true })
    if (!back && on && active === backRef.current) onRef.current?.focus({ preventScroll: true })
  }, [back, on])

  const arrow = (direction: -1 | 1) => {
    const off = direction < 0 ? !back : !on
    const Icon = direction < 0 ? IconChevronLeft : IconChevronRight
    return (
      <button
        ref={direction < 0 ? backRef : onRef}
        type="button"
        className="rail-arrow"
        data-side={direction < 0 ? 'back' : 'on'}
        data-off={off || undefined}
        aria-hidden={off || undefined}
        tabIndex={off ? -1 : undefined}
        style={{ top: middle }}
        aria-label={direction < 0 ? t`Scroll back` : t`Scroll forward`}
        // A press on one that is on its way out still lands on it.
        onFocus={off ? () => (direction < 0 ? onRef : backRef).current?.focus({ preventScroll: true }) : undefined}
        onClick={() => move(direction)}
      >
        <Icon size={20} aria-hidden />
      </button>
    )
  }

  return (
    <div className="rail">
      {(back || on) && (
        <>
          {arrow(-1)}
          {arrow(1)}
        </>
      )}
      <div
        ref={ref}
        className={className ? `discover-rail ${className}` : 'discover-rail'}
        data-engine={engine || undefined}
        data-fade-start={back || undefined}
        data-fade-end={on || undefined}
        {...rest}
      >
        <Reflow within={ref} kind="card">
          {children}
        </Reflow>
        {ends && (
          <div className="discover-rail-item rail-end-item" data-reflow="rail:end">
            {end}
          </div>
        )}
      </div>
    </div>
  )
}
