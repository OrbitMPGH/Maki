import { Component, type ReactNode, type RefObject } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { isFresh, markOf, marksPending, type ReflowMark } from '../../lib/reflow'

interface ReflowProps {
  /** The element that holds the items, at any depth. */
  within: RefObject<HTMLElement | null>
  kind: 'card' | 'row'
  /**
   * For a list that changes by itself while you watch, such as the queue: the ids in their order.
   * Every change of it moves then, not only the user's.
   */
  order?: string
  children: ReactNode
}

interface Box {
  el: HTMLElement
  left: number
  top: number
  width: number
  height: number
}

interface Before {
  /** Every item's id, in order. */
  ids: string[]
  /** The boxes of those near the screen. */
  boxes: Map<string, Box>
  /** Cell widths of the table rows that may leave: out of the table they would lose them. */
  cells: Map<string, number[]>
  parents: Map<string, Node | null>
  followers: Box[]
  height: number
  focused: string | null
}

/** More than this at once fades and closes the gap without sliding. */
const BULK = 12
/** What came back fades in once its neighbours are on their way. */
const NEW_DELAY = DUR.fast / 2
const TINT_MS = DUR.highlight * 1000

const itemsOf = (root: HTMLElement) => [...root.querySelectorAll<HTMLElement>('[data-reflow]')]

function boxOf(el: HTMLElement): Box {
  const { left, top, width, height } = el.getBoundingClientRect()
  return { el, left, top, width, height }
}

const near = (box: Box) => box.top < innerHeight * 1.5 && box.top + box.height > -innerHeight / 2

/** The boxes near the screen, without reading a long list from end to end: items run down the page. */
function boxesNear(items: HTMLElement[]): Box[] {
  let low = 0
  let high = items.length
  while (low < high) {
    const middle = (low + high) >> 1
    if (items[middle].getBoundingClientRect().bottom < -innerHeight / 2) low = middle + 1
    else high = middle
  }
  const found: Box[] = []
  for (let index = low; index < items.length; index++) {
    const box = boxOf(items[index])
    if (box.top > innerHeight * 1.5) break
    found.push(box)
  }
  return found
}

/** What comes after the list on the page, and so moves when its height changes. */
function followersOf(root: HTMLElement): Box[] {
  const found: Box[] = []
  for (let node: HTMLElement | null = root; node && !node.matches('main, [role="dialog"], body'); node = node.parentElement) {
    for (let next = node.nextElementSibling; next; next = next.nextElementSibling) {
      if (!(next instanceof HTMLElement)) continue
      const box = boxOf(next)
      if (box.top > innerHeight * 1.5) break
      if (box.height > 0 && near(box)) found.push(box)
    }
  }
  return found
}

/** The headings before the list, nearest first. */
function headingsBefore(root: HTMLElement): HTMLElement[] {
  const page = root.closest('main, [role="dialog"]') ?? document.body
  return [...page.querySelectorAll<HTMLElement>('h1, h2, h3, h4, h5, h6, [role="heading"]')]
    .filter((heading) => heading.compareDocumentPosition(root) & Node.DOCUMENT_POSITION_FOLLOWING)
    .reverse()
}

function focusHeading(headings: HTMLElement[]) {
  const heading = headings.find((candidate) => candidate.isConnected)
  if (!heading) return
  if (!heading.hasAttribute('tabindex')) heading.tabIndex = -1
  heading.focus({ preventScroll: true })
}

function focusItem(item: HTMLElement) {
  const control =
    item.querySelector<HTMLElement>('[data-reflow-focus]') ??
    (item.matches('a[href], button') ? item : item.querySelector<HTMLElement>('a[href], button:not(:disabled), [tabindex="0"]'))
  control?.focus({ preventScroll: true })
}

/** Nothing has the focus: it was on what left, or on a menu or window that gave it back to that. */
const focusLost = () => document.activeElement === null || document.activeElement === document.body

/**
 * Reflow (movement 8) for a list, grid or rail whose items carry `data-reflow="<kind>:<id>"`. What the
 * user removes (`willLeave`) fades where it was, then its neighbours slide into the gap; what they
 * bring back (`willReturn`) opens the gap again and is pointed at. React drops a removed item at once,
 * and this keeps only its element for the fade: out of reach of pointer, focus and screen readers.
 *
 * Renders nothing of its own. Give the control that should get the focus when the item before it goes
 * `data-reflow-focus`; without one it is the item's first.
 */
