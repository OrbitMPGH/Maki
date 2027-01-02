import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type FocusEvent,
  type KeyboardEvent,
  type MouseEvent,
  type RefObject,
} from 'react'
import { pageReadable } from './pageEdges'
import { pageScrollTop, scrollPageTo } from './pageScroll'

export type ListKey = string | number
/** What a row is in the list: the picked one, or the one Tab lands on while none is picked. */
export type ListRowState = 'picked' | 'stop' | undefined

/** What the list needs of the panel that shows the picked row (`DetailPane` gives it as its ref). */
export interface ListPane<K extends ListKey = ListKey> {
  /** It stands beside the list, so it can follow the arrow keys. */
  readonly beside: boolean
  /** Runs the main action for this row, or puts the focus on it when it deletes or overwrites. */
  enter: (key: K) => void
  /** Goes on with `go`, after asking when typed text would be lost. */
  leave: (go: () => void) => void
}

export interface ListKeysOptions<K extends ListKey> {
  /** The rows on screen, in order. */
  keys: readonly K[]
  /** The row whose details are open. It may be on another page. */
  picked: K | null
  onPick: (key: K) => void
  /** Past the last row (1) or before the first (-1): turn the page. False when there is none. */
  onEdge?: (by: 1 | -1) => boolean | void
  /** The rows still belong to the page before (`isPlaceholderData`). */
  stale?: boolean
  pane?: RefObject<ListPane<K> | null>
}

/** Parts of a row that a press is meant for, not for the row. */
const CONTROLS =
  'a[href], button, input, select, textarea, label, summary, [role="button"], [role="checkbox"], [role="switch"], [role="menuitem"], [contenteditable="true"]'
/** Where the arrow keys already mean something. */
const KEEPS_ARROWS =
  'input:not([type="checkbox"]), textarea, select, [contenteditable="true"], [aria-expanded="true"][aria-haspopup], [role="menu"], [role="listbox"], [role="combobox"], [role="tablist"], [role="radiogroup"], [role="slider"]'
const ROW = '[data-list-row]'
/** The panel loads a row once the pick has stood still this long. A held key also ends with its keyup. */
const SETTLE = 200
const SETTLE_HELD = 600

/** The attributes of a row, for the element that is the row. Its parts keep their own. */
export const listRow = (key: ListKey, state: ListRowState) => ({
  'data-list-row': String(key),
  'data-picked': state === 'picked' || undefined,
  'aria-current': state === 'picked' ? ('true' as const) : undefined,
  tabIndex: state ? 0 : -1,
})

/** Scrolls the page until the row can be read, with a row's height to spare on the side it came from. */
function reveal(row: HTMLElement) {
  const { top, bottom } = pageReadable(row)
  const box = row.getBoundingClientRect()
  const spare = Math.min(box.height, (bottom - top - box.height) / 2)
  if (box.top < top + spare) scrollPageTo(pageScrollTop() + box.top - top - spare)
  else if (box.bottom > bottom - spare) scrollPageTo(pageScrollTop() + box.bottom - bottom + spare)
}

const sameRows = <K,>(a: readonly K[], b: readonly K[]) =>
  a === b || (a.length === b.length && a.every((key, i) => key === b[i]))

/**
 * Walks a list with the arrow keys while its details stand in a `DetailPane`. The list is one tab stop:
 * Up, Down, Home and End move the pick, Enter runs the picked row's main action, and a press anywhere on a
 * row picks it. Checkboxes, buttons and links in a row keep Tab, Space and Enter.
 *
 * While the panel would lie over the list as a drawer, the arrows only move the focus and Enter opens it.
 */
