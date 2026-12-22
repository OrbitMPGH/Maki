import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { useNavigationType, useSearchParams } from 'react-router-dom'
import { UnstyledButton } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { onPageScroll, pageScrollTop, pageViewportHeight } from '../../lib/pageScroll'
import { onScrollRestored, pendingScrollRestore } from '../../lib/navHistory'
import { scrollBehavior } from '../../lib/scrollBehavior'
import {
  STATS_SECTIONS,
  isStatsSectionKey,
  sectionElementId,
  type StatsSectionKey,
} from './sectionList'

/**
 * The strip of section links pinned under the app header. Highlights whichever section is in the
 * upper part of the viewport. A click writes `?section=` so the link can be shared; scrolling
 * never does, or the back button would step through sections instead of leaving the page.
 * `end` sits at the far side of the strip, so the window picker stays reachable while scrolled.
 */
export function StatsRail({ end }: { end?: ReactNode }) {
  const { t, i18n } = useLingui()
  const { singleUser } = useAuth()
  const renderLabel = useLabel()
  const [searchParams, setSearchParams] = useSearchParams()
  const navigationType = useNavigationType()
  // On Back the page returns to where it was scrolled, so no section is marked until that restore
  // lands: marking the first one meant the strip started on Reading and then slid away from it.
  const [active, setActive] = useState<StatsSectionKey | null>(() => {
    const requested = searchParams.get('section')
    if (isStatsSectionKey(requested)) return requested
    return navigationType === 'POP' ? null : STATS_SECTIONS[0].key
  })
  const railRef = useRef<HTMLElement>(null)
  const boxRef = useRef<HTMLDivElement>(null)
  const [indicator, setIndicator] = useState<{ left: number; width: number } | null>(null)
  const [indicatorReady, setIndicatorReady] = useState(false)

  // Deep link: jump once on mount. Panels above are still loading and grow as they fill in, so
  // it jumps again shortly after, unless the reader has started scrolling on their own by then.
  useEffect(() => {
    const requested = searchParams.get('section')
    if (!isStatsSectionKey(requested)) return
    const jump = () => document.getElementById(sectionElementId(requested))?.scrollIntoView({ block: 'start' })
    jump()
    let userMoved = false
    const stop = () => {
      userMoved = true
    }
    const opts = { passive: true, once: true } as const
    window.addEventListener('wheel', stop, opts)
    window.addEventListener('touchstart', stop, opts)
    window.addEventListener('keydown', stop, opts)
    const timer = window.setTimeout(() => {
      if (!userMoved) jump()
    }, 700)
    return () => {
      window.clearTimeout(timer)
      window.removeEventListener('wheel', stop)
      window.removeEventListener('touchstart', stop)
      window.removeEventListener('keydown', stop)
    }
    // Mount only: later changes to the query string come from this rail's own clicks.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useEffect(() => {
    const elements = STATS_SECTIONS.map((s) => document.getElementById(sectionElementId(s.key))).filter(
      (el): el is HTMLElement => el !== null,
    )
    const sectionForViewport = (): StatsSectionKey => {
      const bottom = pageViewportHeight() * 0.45
      const inBand = elements.find((el) => {
        const rect = el.getBoundingClientRect()
        return rect.top < bottom && rect.bottom > 120
      })
      if (inBand) return inBand.id.slice('stats-'.length) as StatsSectionKey
      let nearest = elements[0]
      for (const el of elements) {
        if (el.getBoundingClientRect().top <= bottom) nearest = el
      }
      return (nearest?.id.slice('stats-'.length) as StatsSectionKey | undefined) ?? STATS_SECTIONS[0].key
    }
    const visible = new Set<string>()
    const observer = new IntersectionObserver(
      (records) => {
        for (const r of records) {
          const key = r.target.id.slice('stats-'.length)
          if (r.isIntersecting) visible.add(key)
          else visible.delete(key)
        }
        if (pendingScrollRestore() !== null) return
        const first = STATS_SECTIONS.find((s) => visible.has(s.key))
        if (first) setActive(first.key)
        else setActive((cur) => cur ?? sectionForViewport())
      },
      // A band across the upper part of the screen, below the app header and this rail.
      { rootMargin: '-120px 0px -55% 0px' },
    )
    elements.forEach((el) => observer.observe(el))
    // The same band, read directly once a Back restore has landed, since the observer may have
    // nothing new to report then.
    const stopRestored = onScrollRestored((top) => {
      if (Math.abs(pageScrollTop() - top) >= 2) return
      setActive(sectionForViewport())
    })
    return () => {
      observer.disconnect()
      stopRestored()
    }
  }, [])

  // Marks whichever box is pinned (the whole rail, or the bar alone on a phone) while it is stuck,
  // so it can draw the edge the content scrolls under. Same check as the Library toolbar.
  useEffect(() => {
    const box = boxRef.current
    const bar = box?.querySelector<HTMLElement>('.stats-rail-bar')
    if (!box || !bar) return
    let frame = 0
    const check = () => {
      frame = 0
      for (const el of [box, bar]) {
        const style = getComputedStyle(el)
        const stuck =
          style.position === 'sticky' &&
          style.display !== 'contents' &&
          el.getBoundingClientRect().top <= (parseFloat(style.top) || 0) + 0.5
        if (stuck) el.dataset.stuck = ''
        else delete el.dataset.stuck
      }
    }
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(check)
    }
    check()
    const stop = onPageScroll(schedule)
    window.addEventListener('resize', schedule)
    return () => {
      cancelAnimationFrame(frame)
      stop()
      window.removeEventListener('resize', schedule)
    }
  }, [])

  // Keep the active link in view on a phone, where the strip scrolls sideways.
  useEffect(() => {
    const rail = railRef.current
    const link = rail?.querySelector<HTMLElement>(`[data-section="${active}"]`)
    if (!rail || !link) return
    // The strip is positioned, so it is the link's offset parent and offsetLeft is in its scroll space.
    const left = link.offsetLeft
    if (left < rail.scrollLeft || left + link.offsetWidth > rail.scrollLeft + rail.clientWidth) {
      rail.scrollTo({ left: Math.max(0, left - 16) })
    }
  }, [active])

  // Slide the underline smoothly between sections; snap on the first paint and keep aligned across resizes.
  useLayoutEffect(() => {
    const rail = railRef.current
    if (!rail) return
    const measure = () => {
      const link = rail.querySelector<HTMLElement>(`[data-section="${active}"]`)
      if (!link) return
      const next = { left: link.offsetLeft, width: link.offsetWidth }
      setIndicator((prev) =>
        prev && prev.left === next.left && prev.width === next.width ? prev : next,
      )
    }
    measure()
    // The first placement snaps, including one that waited for a Back restore; later ones slide.
    const readyFrame = !indicatorReady && active !== null ? requestAnimationFrame(() => setIndicatorReady(true)) : 0
    const ro = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(measure) : null
    ro?.observe(rail)
    window.addEventListener('resize', measure)
    return () => {
      if (readyFrame) cancelAnimationFrame(readyFrame)
      ro?.disconnect()
      window.removeEventListener('resize', measure)
    }
  }, [active, singleUser, i18n.locale, indicatorReady])

  return (
    <div ref={boxRef} className="stats-rail">
      {/* Its own box so a phone can pin the links alone and let the window picker scroll away. */}
      <div className="stats-rail-bar">
      <nav
        ref={railRef}
        className="stats-rail-links"
        aria-label={t`Stats sections`}
        data-indicator={indicator ? '' : undefined}
      >
        {STATS_SECTIONS.map((s) => {
        const isActive = active === s.key
        return (
          <UnstyledButton
            key={s.key}
            data-section={s.key}
            className={isActive ? 'stats-rail-link is-active' : 'stats-rail-link'}
            aria-current={isActive ? 'location' : undefined}
            onClick={() => {
              document
                .getElementById(sectionElementId(s.key))
                ?.scrollIntoView({ block: 'start', behavior: scrollBehavior() })
              setActive(s.key)
              setSearchParams(
                (prev) => {
                  const next = new URLSearchParams(prev)
                  next.set('section', s.key)
                  return next
                },
                { replace: true },
              )
            }}
          >
            {renderLabel(s.label)}
            {s.railChip && !singleUser && <span className="stats-rail-chip">{renderLabel(s.railChip)}</span>}
          </UnstyledButton>
        )
      })}
        {indicator && (
          <span
            className="stats-rail-indicator"
            aria-hidden="true"
            data-ready={indicatorReady || undefined}
            style={{ width: indicator.width, transform: `translateX(${indicator.left}px)` }}
          />
        )}
      </nav>
      </div>
      {end &&<div className="stats-rail-end">{end}</div>}
    </div>
  )
}