export class Reflow extends Component<ReflowProps> {
  private readonly moves = new Map<HTMLElement, Animation>()
  private readonly ghosts = new Map<string, { el: HTMLElement; fade: Animation }>()
  /** Each list answers a mark once, or a filter within its time would pass for the user's change. */
  private readonly used = new WeakSet<ReflowMark>()
  /** Removed here on a mark: back without one means the server refused. */
  private readonly out = new Map<string, ReflowMark>()
  private readonly tinted = new Map<HTMLElement, number>()
  private pinned: { el: HTMLElement; undo: () => void; timer: number } | null = null
  private anchored: (() => void) | null = null
  private focusTimer = 0

  override getSnapshotBeforeUpdate(previous: ReflowProps): Before | null {
    const root = this.props.within.current
    const live = this.props.order !== undefined && previous.order !== undefined && this.props.order !== previous.order
    for (const [id, found] of this.out) if (!isFresh(found)) this.out.delete(id)
    if (!root || !(live || this.out.size > 0 || marksPending())) return null
    // On a page kept in memory behind another one there is nothing to see, and the focus is elsewhere.
    if (root.getClientRects().length === 0) return null

    const items = itemsOf(root)
    const ids = items.map((item) => item.dataset.reflow!)
    const may = (id: string) => live || this.markFor(id, 'leave') !== undefined
    if (!live && this.out.size === 0 && !marksPending('return') && !ids.some(may)) return null

    const before: Before = {
      ids,
      boxes: new Map(),
      cells: new Map(),
      parents: new Map(),
      followers: [],
      height: 0,
      focused: document.activeElement?.closest<HTMLElement>('[data-reflow]')?.dataset.reflow ?? null,
    }
    if (reduceMotion()) return before
    const outer = boxOf(root)
    if (!near(outer)) return before
    before.height = outer.height
    for (const box of boxesNear(items)) {
      const id = box.el.dataset.reflow!
      before.boxes.set(id, box)
      if (!may(id)) continue
      before.parents.set(id, box.el.parentNode)
      // On a phone some tables stack their rows, which then keep their layout on their own.
      if (box.el instanceof HTMLTableRowElement && getComputedStyle(box.el).display === 'table-row') {
        before.cells.set(id, [...box.el.cells].map((cell) => cell.getBoundingClientRect().width))
      }
    }
    before.followers = followersOf(root)
    return before
  }

  override componentDidUpdate(previous: ReflowProps, _state: unknown, before: Before | null) {
    const root = this.props.within.current
    if (!before || !root) return
    const live = this.props.order !== undefined && previous.order !== undefined && this.props.order !== previous.order
    const items = itemsOf(root)
    const now = new Map(items.map((item) => [item.dataset.reflow!, item]))
    const had = new Set(before.ids)

    const left = before.ids.filter((id) => !now.has(id) && (live || this.markFor(id, 'leave')))
    const back = [...now.keys()].filter((id) => !had.has(id) && (live || this.out.has(id) || this.markFor(id, 'return')))
    if (left.length === 0 && back.length === 0 && !live) return

    // What a list that shows only so many fills up with, once something has left it.
    const last = [...now.keys()].findLastIndex((id) => had.has(id))
    const fill = left.length > 0 && !live ? [...now.keys()].slice(last + 1).filter((id) => !had.has(id) && !back.includes(id)) : []

    const tint: string[] = []
    const removed: string[] = []
    for (const id of left) {
      const found = this.markFor(id, 'leave')
      if (!found) continue
      this.used.add(found)
      this.out.set(id, found)
      removed.push(id)
    }
    for (const id of back) {
      const found = this.markFor(id, 'return')
      this.out.delete(id)
      if (!found) continue
      this.used.add(found)
      if (found.tint) tint.push(id)
    }

    if (!reduceMotion() && before.boxes.size > 0) this.move(root, before, now, left, back, fill)
    for (const id of tint) this.point(now.get(id)!)
    if (before.focused && left.includes(before.focused)) this.keepFocus(root, before, left, before.focused)
    else if (removed.length > 0) this.keepFocus(root, before, left, removed[0])
  }

  override componentWillUnmount() {
    const root = this.props.within.current
    const waiting = this.focusTimer > 0
    clearTimeout(this.focusTimer)
    if (this.pinned) clearTimeout(this.pinned.timer)
    this.pinned?.undo()
    for (const timer of this.tinted.values()) clearTimeout(timer)
    for (const run of this.moves.values()) run.cancel()
    for (const id of [...this.ghosts.keys()]) this.drop(id)
    // The last item takes the whole list with it, and any menu it was removed from closes after that.
    const last = () => marksPending('leave') && itemsOf(root!).some((item) => this.markFor(item.dataset.reflow!, 'leave'))
    if (!root || !(waiting || last())) return
    const headings = headingsBefore(root)
    setTimeout(() => {
      if (focusLost()) focusHeading(headings)
    }, pacedMs(DUR.fast) + 50)
  }

