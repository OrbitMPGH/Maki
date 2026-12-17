import { useLayoutEffect, useRef, useState } from 'react'
import { SimpleGrid, Skeleton, Stack, useMatches } from '@mantine/core'
import { POSTER_COLS_BY_DENSITY, type ViewMode, type ViewPrefs } from './ui/viewPrefs'

/**
 * Results-shaped placeholder which grows to the bottom of the viewport. A fixed item count left
 * large and tall windows with an empty lower half, and also showed poster cards for list view.
 */
export function PosterSkeletons({
  count = 0,
  density,
  viewMode = 'grid',
  colsByDensity = POSTER_COLS_BY_DENSITY,
}: {
  /** Optional minimum for small fixed surfaces. Viewport filling can add more. */
  count?: number
  density: ViewPrefs['density']
  viewMode?: ViewMode
  colsByDensity?: Record<ViewPrefs['density'], Record<string, number>>
}) {
  const containerRef = useRef<HTMLDivElement>(null)
  // Read on the first render, not in an effect: the base breakpoint's count would paint first and
  // the grid would then gain a row and a half.
  const columns = useMatches(colsByDensity[density], { getInitialValueInEffect: false })
  const initialCount = Math.max(count, viewMode === 'list' ? 8 : columns * 3)
  const [visibleCount, setVisibleCount] = useState(initialCount)

  // Layout effect, measured once before the first paint, so the grid is the viewport's height from
  // its first frame rather than growing a frame later.
  useLayoutEffect(() => {
    const node = containerRef.current
    if (!node || typeof window === 'undefined') return

    const update = () => {
      const availableHeight = Math.max(0, window.innerHeight - node.getBoundingClientRect().top)
      let needed: number

      if (viewMode === 'list') {
        const rowHeight = density === 'compact' ? 88 : density === 'comfortable' ? 124 : 100
        needed = Math.ceil(availableHeight / rowHeight)
      } else {
        const gap = 16
        const posterWidth = Math.max(1, (node.clientWidth - gap * (columns - 1)) / columns)
        const rowHeight = posterWidth * 1.5 + gap
        needed = columns * Math.ceil((availableHeight + gap) / rowHeight)
      }

      setVisibleCount(Math.max(count, viewMode === 'list' ? 6 : columns * 3, needed))
    }

    let raf = 0
    const schedule = () => {
      cancelAnimationFrame(raf)
      raf = requestAnimationFrame(update)
    }

    update()
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule)
    observer?.observe(node)
    window.addEventListener('resize', schedule)
    return () => {
      cancelAnimationFrame(raf)
      observer?.disconnect()
      window.removeEventListener('resize', schedule)
    }
  }, [columns, count, density, viewMode])

  if (viewMode === 'list') {
    const thumbSize = density === 'compact' ? 48 : density === 'comfortable' ? 72 : 56
    return (
      <Stack ref={containerRef} gap="xs" aria-hidden>
        {Array.from({ length: visibleCount }, (_, i) => (
          <div key={i} className={`series-row ${density}`}>
            <Skeleton
              radius="var(--radius-thumb)"
              style={{ width: thumbSize, height: thumbSize * 1.5, flexShrink: 0 }}
            />
            <div className="row-body">
              <Skeleton h={14} w="42%" mb="sm" />
              <Skeleton h={10} w="68%" mb="sm" />
              <Skeleton h={10} w="24%" />
            </div>
          </div>
        ))}
      </Stack>
    )
  }

  return (
    <SimpleGrid
      ref={containerRef}
      cols={colsByDensity[density]}
      spacing="md"
      aria-hidden
    >
      {Array.from({ length: visibleCount }, (_, i) => (
        <Skeleton key={i} radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />
      ))}
    </SimpleGrid>
  )
}

/** One row of placeholders under a stream while its next page loads. */
export function NextPageSkeleton({
  density,
  viewMode,
}: {
  density: ViewPrefs['density']
  viewMode: ViewMode
}) {
  const columns = useMatches(POSTER_COLS_BY_DENSITY[density], { getInitialValueInEffect: false })
  if (viewMode === 'list') {
    const thumbSize = density === 'compact' ? 48 : density === 'comfortable' ? 72 : 56
    return (
      <Stack gap="xs" className="recommended-next-skeleton" aria-hidden>
        {Array.from({ length: 3 }, (_, i) => (
          <div key={i} className={`series-row ${density}`}>
            <Skeleton
              radius="var(--radius-thumb)"
              style={{ width: thumbSize, height: thumbSize * 1.5, flexShrink: 0 }}
            />
            <div className="row-body">
              <Skeleton h={14} w="42%" mb="sm" />
              <Skeleton h={10} w="68%" mb="sm" />
              <Skeleton h={10} w="24%" />
            </div>
          </div>
        ))}
      </Stack>
    )
  }
  return (
    <SimpleGrid cols={POSTER_COLS_BY_DENSITY[density]} spacing="md" className="recommended-next-skeleton" aria-hidden>
      {Array.from({ length: columns }, (_, i) => (
        <Skeleton key={i} radius="var(--radius-cover)" style={{ aspectRatio: '2 / 3' }} />
      ))}
    </SimpleGrid>
  )
}
