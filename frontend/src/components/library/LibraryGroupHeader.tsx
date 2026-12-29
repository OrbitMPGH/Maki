import { startTransition, useCallback, useEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { VisuallyHidden } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { IconChevronDown } from '../../lib/icons'
import { useLabel } from '../../i18n-context'
import { formatNumber } from '../../format'
import { Reflow } from '../ui/Reflow'
import { useWindowedRows } from '../ui/useWindowedRows'
import type { LibraryGroup } from './libraryGroups'

/**
 * A group's full-width header: its mark, name and count. The whole row is the button that folds
 * the group away or opens it again.
 */
export function LibraryGroupHeader({
  group,
  collapsed,
  onToggle,
  asRow,
  rowIndex,
}: {
  group: LibraryGroup
  collapsed: boolean
  onToggle: () => void
  /** Inside the table, the header is a row of its own. */
  asRow?: boolean
  rowIndex?: number
}) {
  const renderLabel = useLabel()
  const count = group.items.length
  const shown = formatNumber(count)
  const button = (
    <button
      type="button"
      className="library-group-header"
      aria-expanded={!collapsed}
      onClick={onToggle}
      style={{ '--group-color': group.color } as CSSProperties}
    >
      <IconChevronDown size={16} className="library-group-chevron" data-collapsed={collapsed || undefined} aria-hidden />
      {group.Icon ? (
        <group.Icon size={16} className="library-group-icon" aria-hidden />
      ) : (
        <span className="library-group-dot" aria-hidden />
      )}
      <span className="library-group-name">{renderLabel(group.label)}</span>
      <span className="library-group-count">
        <span aria-hidden>{shown}</span>
        <VisuallyHidden>{plural(count, { one: '# series', other: '# series' })}</VisuallyHidden>
      </span>
    </button>
  )
  return asRow ? (
    <div role="row" aria-rowindex={rowIndex} className="library-group library-group-row" data-slide={group.key}>
      <div role="cell">{button}</div>
    </div>
  ) : (
    <div className="library-group" data-slide={group.key}>{button}</div>
  )
}

/** Rows of a list or table that fill the window, and the fewest a grid starts with. */
const INITIAL_UNWINDOWED_ITEMS = 28

/**
 * One run of items rendered through the windowing hook. Each group gets its own, so a collapsed
 * group costs nothing and a long one only mounts what is on screen.
 *
 * When full windowing is off (below `WINDOW_MIN_ITEMS`, preserving browser Ctrl+F), the first frame still
 * mounts only the above-the-fold rows so initial commit/layout stay fast and visible covers do
 * not queue behind dozens of off-screen images; the rest mount two frames later in a transition.
 */
export function WindowedItems<T>({
  items,
  enabled,
  inView = 0,
  upTo = 0,
  reflow = 'card',
  children,
}: {
  items: readonly T[]
  enabled: boolean
  /** How many items fill the window, so none of those wait for the second batch. */
  inView?: number
  /** How many come before the place a switch of the view has to keep, so that place is there at once. */
  upTo?: number
  /** How an item the user removes leaves, for items that carry `data-reflow`. */
  reflow?: 'card' | 'row'
  /** `start` is the slice's place in `items`. */
  children: (slice: T[], innerRef: (el: HTMLDivElement | null) => void, start: number) => ReactNode
}) {
  const windowed = useWindowedRows(items.length, enabled, inView || undefined)
  const fill = Math.max(INITIAL_UNWINDOWED_ITEMS, inView)
  const initial = upTo > 0 ? upTo + fill : fill
  const [expanded, setExpanded] = useState(enabled || items.length <= initial)
  useEffect(() => {
    if (expanded || enabled || items.length <= initial) return
    let raf2 = 0
    const raf1 = requestAnimationFrame(() => {
      raf2 = requestAnimationFrame(() => startTransition(() => setExpanded(true)))
    })
    return () => {
      cancelAnimationFrame(raf1)
      cancelAnimationFrame(raf2)
    }
  }, [expanded, enabled, items.length, initial])
  const slice = enabled
    ? items.slice(windowed.start, windowed.end)
    : expanded
      ? items.slice()
      : items.slice(0, initial)
  const outer = useRef<HTMLDivElement | null>(null)
  const { outerRef } = windowed
  const setOuter = useCallback(
    (el: HTMLDivElement | null) => {
      outer.current = el
      outerRef(el)
    },
    [outerRef],
  )
  return (
    <div
      ref={setOuter}
      // More rows are coming, which will push down what is below (the scroll restore in LibraryPage waits).
      data-filling={!enabled && !expanded ? '' : undefined}
      style={{ paddingTop: windowed.padTop, paddingBottom: windowed.padBottom }}
    >
      <Reflow within={outer} kind={reflow}>
        {children(slice, windowed.innerRef, enabled ? windowed.start : 0)}
      </Reflow>
    </div>
  )
}