  override render() {
    return this.props.children
  }

  private markFor(id: string, kind: ReflowMark['kind']): ReflowMark | undefined {
    const found = markOf(id)
    return found?.kind === kind && !this.used.has(found) ? found : undefined
  }

  private move(root: HTMLElement, before: Before, now: Map<string, HTMLElement>, left: string[], back: string[], fill: string[]) {
    const slides = left.length <= BULK && back.length <= BULK
    const row = this.props.kind === 'row'
    const leaving = left.filter((id) => before.boxes.has(id))

    // Everything is where it will be, before anything is read. The boxes before hold where it was seen.
    for (const run of this.moves.values()) run.cancel()
    this.moves.clear()
    const faded = new Map<string, string>()
    for (const id of back) {
      const ghost = this.ghosts.get(id)
      if (!ghost) continue
      faded.set(id, getComputedStyle(ghost.el).opacity)
      this.drop(id)
    }
    if (leaving.length > 0) {
      this.anchor(root)
      if (slides) this.pin(root, before.height)
    }
    const rtl = row && getComputedStyle(root).direction === 'rtl'
    const placed = leaving.map((id) => {
      const box = before.boxes.get(id)!
      this.place(root, id, box, before)
      return { id, box }
    })

    const ghostBoxes = placed.map(({ box }) => boxOf(box.el))
    const boxes = new Map<string, Box>()
    if (slides || back.length > 0) {
      for (const box of boxesNear([...now.values()])) boxes.set(box.el.dataset.reflow!, box)
    }
    const followers = !slides ? [] : before.followers.filter((old) => old.el.isConnected).map((old) => ({ old, box: boxOf(old.el) }))

    placed.forEach(({ id, box }, index) => {
      const { el } = box
      const at = ghostBoxes[index]
      el.style.left = `${box.left - at.left}px`
      el.style.top = `${box.top - at.top}px`
      const fade = el.animate(
        row
          ? { opacity: [1, 0], translate: ['0px', `${rtl ? 10 : -10}px`] }
          : { opacity: [1, 0], scale: ['1', '0.97'] },
        { duration: pacedMs(DUR.fast), easing: EASE_MOVE_CSS, fill: 'forwards' },
      )
      this.ghosts.set(id, { el, fade })
      fade.onfinish = () => this.drop(id)
    })

    if (slides) {
      // Neighbours wait for what goes to have gone; what comes back needs its place at once.
      const delay = leaving.length > 0 ? pacedMs(DUR.fast) : 0
      for (const [id, box] of boxes) {
        const old = before.boxes.get(id)
        if (old) this.slide(old, box, delay)
      }
      for (const { old, box } of followers) this.slide(old, box, delay)
    }
    for (const id of back) {
      const el = boxes.get(id)?.el
      if (!el) continue
      this.run(el, { opacity: [faded.get(id) ?? '0', '1'] }, pacedMs(DUR.medium), pacedMs(NEW_DELAY))
    }
    for (const id of slides ? fill : []) {
      const el = boxes.get(id)?.el
      if (el) this.run(el, { opacity: ['0', '1'] }, pacedMs(DUR.medium), pacedMs(DUR.fast + NEW_DELAY))
    }
  }

  private slide(old: Box, box: Box, delay: number) {
    const x = old.left - box.left
    const y = old.top - box.top
    if (Math.abs(x) < 1 && Math.abs(y) < 1) return
    // A card that goes to another line of the grid would fly across the whole width, over its neighbours.
    const wraps = this.props.kind === 'card' && Math.abs(x) >= 1 && Math.abs(y) >= 1
    if (wraps || Math.abs(y) > innerHeight / 2) this.run(box.el, { opacity: ['0', '1'] }, pacedMs(DUR.medium), delay)
    else this.run(box.el, { translate: [`${x}px ${y}px`, '0px 0px'] }, pacedMs(DUR.slide), delay)
  }

  private run(el: HTMLElement, frames: PropertyIndexedKeyframes, duration: number, delay: number) {
    const animation = el.animate(frames, { duration, delay, easing: EASE_MOVE_CSS, fill: 'backwards' })
    this.moves.set(el, animation)
    animation.onfinish = () => {
      if (this.moves.get(el) === animation) this.moves.delete(el)
    }
  }

