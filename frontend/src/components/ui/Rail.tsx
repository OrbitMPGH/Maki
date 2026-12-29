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
import { createPortal } from 'react-dom'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { afterPaint } from '../../lib/afterPaint'
import { IconChevronLeft, IconChevronRight } from '../../lib/icons'
import { useLingui } from '@lingui/react/macro'
import { Reflow } from './Reflow'

const RAIL_GAP = 14
const HEADER_SEARCH_LIMIT = 8

type RailMeasureEntry = {
  rail: HTMLDivElement
  apply: (left: boolean, right: boolean) => void
  lastLeftPx: number
  lastRightPx: number
}

// Coalesce all Rail geometry reads before any CSS custom-property writes. Initial post-mount
// measurements defer via afterPaint so they never block FCP; interactive scroll/resize updates
// flush on the next animation frame so edge fades stay responsive.
const pendingRails = new Map<HTMLDivElement, RailMeasureEntry>()
let cancelBatch: (() => void) | null = null
let batchUrgent = false

function flushRailBatch() {
  cancelBatch = null
  batchUrgent = false
  const entries = [...pendingRails.values()]
  pendingRails.clear()

  const measurements: Array<{
    entry: RailMeasureEntry
    leftPx: number
    rightPx: number
    left: boolean
    right: boolean
  }> = []

  // Read phase: measure all rails while styles are clean.
  for (const entry of entries) {
    const { rail } = entry
    if (!rail.isConnected) continue
    const first = rail.firstElementChild
    if (first?.checkVisibility && !first.checkVisibility({ contentVisibilityAuto: true })) continue
    const max = rail.scrollWidth - rail.clientWidth
    const scrollLeft = rail.scrollLeft
    measurements.push({
      entry,
      leftPx: Math.round(Math.max(0, scrollLeft)),
      rightPx: Math.round(Math.max(0, max - scrollLeft)),
      left: scrollLeft > 1,
      right: max > 1 && scrollLeft < max - 1,
    })
  }

  // Write phase: update CSS variables only when changed, then sync React arrow reach state.
  for (const m of measurements) {
    const { entry, leftPx, rightPx, left, right } = m
    if (entry.lastLeftPx !== leftPx) {
      entry.lastLeftPx = leftPx
      entry.rail.style.setProperty('--rail-left', `${leftPx}px`)
    }
    if (entry.lastRightPx !== rightPx) {
      entry.lastRightPx = rightPx
      entry.rail.style.setProperty('--rail-right', `${rightPx}px`)
    }
    entry.apply(left, right)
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
 * The `.section-header` a rail belongs to: the nearest one before it among its siblings, looking
 * through single-child wrappers (Discover's ranked wrapper) and stopping at another rail. A rail
 * with no header of its own, such as a group inside a panel, finds none and gets no arrows.
 */
function findHeader(rail: HTMLElement): HTMLElement | null {
  let node: HTMLElement | null = rail
  while (node) {
    let sibling = node.previousElementSibling
    for (let i = 0; sibling && i < HEADER_SEARCH_LIMIT; i++) {
      if (sibling.classList.contains('section-header')) return sibling as HTMLElement
      if (sibling.classList.contains('discover-rail') || sibling.querySelector('.discover-rail')) return null
      sibling = sibling.previousElementSibling
    }
    const parent: HTMLElement | null = node.parentElement
    if (!parent || parent.children.length !== 1) return null
    node = parent
  }
  return null
}

/**
 * The scroller behind every horizontal rail. It fades its edges when it overflows, and puts a pair
 * of prev/next buttons into the slot at the right end of the rail's `SectionHeader`, found by
 * position so the pages that render a header and a rail side by side need no wiring.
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
  const [reach, setReach] = useState({ left: false, right: false })
  const [slot, setSlot] = useState<HTMLElement | null>(null)
  const entryRef = useRef<RailMeasureEntry | null>(null)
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
        apply: (left, right) => setReach((prev) => (prev.left === left && prev.right === right ? prev : { left, right })),
      }
    }
    return entryRef.current
  }, [])

  const scheduleImmediate = useCallback(() => {
    const rail = ref.current
    if (rail) enqueueRailMeasure(getEntry(rail), true)
  }, [getEntry])

  // The header can mount after the rail, and a rail can be replaced under a stale slot, so the
  // lookup repeats whenever the children change or the stored slot has left the document.
  useLayoutEffect(() => {
    const rail = ref.current
    if (!rail) return
    const found = findHeader(rail)?.querySelector<HTMLElement>('.section-header-arrows') ?? null
    setSlot(found)
  }, [childKeys, slot?.isConnected])

  // Offscreen rails are content-visibility: auto, so their scrollWidth is only real once they have
  // been laid out. Batch measurements through the shared read-then-write queue so multiple rails
  // never interleave reads and writes.
  useEffect(() => {
    const rail = ref.current
    if (!rail) return
    const entry = getEntry(rail)
    enqueueRailMeasure(entry, false)
    rail.addEventListener('scroll', scheduleImmediate, { passive: true })
    rail.addEventListener('contentvisibilityautostatechange', scheduleImmediate)
    const unobserve = observeRail(entry)
    return () => {
      rail.removeEventListener('scroll', scheduleImmediate)
      rail.removeEventListener('contentvisibilityautostatechange', scheduleImmediate)
      unobserve()
    }
  }, [getEntry, scheduleImmediate, childKeys, ends])

  useEffect(() => {
    const rail = ref.current
    const header = slot?.closest<HTMLElement>('.section-header')
    if (!rail || !slot || !header) return
    const on = () => slot.setAttribute('data-hover', 'true')
    const off = () => slot.removeAttribute('data-hover')
    const targets = [rail, header]
    for (const el of targets) {
      el.addEventListener('pointerenter', on)
      el.addEventListener('pointerleave', off)
    }
    return () => {
      for (const el of targets) {
        el.removeEventListener('pointerenter', on)
        el.removeEventListener('pointerleave', off)
      }
      off()
    }
  }, [slot])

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
        ? Math.max(1, second.getBoundingClientRect().left - first.getBoundingClientRect().left)
        : cardWidth + gap
    // Advance ~85% of the visible rail width, snapped to whole card boundaries, minimum 2 cards.
    const visibleWidth = rail.clientWidth
    const targetCards = Math.max(2, Math.floor((visibleWidth * 0.85) / step))
    const stride = targetCards * step
    const maxScroll = Math.max(0, rail.scrollWidth - visibleWidth)
    const currentCard =
      direction > 0 ? Math.floor((rail.scrollLeft + 2) / step) : Math.ceil((rail.scrollLeft - 2) / step)
    const snapped = Math.min(maxScroll, Math.max(0, (currentCard + direction * targetCards) * step))
    const nextLeft =
      Math.abs(snapped - rail.scrollLeft) < 2
        ? Math.min(maxScroll, Math.max(0, rail.scrollLeft + direction * stride))
        : snapped
    rail.scrollTo({ left: nextLeft, behavior: scrollBehavior() })
  }

  const scrollable = reach.left || reach.right

  return (
    <>
      <div
        ref={ref}
        className={className ? `discover-rail ${className}` : 'discover-rail'}
        data-engine={engine || undefined}
        data-fade-start={reach.left || undefined}
        data-fade-end={reach.right || undefined}
        {...rest}
      >
        <Reflow within={ref} kind="card">
          {children}
        </Reflow>
        {ends && (
          <div className="discover-rail-item" data-reflow="rail:end">
            {end}
          </div>
        )}
      </div>
      {slot &&
        scrollable &&
        createPortal(
          <>
            <button
              type="button"
              className="rail-arrow"
              aria-label={t`Scroll back`}
              disabled={!reach.left}
              onClick={() => move(-1)}
            >
              <IconChevronLeft size={16} aria-hidden />
            </button>
            <button
              type="button"
              className="rail-arrow"
              aria-label={t`Scroll forward`}
              disabled={!reach.right}
              onClick={() => move(1)}
            >
              <IconChevronRight size={16} aria-hidden />
            </button>
          </>,
          slot,
        )}
    </>
  )
}
