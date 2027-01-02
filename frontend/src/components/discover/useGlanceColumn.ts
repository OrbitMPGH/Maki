import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'

export type GlanceColumn = 'main' | 'aside'

/** About what the reviews of a known title come to. Stands in while they load, so the panel seldom moves when they arrive. */
const EXPECTED_REVIEWS = 900

/** The column that leaves the window shorter. `main` and `aside` are the heights of the panels already in them. */
export function shorterColumn(
  main: number,
  aside: number,
  glance: { main: number; aside: number },
  gap: number,
): GlanceColumn {
  // An empty column would leave its share of the window blank.
  if (aside === 0) return 'aside'
  const under = (rest: number, panel: number) => (rest === 0 ? panel : rest + gap + panel)
  const inMain = Math.max(under(main, glance.main), aside)
  const inAside = Math.max(main, under(aside, glance.aside))
  return inMain < inAside ? 'main' : 'aside'
}

/** The height of a column's panels without "At a glance", where they are heading rather than mid-animation. */
function restHeight(column: HTMLElement, glance: HTMLElement, gap: number, waiting: boolean): number {
  let total = 0
  for (const child of column.children) {
    if (child === glance || child.hasAttribute('data-empty')) continue
    const reviews = child.classList.contains('review-panel')
    // The reviews' box carries the gap under it, so its panel is what counts.
    const panel = (reviews ? child.querySelector('.panel') : child) as HTMLElement | null
    if (!panel) continue
    let height = panel.offsetHeight
    // A SkeletonSwap still has the skeleton's height when its content arrives, and grows from there.
    for (const swap of panel.querySelectorAll('.skeleton-swap')) {
      const content = swap.firstElementChild as HTMLElement | null
      if (content) height += Math.max(0, content.scrollHeight - content.offsetHeight)
    }
    if (reviews && waiting) height = Math.max(height, EXPECTED_REVIEWS)
    total += (total === 0 ? 0 : gap) + height
  }
  return total
}

/**
 * Which column of the Discover window "At a glance" goes in: under the tags or under the reviews,
 * whichever ends sooner. Every other panel has a fixed column.
 *
 * Decided when the details or the reviews arrive and when the columns change width. Opening a
 * "Show more" does not move the panel.
 */
export function useGlanceColumn({
  detailId,
  reviewCount,
  oneColumn,
}: {
  detailId: string | undefined
  /** Null until the reviews are in. */
  reviewCount: number | null
  oneColumn: boolean
}) {
  const [column, setColumn] = useState<GlanceColumn>('aside')
  const [split, setSplit] = useState<HTMLDivElement | null>(null)
  const mainRef = useRef<HTMLDivElement>(null)
  const asideRef = useRef<HTMLDivElement>(null)
  const glanceRef = useRef<HTMLDivElement>(null)
  const waiting = reviewCount === null

  const place = useCallback(() => {
    const main = mainRef.current
    const aside = asideRef.current
    const glance = glanceRef.current
    if (oneColumn || !main || !aside || !glance) return
    const gap = parseFloat(getComputedStyle(main).rowGap) || 0
    const heightAt = (width: number) => {
      glance.style.width = `${width}px`
      return glance.offsetHeight
    }
    const heights = { main: heightAt(main.offsetWidth), aside: heightAt(aside.offsetWidth) }
    glance.style.width = ''
    setColumn(
      shorterColumn(restHeight(main, glance, gap, waiting), restHeight(aside, glance, gap, waiting), heights, gap),
    )
  }, [oneColumn, waiting])

  // `split` too: in a window opened again the details are there before its content is.
  useLayoutEffect(place, [place, detailId, reviewCount, split])

  useEffect(() => {
    if (!split) return
    let width = split.offsetWidth
    const observer = new ResizeObserver(() => {
      if (split.offsetWidth === width) return
      width = split.offsetWidth
      place()
    })
    observer.observe(split)
    return () => observer.disconnect()
  }, [split, place])

  return { column: oneColumn ? 'aside' : column, splitRef: setSplit, mainRef, asideRef, glanceRef }
}