export function useListKeys<K extends ListKey>({ keys, picked, onPick, onEdge, stale = false, pane }: ListKeysOptions<K>) {
  const list = useRef<HTMLElement | null>(null)
  /** Where the pick or the focus last was, so a list that changes under it knows the place. */
  const [place, setPlace] = useState<{ key: K | null; index: number }>({ key: null, index: 0 })
  const [rows, setRows] = useState(keys)

  const pickedAt = picked === null ? -1 : keys.indexOf(picked)
  let at = pickedAt >= 0 ? pickedAt : place.key === null ? -1 : keys.indexOf(place.key)
  if (at < 0) {
    // Its row is gone. On another page that is the first one, otherwise the one that took its place.
    const turned = !sameRows(rows, keys) && !rows.some((key) => keys.includes(key))
    at = turned || place.key === null ? 0 : Math.min(place.index, keys.length - 1)
  }
  if (!sameRows(rows, keys)) setRows(keys)
  const stop: K | null = keys[at] ?? null
  if (stop !== null && (stop !== place.key || at !== place.index)) setPlace({ key: stop, index: at })

  // The pick runs ahead of what is loaded while a key is held.
  const [holding, setHolding] = useState(false)
  const [settledKey, setSettledKey] = useState(picked)
  if (!holding && settledKey !== picked) setSettledKey(picked)
  const pace = useRef<{ last: number; held: boolean; timer?: number }>({ last: -Infinity, held: false })
  useEffect(() => {
    const { current } = pace
    return () => window.clearTimeout(current.timer)
  }, [])

  const latest = useRef({ keys, picked, pickedAt, at, stop, onPick, onEdge, stale, pane })
  useLayoutEffect(() => {
    latest.current = { keys, picked, pickedAt, at, stop, onPick, onEdge, stale, pane }
  })
  /** The next page was asked for: its first or last row is the next pick. */
  const turning = useRef<{ by: 1 | -1; from: readonly K[]; focus: boolean; open: boolean } | null>(null)
  /** The element of the list that has the focus. React sends no blur when it takes that one out. */
  const focused = useRef<HTMLElement | null>(null)
  /** The row to bring into view once the change it came with is on the page. */
  const toReveal = useRef<K | null>(null)

  const rowOf = useCallback(
    (key: K) => list.current?.querySelector<HTMLElement>(`[data-list-row="${CSS.escape(String(key))}"]`) ?? null,
    [],
  )
  const keyOf = useCallback((row: Element) => {
    const name = row.getAttribute('data-list-row')
    return latest.current.keys.find((key) => String(key) === name) ?? null
  }, [])

  const focus = useCallback(() => {
    const { stop } = latest.current
    const row = stop === null ? null : rowOf(stop)
    const el = row ?? list.current
    if (!el) return
    if (!row && !el.hasAttribute('tabindex')) el.tabIndex = -1
    el.focus({ preventScroll: true })
    if (row) reveal(row)
  }, [rowOf])

  /** Makes this row the pick, unless typed text in the panel is kept. */
  const pick = useCallback(
    (
      key: K,
      { quick = false, focus = true, follow = true, asked = false }: { quick?: boolean; focus?: boolean; follow?: boolean; asked?: boolean },
    ) => {
      const go = () => {
        turning.current = null
        const row = rowOf(key)
        if (focus) row?.focus({ preventScroll: true })
        if (key === latest.current.picked) {
          if (row && follow) reveal(row)
          return
        }
        if (follow) toReveal.current = key
        const { current } = pace
        window.clearTimeout(current.timer)
        setHolding(quick)
        if (quick) current.timer = window.setTimeout(() => setHolding(false), current.held ? SETTLE_HELD : SETTLE)
        setPlace({ key, index: latest.current.keys.indexOf(key) })
        latest.current.onPick(key)
      }
      const open = latest.current.pane?.current
      if (open && !asked && latest.current.picked !== null && key !== latest.current.picked) open.leave(go)
      else go()
    },
    [rowOf],
  )

  const turn = useCallback((by: 1 | -1, focus: boolean) => {
    const { keys, picked, onEdge, stale } = latest.current
    if (!onEdge || stale) return
    const go = () => {
      turning.current = { by, from: keys, focus, open: picked !== null }
      if (onEdge(by) === false) turning.current = null
    }
    const open = latest.current.pane?.current
    if (open && picked !== null) open.leave(go)
    else go()
  }, [])

  /** The row this many on from where the list is, also when the picked row is no longer in it. */
  const from = useCallback((start: number, by: 1 | -1) => {
    const { picked, pickedAt, at } = latest.current
    const gone = picked !== null && pickedAt < 0 && start === at
    return gone && by === 1 ? start : start + by
  }, [])

  /** The panel's own previous and next. The focus stays on its button. */
  const step = useCallback(
    (by: 1 | -1) => {
      const { keys, at } = latest.current
      const next = keys[from(at, by)]
      const now = performance.now()
      const quick = now - pace.current.last < SETTLE
      Object.assign(pace.current, { last: now, held: false })
      if (next === undefined) turn(by, false)
      else pick(next, { quick, focus: false })
    },
    [from, pick, turn],
  )

  const onKeyDown = useCallback(
    (event: KeyboardEvent<HTMLElement>) => {
      const target = event.target as HTMLElement
      if (event.defaultPrevented || event.nativeEvent.isComposing || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return
      // A menu opened from a row stands elsewhere in the page, but its keys come through here.
      if (!list.current?.contains(target)) return
      const { keys, picked, at, pane } = latest.current
      const row = target.closest<HTMLElement>(ROW)

      if (event.key === 'Enter') {
        if (!row || target !== row || event.repeat) return
        const key = keyOf(row)
        if (key === null) return
        event.preventDefault()
        if (key !== picked) pick(key, {})
        else pane?.current?.enter(key)
        return
      }

      const by = event.key === 'ArrowDown' ? 1 : event.key === 'ArrowUp' ? -1 : 0
      const end = event.key === 'Home' ? 0 : event.key === 'End' ? keys.length - 1 : null
      if ((by === 0 && end === null) || keys.length === 0 || target.closest(KEEPS_ARROWS)) return
      event.preventDefault()
      const now = performance.now()
      const quick = event.repeat || now - pace.current.last < SETTLE
      Object.assign(pace.current, { last: now, held: event.repeat })
      if (turning.current && event.repeat) return

      const own = row && keyOf(row)
      const start = own === null || own === undefined ? at : keys.indexOf(own)
      const next = keys[end ?? from(start, by as 1 | -1)]
      if (next === undefined) return turn(by as 1 | -1, true)
      if (pane?.current && !pane.current.beside) {
        // The panel would cover the list, so nothing opens until Enter.
        turning.current = null
        setPlace({ key: next, index: keys.indexOf(next) })
        const el = rowOf(next)
        el?.focus({ preventScroll: true })
        if (el) reveal(el)
        return
      }
      pick(next, { quick })
    },
    [from, keyOf, pick, rowOf, turn],
  )

  const onKeyUp = useCallback(() => {
    if (!pace.current.held) return
    pace.current.held = false
    window.clearTimeout(pace.current.timer)
    setHolding(false)
  }, [])

  const onClick = useCallback(
    (event: MouseEvent<HTMLElement>) => {
      const target = event.target as Element
      if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return
      if (!list.current?.contains(target)) return
      const row = target.closest(ROW)
      const control = target.closest(CONTROLS)
      if (!row || (control && row.contains(control) && control !== row)) return
      // Letting go after marking text in the row.
      const marked = window.getSelection()
      if (marked && !marked.isCollapsed && marked.containsNode(row, true)) return
      const key = keyOf(row)
      if (key !== null) pick(key, { follow: false })
    },
    [keyOf, pick],
  )

  const onFocus = useCallback(
    (event: FocusEvent<HTMLElement>) => {
      const target = event.target
      if (!list.current?.contains(target)) return
      focused.current = target
      if (latest.current.picked !== null || !target.matches(ROW)) return
      const key = keyOf(target)
      if (key !== null) setPlace({ key, index: latest.current.keys.indexOf(key) })
    },
    [keyOf],
  )

  useLayoutEffect(() => {
    // Taken out of the list with the focus on it, which then falls to the page itself.
    const lost = focused.current !== null && !focused.current.isConnected && document.activeElement === document.body
    const turned = turning.current
    if (turned && !stale && keys.length > 0 && !sameRows(keys, turned.from)) {
      turning.current = null
      const key = keys[turned.by === 1 ? 0 : keys.length - 1]
      // Closed while the page was loading, it stays closed.
      const closed = turned.open && picked === null
      if (closed || (pane?.current && !pane.current.beside && turned.focus)) {
        setPlace({ key, index: keys.indexOf(key) })
        if (turned.focus) rowOf(key)?.focus({ preventScroll: true })
      } else pick(key, { focus: turned.focus, asked: true })
      return
    }
    if (lost && keys.length > 0 && !turned) focus()
  }, [keys, picked, stale, pane, focus, pick, rowOf])

  useLayoutEffect(() => {
    const key = toReveal.current
    if (key === null || key !== picked) return
    toReveal.current = null
    const row = rowOf(key)
    if (row) reveal(row)
  })

  const onBlur = useCallback(() => {
    focused.current = null
  }, [])
  const ref = useCallback((el: HTMLElement | null) => {
    list.current = el
    if (!el) focused.current = null
  }, [])

  return {
    /** For the element around the rows: a table body, or a list of groups. */
    listProps: { ref, onKeyDown, onKeyUp, onClick, onFocus, onBlur },
    /** What `listRow` takes. A row that gets it as a prop draws again only when it changes. */
    rowState: (key: K): ListRowState => (key === picked ? 'picked' : key === stop ? 'stop' : undefined),
    /** The pick, once it stands still. Load this one, and show the panel as loading until it is `picked`. */
    settled: holding ? settledKey : picked,
    step,
    /** Puts the focus on the picked row, or where it was. On the list when it has no rows. */
    focus,
  }
}
