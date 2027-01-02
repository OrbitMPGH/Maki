import '../../styles/page-bar.css'
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode, type RefObject } from 'react'
import { flushSync } from 'react-dom'
import { ActionIcon } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { formatNumber } from '../../format'
import { IconSearch } from '../../lib/icons'
import { afterPaint } from '../../lib/afterPaint'
import { onScrollRestored } from '../../lib/navHistory'
import { pageTopEdge } from '../../lib/pageEdges'
import { goToOnPage, onPageScroll, pageScroller } from '../../lib/pageScroll'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { LOADING, PAGE_PLACED, TAB_SHOWN } from '../../lib/tabStage'
import { Tooltip } from './Tooltip'

export interface PageBarTab {
  value: string
  label: ReactNode
  count?: number
  /** Nothing on it for what is being looked for. It still works. */
  quiet?: boolean
}

/** The open one among the page's own tabs, or among chips that stand in for them. */
const OWN_TAB = '[role="tab"][aria-selected="true"], [aria-pressed="true"]'

/** On the page's frame while the bar stands there. */
const BAR_SHOWN = 'data-bar-shown'

/** The page's own tabs or header have scrolled up behind the page's top edge. */
function isAway(watched: Element, edge: number): boolean {
  const box = watched.getBoundingClientRect()
  return box.height > 0 && box.bottom <= edge + 1
}

/**
 * Keeps `start` tall enough to stay scrolled to its beginning while it loads, then calls `done`.
 * Without it a tab chosen far down the page would be pulled back to the page's header, and stay there.
 */
function holdWhileLoading(start: HTMLElement, done: () => void): () => void {
  start.style.minHeight = 'calc(100dvh - var(--page-top-edge))'
  let waiting: (() => void) | null = null
  const stop = () => {
    waiting?.()
    observer.disconnect()
    start.style.minHeight = ''
  }
  const observer = new MutationObserver(() => {
    waiting ??= afterPaint(() => {
      waiting = null
      if (start.querySelector(LOADING)) return
      stop()
      done()
    })
  })
  observer.observe(start, { childList: true, subtree: true, attributeFilter: ['aria-busy'] })
  return stop
}

/** Moves the focus to the page's own open tab, or to the page's title when it has no tabs. */
function focusOwn(watched: HTMLElement) {
  const tab = watched.querySelector<HTMLElement>(OWN_TAB)
  const target = tab ?? watched.querySelector<HTMLElement>('h1') ?? watched
  if (!tab && !target.hasAttribute('tabindex')) target.tabIndex = -1
  target.focus({ preventScroll: true })
}

/**
 * The slim bar that stands in for a page's header once that has scrolled away: the page's name, its
 * tabs, and what the page is mostly used for. It goes first in a frame with `data-page-bar`, which
 * moves everything pinned on the page down by the bar's height whether it shows or not. It takes no
 * height itself. No parent may clip it (`overflow: hidden`, `contain: paint`).
 *
 * `watch` is the element whose leaving brings the bar in: the page's own tab row, or its header.
 * `content` is where a chosen tab's content starts, for a page whose tabs don't name their panel.
 */
