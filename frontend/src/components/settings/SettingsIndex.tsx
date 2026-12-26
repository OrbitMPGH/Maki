import { useEffect, useRef, useState } from 'react'
import { UnstyledButton } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { pageTopEdge } from '../../lib/pageEdges'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { showSettingsSection } from './settingsTarget'

/** One place on a settings tab: a section (`section-{id}`), or a card where a tab has no sections. */
export interface SettingsPlaceLink {
  /** The id of its element. */
  anchor: string
  label: string
  /** The section's id: pressing it closes the page that is open in it. */
  section?: string
}

/** What a reader scrolls with. */
const OWN_SCROLL = ['pointerdown', 'keydown', 'wheel', 'touchmove'] as const

/**
 * Whichever place crosses a band of the viewport that starts `offset` px below the page's top edge and
 * ends `bottom` short of the end. With none crossing it (a gap between two, or the page above the
 * first), the last one to start above the band's top, or else the first. One that was pressed stays until
 * the reader scrolls: near the end of a tab the page can't bring it up to the band.
 */
function useActivePlace(places: SettingsPlaceLink[], offset: number, bottom: (edge: number) => string) {
  const first = places[0]?.anchor
  const [active, setActive] = useState(first)
  const [viewportHeight, setViewportHeight] = useState(() => window.innerHeight)
  const pressed = useRef(false)

  useEffect(() => {
    const release = () => {
      pressed.current = false
    }
    for (const type of OWN_SCROLL) window.addEventListener(type, release, { capture: true, passive: true })
    return () => {
      for (const type of OWN_SCROLL) window.removeEventListener(type, release, { capture: true })
    }
  }, [])

  useEffect(() => {
    const onResize = () => setViewportHeight(window.innerHeight)
    window.addEventListener('resize', onResize)
    return () => window.removeEventListener('resize', onResize)
  }, [])

  useEffect(() => {
    const elements = places
      .map((p) => document.getElementById(p.anchor))
      .filter((el): el is HTMLElement => el !== null)
    const edge = elements[0] ? pageTopEdge(elements[0]) : 0
    const top = edge + offset
    const visible = new Set<string>()
    const observer = new IntersectionObserver(
      (records) => {
        for (const r of records) {
          if (r.isIntersecting) visible.add(r.target.id)
          else visible.delete(r.target.id)
        }
        if (pressed.current) return
        const crossing = places.find((p) => visible.has(p.anchor))
        if (crossing) return setActive(crossing.anchor)
        setActive(elements.filter((el) => el.getBoundingClientRect().top < top).at(-1)?.id ?? first)
      },
      { rootMargin: `-${top}px 0px ${bottom(edge)} 0px` },
    )
    elements.forEach((el) => observer.observe(el))
    return () => observer.disconnect()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [places, viewportHeight])

  const press = (anchor: string) => {
    pressed.current = true
    setActive(anchor)
  }
  return [active, press] as const
}

function jumpTo({ anchor, section }: SettingsPlaceLink) {
  if (section) showSettingsSection(section)
  document.getElementById(anchor)?.scrollIntoView({ block: 'start', behavior: scrollBehavior() })
}

/** Scrolls a strip that is wider than its box sideways, so this item stands in its middle. The page doesn't move. */
export function centerInStrip(strip: HTMLElement | null, item: HTMLElement | null | undefined) {
  if (!strip || !item || strip.scrollWidth <= strip.clientWidth) return
  const offset = item.getBoundingClientRect().left - strip.getBoundingClientRect().left
  strip.scrollTo({ left: strip.scrollLeft + offset - (strip.clientWidth - item.offsetWidth) / 2, behavior: scrollBehavior() })
}

/**
 * The places on one settings tab, as a sticky list beside them. Highlights whichever one is in the
 * upper part of the viewport. Hidden below the width where it fits beside the content, where
 * `SettingsStrip` takes over.
 */
export function SettingsIndex({ places }: { places: SettingsPlaceLink[] }) {
  const { t } = useLingui()
  // A band across the upper part of the screen: the place crossing it is the one being read.
  const [active, press] = useActivePlace(places, 32, () => '-55%')

  if (places.length < 2) return null

  return (
    <nav className="settings-index" aria-label={t`Sections on this tab`}>
      {places.map((p) => (
        <UnstyledButton
          key={p.anchor}
          className="settings-index-link"
          data-active={active === p.anchor || undefined}
          aria-current={active === p.anchor ? 'location' : undefined}
          onClick={() => {
            jumpTo(p)
            press(p.anchor)
          }}
        >
          {p.label}
        </UnstyledButton>
      ))}
    </nav>
  )
}

/**
 * The same list for a screen with no room beside the content: a strip pinned under the header, with the
 * place being read brought into view. Shown only where `SettingsIndex` is hidden.
 */
export function SettingsStrip({ places }: { places: SettingsPlaceLink[] }) {
  const { t } = useLingui()
  // A thin line just under the header and this strip: a tall band named the place above the one being
  // read for as long as its last few lines were still on screen.
  const [active, press] = useActivePlace(places, 72, (edge) => `-${Math.max(0, window.innerHeight - edge - 92)}px`)
  const strip = useRef<HTMLDivElement>(null)
  useEffect(() => {
    centerInStrip(strip.current, strip.current?.querySelector<HTMLElement>('[data-active]'))
  }, [active])

  if (places.length < 2) return null

  return (
    <nav className="settings-jump" aria-label={t`Sections on this tab`}>
      <div ref={strip} className="series-tabs settings-strip">
        {places.map((p) => (
          <button
            key={p.anchor}
            type="button"
            className="series-tab"
            data-active={active === p.anchor || undefined}
            aria-current={active === p.anchor ? 'location' : undefined}
            onClick={() => {
              jumpTo(p)
              press(p.anchor)
            }}
          >
            {p.label}
          </button>
        ))}
      </div>
    </nav>
  )
}
