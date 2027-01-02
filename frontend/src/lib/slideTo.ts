import { flushSync } from 'react-dom'
import { reduceMotion } from './a11yPrefs'
import { DUR, EASE_MOVE_CSS, MOVE, pacedMs } from './motion'
import { pageScroller, pageScrollTop } from './pageScroll'
import { markOf } from './reflow'

/**
 * After a press that sorts, filters or groups a list, its items slide to their new place. Reflow
 * (components/ui/Reflow) moves only what the user removes or brings back and leaves such a change alone,
 * so the two never move the same item.
 *
 * Items are the `data-reflow` elements, and a grouped list's headings carry `data-slide`. A list grouped
 * another way (`data-group-by` inside it) cross-fades: nothing in it has a place to come from.
 */

interface Box {
  el: HTMLElement
  key: string
  left: number
  top: number
  width: number
  height: number
}

interface Before {
  boxes: Map<string, Box & { parent: Node | null; opacity: number }>
  grouping: string
  scroll: number
}

/** The most items that move at once. */
const MOST = 80
/** With more than this share of the screen new, sliding covers would only cross each other. */
const MOSTLY_NEW = 0.6
const NEW_DELAY = DUR.fast / 2

/** What this module is moving, by element. */
const running = new Map<HTMLElement, Animation>()
/** Lists measured for a press whose change isn't drawn yet. */
const waiting = new Set<HTMLElement>()
/** Parents a leaving item is placed against, with how many still are. */
const anchored = new Map<HTMLElement, { count: number; position: string }>()

const groupingOf = (list: HTMLElement) => list.querySelector<HTMLElement>('[data-group-by]')?.dataset.groupBy ?? ''
const inView = (box: Box) => box.top < innerHeight && box.top + box.height > 0
const near = (box: Box) => box.top < innerHeight * 2 && box.top + box.height > -innerHeight
const centre = (box: Box) => Math.abs(box.top + box.height / 2 - innerHeight / 2)

/** Every item and heading. A series can stand in two groups, so its key holds the heading above it. */
function boxesOf(list: HTMLElement): Box[] {
  let heading = ''
  return [...list.querySelectorAll<HTMLElement>('[data-reflow], [data-slide]')].map((el) => {
    if (el.dataset.slide !== undefined) heading = `${el.dataset.slide}/`
    const { left, top, width, height } = el.getBoundingClientRect()
    return { el, key: heading + (el.dataset.reflow ?? ''), left, top, width, height }
  })
}

const closest = (boxes: Box[]) => {
  const found = boxes.filter(near)
  return found.length <= MOST ? found : found.sort((a, b) => centre(a) - centre(b)).slice(0, MOST)
}

/** Reflow is moving something here, or is about to: an item the user just removed is still in the list. */
function reflowing(list: HTMLElement, boxes: Box[]): boolean {
  if (boxes.some(({ el }) => el.dataset.reflow !== undefined && markOf(el.dataset.reflow)?.kind === 'leave')) return true
  return list.getAnimations({ subtree: true }).some((animation) => {
    const el = (animation.effect as KeyframeEffect | null)?.target
    return el instanceof HTMLElement && el.dataset.reflow !== undefined && animation.constructor === Animation && running.get(el) !== animation
  })
}

function look(list: HTMLElement): Before | null {
  if (reduceMotion() || list.getClientRects().length === 0) return null
  const boxes = boxesOf(list)
  if (reflowing(list, boxes)) return null
  return {
    boxes: new Map(
      closest(boxes).map((box) => [
        box.key,
        { ...box, parent: box.el.parentNode, opacity: running.has(box.el) ? Number(getComputedStyle(box.el).opacity) : 1 },
      ]),
    ),
    grouping: groupingOf(list),
    scroll: pageScrollTop(),
  }
}

function run(el: HTMLElement, frames: PropertyIndexedKeyframes, seconds: number, delay = 0) {
  const animation = el.animate(frames, {
    duration: pacedMs(seconds),
    delay: pacedMs(delay),
    easing: EASE_MOVE_CSS,
    fill: 'backwards',
  })
  running.set(el, animation)
  const drop = () => {
    if (running.get(el) === animation) running.delete(el)
  }
  animation.onfinish = drop
  animation.oncancel = drop
}

/** The top of the list under the bars pinned over it (its `scroll-margin-top`). */
function scrollToList(list: HTMLElement) {
  const scroller = pageScroller()
  const margin = parseFloat(getComputedStyle(list).scrollMarginTop) || 0
  const top = list.getBoundingClientRect().top - (scroller?.getBoundingClientRect().top ?? 0) - margin
  ;(scroller ?? window).scrollTo({ top: pageScrollTop() + top, behavior: 'instant' })
}

function release(parent: HTMLElement) {
  const anchor = anchored.get(parent)
  if (!anchor || --anchor.count > 0) return
  anchored.delete(parent)
  parent.style.position = anchor.position
}