export function PageBar({
  title,
  cover,
  tabs,
  value,
  onChange,
  meta,
  actions,
  watch,
  content,
}: {
  title: string
  cover?: ReactNode
  tabs?: PageBarTab[]
  value?: string
  onChange?: (value: string) => void
  meta?: ReactNode
  actions?: ReactNode
  watch: RefObject<HTMLElement | null>
  content?: RefObject<HTMLElement | null>
}) {
  const { t } = useLingui()
  const host = useRef<HTMLDivElement>(null)
  // `still`: it stands there at once, for a page opened or restored further down.
  const [state, setState] = useState({ shown: false, still: true })
  const isShown = useRef(false)
  const going = useRef<string | null>(null)
  const held = useRef<(() => void) | null>(null)

  useLayoutEffect(() => {
    const bar = host.current
    if (!bar) return
    let edge = -1
    let observed: HTMLElement | null = null
    let observer: IntersectionObserver | null = null
    let resize: ResizeObserver | null = null
    const show = (shown: boolean, still: boolean) => {
      if (shown === isShown.current) return
      isShown.current = shown
      if (!shown && watch.current && bar.contains(document.activeElement)) focusOwn(watch.current)
      // Without a fade where the page has tabs of its own, which are back at the same place.
      setState({ shown, still: still || (!shown && !!watch.current?.querySelector('[role="tab"]')) })
    }
    const showStill = () => {
      if (watch.current) show(isAway(watch.current, pageTopEdge(bar)), true)
    }
    const place = () => {
      const watched = watch.current
      const next = pageTopEdge(bar)
      if (!watched || (next === edge && watched === observed)) return
      edge = next
      if (observed && observed !== watched) resize?.unobserve(observed)
      observed = watched
      resize?.observe(watched)
      observer?.disconnect()
      observer = new IntersectionObserver(
        (entries) => show(!entries[entries.length - 1].isIntersecting && isAway(watched, edge), false),
        // Open downward: a jump can take the watched element from below the window to above it at once.
        { root: pageScroller(), rootMargin: `${-Math.round(edge)}px 0px 100000px 0px` },
      )
      observer.observe(watched)
    }
    // The observer only speaks when the watched element crosses the edge. Coming back to a page, or a
    // search that shortens the list, can move it across without that, and the bar's place stayed empty.
    const look = () => {
      if (watch.current !== observed) place()
      if (!observed || observed.offsetHeight === 0) return
      const away = isAway(observed, edge)
      // At once, so that no frame is painted with the place empty.
      if (away !== isShown.current) flushSync(() => show(away, false))
    }
    // The bar comes before the element it watches, whose ref is only set later in this same commit.
    // A microtask runs after that and before the page is painted.
    let gone = false
    queueMicrotask(() => {
      if (gone) return
      flushSync(showStill)
      // The edge moves with the window's width and with a phone's safe area.
      resize = new ResizeObserver(() => {
        place()
        look()
      })
      resize.observe(bar)
      place()
    })
    // Once everyone who heard it is done: the chapter list goes on from there to its own place.
    const stopRestored = onScrollRestored(() => queueMicrotask(() => !gone && flushSync(showStill)))
    const stopScroll = onPageScroll(look)
    const frame = bar.closest('.surface-frame')
    const onPlaced = () => flushSync(showStill)
    frame?.addEventListener(PAGE_PLACED, onPlaced)
    return () => {
      gone = true
      observer?.disconnect()
      resize?.disconnect()
      stopRestored()
      stopScroll()
      frame?.removeEventListener(PAGE_PLACED, onPlaced)
    }
  }, [watch])

  // For what is pinned under the bar: with no bar there is no room to keep for it.
  useLayoutEffect(() => {
    const frame = host.current?.closest('.surface-frame')
    if (!frame) return
    frame.toggleAttribute(BAR_SHOWN, state.shown)
    return () => frame.removeAttribute(BAR_SHOWN)
  }, [state.shown])

  const contentStart = () => {
    const own = watch.current?.querySelector(OWN_TAB)
    return content?.current ?? (own?.id ? document.querySelector<HTMLElement>(`[role="tabpanel"][aria-labelledby="${own.id}"]`) : null)
  }
  const goToContent = () => {
    const bar = host.current
    const watched = watch.current
    if (!bar || !watched) return
    const start = contentStart()
    // The new content can be too short to stay scrolled this far, and then the page's own tabs are back.
    const settle = () => {
      // Only while the focus is still where the choice left it.
      const at = document.activeElement
      if ((at === start || at === document.body || bar.contains(at)) && !isAway(watched, pageTopEdge(bar))) focusOwn(watched)
    }
    held.current?.()
    held.current = start?.querySelector(LOADING) ? holdWhileLoading(start, settle) : null
    if (start) goToOnPage(start, 'instant')
    settle()
  }
  useEffect(() => () => held.current?.(), [])

  const latest = useRef(goToContent)
  useLayoutEffect(() => {
    latest.current = goToContent
  })
  // After the page has drawn the tab that was chosen here, so there is a place to go to.
  useLayoutEffect(() => {
    const frame = host.current?.closest('.surface-frame')
    if (!frame) return
    const onShown = (event: Event) => {
      if (going.current === null || going.current !== (event as CustomEvent<string>).detail) return
      going.current = null
      latest.current()
    }
    frame.addEventListener(TAB_SHOWN, onShown)
    return () => frame.removeEventListener(TAB_SHOWN, onShown)
  }, [])
  // A page whose tabs aren't in a TabStage says nothing, and has drawn it by now.
  useLayoutEffect(() => {
    if (value === undefined || going.current !== value || !contentStart()) return
    if (host.current?.closest('.surface-frame')?.querySelector('[data-tab-stage]')) return
    going.current = null
    goToContent()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [value])

  const choose = (next: string) => {
    if (next === value) {
      goToContent()
      return
    }
    going.current = next
    onChange?.(next)
  }

  return (
    <div className="page-bar" ref={host}>
      <div
        className="page-bar-box"
        data-shown={state.shown || undefined}
        data-still={state.still || undefined}
        inert={!state.shown}
      >
        <div className="page-bar-row">
          <button
            type="button"
            className="page-bar-lead"
            aria-label={t`${title}, back to the top`}
            onClick={() => (pageScroller() ?? window).scrollTo({ top: 0, behavior: scrollBehavior() })}
          >
            {cover}
            <span className="page-bar-title">{title}</span>
          </button>
          {tabs && (
            <nav className="series-tabs page-bar-tabs" aria-label={title}>
              {tabs.map((tab) => (
                <button
                  key={tab.value}
                  type="button"
                  className="series-tab"
                  data-active={tab.value === value || undefined}
                  data-quiet={tab.quiet || undefined}
                  aria-current={tab.value === value ? 'page' : undefined}
                  onClick={() => choose(tab.value)}
                >
                  <span>
                    {tab.label}
                    {tab.count != null && <span className="series-tab-count">{formatNumber(tab.count)}</span>}
                  </span>
                </button>
              ))}
            </nav>
          )}
          {(meta || actions) && (
            <div className="page-bar-end">
              {meta && <div className="page-bar-meta">{meta}</div>}
              {actions && <div className="page-bar-actions">{actions}</div>}
            </div>
          )}
        </div>
      </div>
    </div>
  )
}

const shownSearch = (from: Element | null) =>
  [...(from?.closest('.surface-frame')?.querySelectorAll<HTMLElement>('[data-toolbar-search]') ?? [])].find(
    (el) => el.offsetParent !== null,
  )

/** Leads to the search field of the list below (`data-toolbar-search`). Nothing while the open tab has none. */
export function PageBarSearch() {
  const { t } = useLingui()
  const place = useRef<HTMLSpanElement>(null)
  const [found, setFound] = useState(false)
  // The list with the field arrives with its data and goes with its tab.
  useEffect(() => {
    const frame = place.current?.closest('.surface-frame')
    if (!frame) return
    let waiting: (() => void) | null = null
    const look = () => {
      waiting = null
      setFound(shownSearch(place.current) !== undefined)
    }
    look()
    const observer = new MutationObserver(() => {
      waiting ??= afterPaint(look)
    })
    observer.observe(frame, { childList: true, subtree: true })
    return () => {
      observer.disconnect()
      waiting?.()
    }
  }, [])
  const go = () => {
    const box = shownSearch(place.current)
    const field = box?.matches('input') ? box : box?.querySelector<HTMLElement>('input')
    if (!field) return
    field.scrollIntoView({ block: 'center', behavior: scrollBehavior() })
    field.focus({ preventScroll: true })
  }
  return (
    <span ref={place} style={{ display: 'contents' }}>
      {found && (
        <Tooltip label={t`Search`}>
          <ActionIcon variant="default" size={30} aria-label={t`Search`} onClick={go}>
            <IconSearch size={16} />
          </ActionIcon>
        </Tooltip>
      )}
    </span>
  )
}
