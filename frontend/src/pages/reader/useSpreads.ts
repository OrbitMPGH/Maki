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
  /** The reader moved the pairs off what `pairRuns` works out by itself. */
  shifted: boolean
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
 * settles the first run of a chapter, where nothing else says whether page 1 stands alone. Without a
 * spread the first page stands alone, as a cover does.
 *
 * Only sizes from the manifest count as evidence, and a run looks past a page found to be wide as its
 * image loads to the next one the manifest knows, so such a page never re-pairs the pages before it.
 *
 * `starts` are the pages the reader chose to start a pair at, which decide for the run they are in.
 */
export function pairRuns(
  pageCount: number,
  wide: Record<number, boolean>,
  sizes: PageSizes,
  starts: readonly number[] = [],
): PairRun[] {
  const printed = printedSpreads(sizes)
  const known = wideFromSizes(sizes)
  const runs: PairRun[] = []
  let start = 0
  for (let i = 0; i <= pageCount; i++) {
    if (i < pageCount && !wide[i]) continue
    if (i > start) {
      let edge = i
      while (edge < pageCount && !known[edge]) edge++
      // A wide first page is as often a wraparound cover, with a lone title page behind it.
      const afterSpread = start > 1 && printed.has(start - 1)
      const auto = !afterSpread && printed.has(edge) ? (edge - start) % 2 === 1 : start === 0
      const chosen = starts.findLast((page) => page >= start && page < i)
      const offset = chosen === undefined ? auto : (chosen - start) % 2 === 1
      runs.push({ start, end: i, offset, shifted: offset !== auto })
    }
    start = i + 1
  }
  return runs
}

/** The page nearest `page` that starts a pair once its run is shifted by one. */
export function shiftedStart(run: PairRun, page: number): number {
  const startsPair = (page - run.start) % 2 === (run.offset ? 0 : 1)
  if (startsPair) return page
  return page + 1 < run.end ? page + 1 : page - 1
}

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

/** What is on screen after a turn: its pages, and which half of a split one. */
export interface Turn {
  spread: Spread
  half: 0 | 1
}

export interface PageTurns {
  back: Turn | null
  forward: Turn | null
}

/**
 * What a turn each way brings up, null where the chapter ends. `split` is the half on screen while
 * wide pages are shown one half at a time: its other half is a turn too, and going back lands on the
 * half read last.
 */
export function turnsFrom(
  spreads: Spread[],
  index: number,
  split: { half: 0 | 1; wide: Record<number, boolean> } | null,
): PageTurns {
  const here = spreads[index]
  if (!here) return { back: null, forward: null }
  const isWide = (spread: Spread) => split !== null && Boolean(split.wide[spread[0]])
  const before = spreads[index - 1]
  const after = spreads[index + 1]
  return {
    back:
      split?.half === 1
        ? { spread: here, half: 0 }
        : before
          ? { spread: before, half: isWide(before) ? 1 : 0 }
          : null,
    forward: split?.half === 0 && isWide(here) ? { spread: here, half: 1 } : after ? { spread: after, half: 0 } : null,
  }
}
