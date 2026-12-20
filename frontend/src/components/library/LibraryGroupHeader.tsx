import { startTransition, useEffect, useState, type CSSProperties, type ReactNode } from 'react'
import { VisuallyHidden } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { IconChevronDown } from '../../lib/icons'
import { useLabel } from '../../i18n-context'
import { formatNumber } from '../../format'
import { useWindowedRows } from '../ui/useWindowedRows'
import type { LibraryGroup } from './libraryGroups'

export function LibraryGroupHeader({ group, collapsed, onToggle, asRow }:  { group: LibraryGroup; collapsed: boolean; onToggle: () => void; asRow?: boolean }) {
  const renderLabel = useLabel()
  const count = group.items.length
  const shown = formatNumber(count)
  const button = (
    <button type="button" className="library-group-header" aria-expanded={!collapsed} onClick={onToggle} style={{ '--group-color': group.color } as CSSProperties}>
      <IconChevronDown size={16} className="library-group-chevron" data-collapsed={collapsed || undefined} aria-hidden />
      {group.Icon ? (<group.Icon size={16} className="library-group-icon" aria-hidden />) : (<span className="library-group-dot" aria-hidden />)}
      <span className="library-group-name">{renderLabel(group.label)}</span>
      <span className="library-group-count tnum"><span aria-hidden>{shown}</span><VisuallyHidden>{plural(count, { one: '# series', other: '# series' })}</VisuallyHidden></span>
    </button>
  )
  return asRow ? (<div role="row" className="library-group library-group-row"> <div role="cell">{button}</div> </div>) : (<div className="library-group">{button}</div>)
}
const INITIAL_UNWINDOWED_ITEMS = 28

export function WindowedItems<T>({ items, enabled, children }:  { items: readonly T[]; enabled: boolean; children: (slice: T[], innerRef: (el: HTMLDivElement | null) => void) => ReactNode }) {
  const windowed = useWindowedRows(items.length, enabled)
  const [expanded, setExpanded] = useState(enabled || items.length <= INITIAL_UNWINDOWED_ITEMS)
  useEffect(() => {
    if (expanded || enabled || items.length <= INITIAL_UNWINDOWED_ITEMS) return
    let raf2 = 0
    const raf1 = requestAnimationFrame(() => { raf2 = requestAnimationFrame(() => startTransition(() => setExpanded(true))) })
    return () => { cancelAnimationFrame(raf1); cancelAnimationFrame(raf2) }
  }, [expanded, enabled, items.length])
  const slice = enabled ? items.slice(windowed.start, windowed.end) : expanded ? items.slice() : items.slice(0, INITIAL_UNWINDOWED_ITEMS)
  return <div ref={windowed.outerRef} style={{ paddingTop: windowed.padTop, paddingBottom: windowed.padBottom }}>{children(slice, windowed.innerRef)}</div>
}