/**
 * What left the list, or the screen, fades where it was. React has dropped the elements that left, so
 * they go back in for the fade alone. What is only somewhere else in the list now fades as a copy. Both
 * are out of the flow, and out of reach of pointer, focus and screen readers.
 */
function fadeOut(
  list: HTMLElement,
  gone: (Box & { parent: Node | null; opacity: number })[],
  keys: ReadonlySet<string>,
  seconds: number,
) {
  const placed: { box: Box & { opacity: number }; parent: HTMLElement }[] = []
  for (const box of gone) {
    const el = keys.has(box.key) ? (box.el.cloneNode(true) as HTMLElement) : box.el
    const stays = box.parent instanceof HTMLElement && box.parent.isConnected
    // A table row has its columns from the table around it.
    if (el.isConnected || (!stays && el.matches('[role="row"]'))) continue
    const parent = stays ? (box.parent as HTMLElement) : list
    const anchor = anchored.get(parent)
    if (anchor) anchor.count++
    else {
      anchored.set(parent, { count: 1, position: parent.style.position })
      if (getComputedStyle(parent).position === 'static') parent.style.position = 'relative'
    }
    el.removeAttribute('data-reflow')
    el.removeAttribute('data-slide')
    el.inert = true
    el.setAttribute('aria-hidden', 'true')
    Object.assign(el.style, {
      position: 'absolute',
      inset: '0 auto auto 0',
      width: `${box.width}px`,
      height: `${box.height}px`,
      margin: '0',
      boxSizing: 'border-box',
      pointerEvents: 'none',
      transition: 'none',
    })
    parent.appendChild(el)
    placed.push({ box: { ...box, el }, parent })
  }
  const at = placed.map(({ box }) => box.el.getBoundingClientRect())
  placed.forEach(({ box, parent }, index) => {
    const { el } = box
    el.style.left = `${box.left - at[index].left}px`
    el.style.top = `${box.top - at[index].top}px`
    const fade = el.animate(
      { opacity: [box.opacity, 0], transform: ['none', `scale(${MOVE.open})`] },
      { duration: pacedMs(seconds), easing: EASE_MOVE_CSS, fill: 'forwards' },
    )
    fade.onfinish = fade.oncancel = () => {
      el.remove()
      release(parent)
    }
  })
}

function settle(list: HTMLElement, before: Before) {
  if (!list.isConnected || list.getClientRects().length === 0) return
  // Measured where they were drawn, so what still moves from the press before starts from there.
  for (const [el, animation] of running) {
    if (el.isConnected && !list.contains(el)) continue
    animation.cancel()
    running.delete(el)
  }
  // The new list ends far above the place the page was scrolled to.
  if (before.scroll - pageScrollTop() > innerHeight / 2) scrollToList(list)

  const all = boxesOf(list)
  const now = closest(all)
  const keys = new Set(all.map((box) => box.key))
  const seen = [...before.boxes.values()].filter(inView)
  const shown = now.filter(inView)
  const fresh = shown.filter((box) => !before.boxes.has(box.key))
  if (before.grouping !== groupingOf(list) || fresh.length > shown.length * MOSTLY_NEW) {
    for (const { el } of shown) run(el, { opacity: [0, 1] }, DUR.medium)
    fadeOut(list, seen, keys, DUR.medium)
    return
  }
  for (const box of now) {
    const { el, key, left, top } = box
    const old = before.boxes.get(key)
    if (!inView(box) && !(old && inView(old))) continue
    if (!old) {
      run(el, { opacity: [0, 1] }, DUR.medium, NEW_DELAY)
      continue
    }
    const [x, y] = [old.left - left, old.top - top]
    if (Math.abs(x) < 1 && Math.abs(y) < 1 && old.opacity === 1) continue
    run(el, { transform: [`translate(${x}px, ${y}px)`, 'none'], opacity: [old.opacity, 1] }, DUR.slide)
  }
  const kept = new Set(now.map((box) => box.key))
  fadeOut(list, seen.filter((box) => !kept.has(box.key)), keys, DUR.fast)
}

/**
 * Makes the change, and slides the list's items to where it puts them. Only for a press: not for
 * typing, data that arrives, Back, or another view of the same items.
 */
export function slideTo(list: HTMLElement | null, change: () => void): void {
  const before = list && !waiting.has(list) ? look(list) : null
  if (!list || !before) {
    change()
    return
  }
  // Or the browser keeps one of the covers in its place and scrolls the page after it.
  list.style.overflowAnchor = 'none'
  waiting.add(list)
  try {
    change()
  } finally {
    // The change of the whole press, and before the browser draws it.
    queueMicrotask(() => {
      flushSync(() => {})
      waiting.delete(list)
      settle(list, before)
      requestAnimationFrame(() =>
        requestAnimationFrame(() => {
          list.style.overflowAnchor = ''
        }),
      )
    })
  }
}