  /** Puts a removed item's element back for its fade, out of the flow and out of reach. */
  private place(root: HTMLElement, id: string, box: Box, before: Before) {
    const { el } = box
    this.drop(id)
    el.removeAttribute('data-reflow')
    el.inert = true
    el.setAttribute('aria-hidden', 'true')
    Object.assign(el.style, {
      position: 'absolute',
      top: '0',
      left: '0',
      right: 'auto',
      bottom: 'auto',
      width: `${box.width}px`,
      height: `${box.height}px`,
      margin: '0',
      boxSizing: 'border-box',
      pointerEvents: 'none',
      transition: 'none',
    })
    const cells = before.cells.get(id)
    if (cells && el instanceof HTMLTableRowElement) {
      Object.assign(el.style, { display: 'table', tableLayout: 'fixed', borderCollapse: 'collapse' })
      cells.forEach((width, index) => {
        Object.assign(el.cells[index].style, { width: `${width}px`, boxSizing: 'border-box' })
      })
    }
    const parent = before.parents.get(id)
    ;(parent?.isConnected ? parent : root).appendChild(el)
  }

  private drop(id: string) {
    const ghost = this.ghosts.get(id)
    if (!ghost) return
    this.ghosts.delete(id)
    ghost.fade.onfinish = null
    ghost.fade.cancel()
    ghost.el.remove()
    if (this.ghosts.size > 0) return
    this.anchored?.()
    this.anchored = null
  }

  /** What leaves is placed against the list, so it scrolls with it and is cut off where it is. */
  private anchor(root: HTMLElement) {
    if (this.anchored || getComputedStyle(root).position !== 'static') return
    const { position } = root.style
    root.style.position = 'relative'
    this.anchored = () => {
      root.style.position = position
    }
  }

  /** The list keeps its height until what goes has gone, then what is below it slides up as well. */
  private pin(root: HTMLElement, height: number) {
    const table = root.closest<HTMLElement>('table')
    const el = table?.parentElement ?? root
    if (this.pinned) clearTimeout(this.pinned.timer)
    else {
      const { minHeight, alignContent, boxSizing } = el.style
      // The list's box, not its parent's: a table's wrapper holds the header row too.
      const total = table ? el.getBoundingClientRect().height + (height - root.getBoundingClientRect().height) : height
      Object.assign(el.style, { minHeight: `${total}px`, alignContent: 'start', boxSizing: 'border-box' })
      this.pinned = {
        el,
        timer: 0,
        undo: () => Object.assign(el.style, { minHeight, alignContent, boxSizing }),
      }
    }
    this.pinned.timer = window.setTimeout(() => {
      const { pinned } = this
      this.pinned = null
      if (!pinned) return
      const olds = pinned.el.isConnected ? followersOf(root) : []
      pinned.undo()
      const boxes = olds.map((old) => boxOf(old.el))
      olds.forEach((old, index) => this.slide(old, boxes[index], 0))
    }, pacedMs(DUR.fast))
  }

  private point(el: HTMLElement) {
    clearTimeout(this.tinted.get(el))
    el.setAttribute('data-reflow-back', this.props.kind)
    this.tinted.set(
      el,
      window.setTimeout(() => {
        this.tinted.delete(el)
        el.removeAttribute('data-reflow-back')
      }, TINT_MS),
    )
  }

  /** To the next item, the one before when it was the last, or the heading when none is left. */
  private keepFocus(root: HTMLElement, before: Before, left: string[], from: string) {
    const gone = new Set(left)
    const at = before.ids.indexOf(from)
    const order = [...before.ids.slice(at + 1), ...before.ids.slice(0, at).reverse()].filter((id) => !gone.has(id))
    const headings = headingsBefore(root)
    const move = () => {
      const items = new Map(itemsOf(root).map((item) => [item.dataset.reflow!, item]))
      const next = order.find((id) => items.has(id) && items.get(id)!.querySelector('a[href], button, [data-reflow-focus]'))
      if (next) focusItem(items.get(next)!)
      else focusHeading(headings)
    }
    if (from === before.focused && focusLost()) move()
    clearTimeout(this.focusTimer)
    // A menu or window it was removed from hands the focus back only once it has closed.
    this.focusTimer = window.setTimeout(() => {
      this.focusTimer = 0
      if (focusLost() && !document.querySelector('[role="dialog"]')) move()
    }, pacedMs(DUR.fast) + 50)
  }
}
