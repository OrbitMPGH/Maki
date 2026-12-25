import { useCallback, useMemo, useState } from 'react'
import { median } from './pageWidth'

/**
 * Which pages are wide, and how wide the chapter's single pages are.
 *
 * The manifest's page sizes say which pages are wide up front. It has none for a PDF, an older
 * server or a page it could not read, so each image is also measured as it loads and fills those in.
 */
export function usePageAspects(urls: string[], sizes?: PageSizes) {
  const [measured, setMeasured] = useState<{ urls: string[]; wide: Record<number, boolean>; widths: Record<number, number> }>(
    () => ({ urls, wide: {}, widths: {} }),
  )
  const current = measured.urls === urls ? measured : null

  const measure = useCallback(
    (index: number, image: HTMLImageElement) => {
      if (!image.naturalWidth || !image.naturalHeight) return
      const isWide = image.naturalWidth > image.naturalHeight
      setMeasured((state) => {
        const base = state.urls === urls ? state : { urls, wide: {}, widths: {} }
        if (base.wide[index] === isWide && base.widths[index] === image.naturalWidth) return base
        return {
          urls,
          wide: { ...base.wide, [index]: isWide },
          // A printed spread is two pages wide, so only single pages say how wide the chapter's pages are.
          widths: isWide ? base.widths : { ...base.widths, [index]: image.naturalWidth },
        }
      })
    },
    [urls],
  )

  const measuredWide = current?.wide
  const wide = useMemo(() => ({ ...measuredWide, ...wideFromSizes(sizes) }), [sizes, measuredWide])
  const widths = current?.widths
  const { pageWidth, pageWidthSamples } = useMemo(() => {
    const values = widths ? Object.values(widths) : []
    return { pageWidth: values.length > 0 ? median(values) : null, pageWidthSamples: values.length }
  }, [widths])

  return { wide, measure, pageWidth, pageWidthSamples }
}

export type Spread = number[]

/** A run of single pages with no wide page between them: `start` up to, not including, `end`. */
export interface PairRun {
  start: number
  end: number
  /** The run's first page stands alone and pairing starts at the second. */
  offset: boolean
}

type PageSizes = readonly (readonly [number, number] | null)[] | null | undefined

/** The pages the manifest already knows to be wide, before any image loads. */
export function wideFromSizes(sizes: PageSizes): Record<number, boolean> {
  const wide: Record<number, boolean> = {}
  sizes?.forEach((size, index) => {
    if (size) wide[index] = size[0] > size[1]
  })
  return wide
}

// A printed spread is two pages wide. Landscape credit banners and stitched strips fall outside this,
// and say nothing about which pages face each other.
const SPREAD_MIN = 1.6
const SPREAD_MAX = 2.5

function printedSpreads(sizes: PageSizes): ReadonlySet<number> {
  const shapes = (sizes ?? []).map((size) => (size && size[0] > 0 && size[1] > 0 ? size[0] / size[1] : null))
  const singles = shapes.filter((shape): shape is number => shape !== null && shape <= 1)
  if (singles.length === 0) return new Set()
  const page = median(singles)
  return new Set(
    shapes.flatMap((shape, index) =>
      shape !== null && shape > 1 && shape >= page * SPREAD_MIN && shape <= page * SPREAD_MAX ? [index] : [],
    ),
  )
}

/**
 * Splits a chapter at its wide pages and decides where pairing starts in each run between them.
 *
 * A printed spread starts on a fresh pair, so the pages before it have to pair up to its edge. That
 * settles the first run of a chapter, where nothing else says whether page 1 stands alone. Only
 * sizes from the manifest count as evidence: a page found to be wide as its image loads would re-pair
 * the pages on screen. Without a spread the first page stands alone, as a cover does.
 */
export function pairRuns(
  pageCount: number,
  wide: Record<number, boolean>,
  sizes: PageSizes,
  shifted: ReadonlySet<number> = NO_SHIFTS,
): PairRun[] {
  const printed = printedSpreads(sizes)
  const runs: PairRun[] = []
  let start = 0
  for (let i = 0; i <= pageCount; i++) {
    if (i < pageCount && !wide[i]) continue
    if (i > start) {
      // A wide first page is as often a wraparound cover, with a lone title page behind it.
      const afterSpread = start > 1 && printed.has(start - 1)
      const offset = !afterSpread && i < pageCount && printed.has(i) ? (i - start) % 2 === 1 : start === 0
      runs.push({ start, end: i, offset: offset !== shifted.has(start) })
    }
    start = i + 1
  }
  return runs
}

const NO_SHIFTS: ReadonlySet<number> = new Set()

/**
 * Groups pages into what is shown at once in double-page mode: wide pages alone, the rest paired
 * within their run (`pairRuns`). Pages of unknown size are taken as single until they load.
 *
 * Only pages `first` to `last` are shown, when credit pages are left out at either end. The pairing
 * keeps the whole chapter's phase, so leaving out a credit page never re-pairs the printed spreads;
 * a pair cut by the window's edge shows its one remaining page alone.
 */
export function groupSpreads(pageCount: number, runs: PairRun[] | null, first = 0, last = pageCount - 1): Spread[] {
  const spreads: Spread[] = []
  let next = 0
  const alone = (until: number) => {
    while (next < until) spreads.push([next++])
  }
  for (const run of runs ?? []) {
    alone(run.offset ? run.start + 1 : run.start)
    while (next + 1 < run.end) {
      spreads.push([next, next + 1])
      next += 2
    }
  }
  alone(pageCount)
  if (first <= 0 && last >= pageCount - 1) return spreads
  return spreads.map((spread) => spread.filter((index) => index >= first && index <= last)).filter((spread) => spread.length > 0)
}

/** The spread containing a page. */
export function spreadIndexOf(spreads: Spread[], page: number): number {
  const at = spreads.findIndex((s) => s.includes(page))
  return at < 0 ? 0 : at
}
