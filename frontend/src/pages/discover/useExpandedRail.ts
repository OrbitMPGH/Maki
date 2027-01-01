import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { useLocation } from 'react-router-dom'
import type { DiscoverRail } from '../../api/hooks'
import { pageScrollTop, scrollPageTo } from '../../lib/pageScroll'

/** A rail's Show all view: the rail, and on the cohort rail the group of readers it opened on. */
export type ExpandedRail = { rail: DiscoverRail; cohort: number | null }

/**
 * Which rail's Show all view is open, and the way back from it. It replaces the header, the tabs and the
 * sections, on the tabs' own fade. The sections stay mounted, so closing it brings them back scrolled
 * where they were.
 */
export function useExpandedRail() {
  const [expanded, setExpanded] = useState<ExpandedRail | null>(null)
  // Read at the click: once the sections are hidden the button has lost focus.
  const browseReturn = useRef<{ top: number; opener: HTMLElement | null }>({ top: 0, opener: null })
  const expand = useCallback((rail: DiscoverRail, cohort: number | null) => {
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    browseReturn.current = { top: pageScrollTop(), opener }
    setExpanded({ rail, cohort })
  }, [])
  const closeExpanded = useCallback(() => setExpanded(null), [])
  const wasExpanded = useRef(false)
  useLayoutEffect(() => {
    const was = wasExpanded.current
    wasExpanded.current = expanded != null
    if (expanded && !was) {
      scrollPageTo(0)
      return
    }
    if (expanded || !was) return
    const { top, opener } = browseReturn.current
    if (opener?.isConnected) opener.focus({ preventScroll: true })
    // Rails below the fold size themselves lazily, so the page can be short of the old offset for a
    // frame or two after the sections come back.
    let frame = 0
    let tries = 0
    const restore = () => {
      scrollPageTo(top)
      if (Math.abs(pageScrollTop() - top) > 1 && ++tries < 10) frame = requestAnimationFrame(restore)
    }
    restore()
    return () => cancelAnimationFrame(frame)
  }, [expanded])
  // Any navigation closes it, the sidebar's own Discover link included, which only replaces the
  // entry. A navigation in the same render as the opening is Home's hand-over, which opened it.
  const location = useLocation()
  const seen = useRef({ key: location.key, expanded })
  useEffect(() => {
    const moved = seen.current.key !== location.key
    const opened = seen.current.expanded !== expanded
    seen.current = { key: location.key, expanded }
    if (moved && !opened && expanded) setExpanded(null)
  }, [location.key, expanded])

  return { expanded, expand, closeExpanded }
}
