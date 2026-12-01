import { useCallback, useMemo, useState } from 'react'
import { median } from './pageWidth'

/**
 * Page aspect ratios, measured in the browser as images load.
 *
 * Deliberately client-side: the manifest carries no dimensions, because probing every page
 * server-side means decoding the whole archive just to open a chapter. The reader needs the
 * ratio to decide whether a page is a two-page spread, and the widths to size 1:1 against the
 * series' page width, and by then the image is loading anyway.
 */
export function usePageAspects(urls: string[]) {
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

  const wide = current?.wide ?? NONE
  const widths = current?.widths
  const { pageWidth, pageWidthSamples } = useMemo(() => {
    const values = widths ? Object.values(widths) : []
    return { pageWidth: values.length > 0 ? median(values) : null, pageWidthSamples: values.length }
  }, [widths])

  return { wide, measure, pageWidth, pageWidthSamples }
}

const NONE: Record<number, boolean> = {}

export type Spread = number[]

/**
 * Groups pages into what is shown at once in double-page mode.
 *
 * The first page stands alone (covers are single, and pairing from index 0 puts every
 * subsequent spread out of phase). A page measured as wider than it is tall is a printed
 * two-page spread and also stands alone. Pages not measured yet are assumed portrait, so the
 * layout settles as images arrive rather than blocking on them.
 *
 * Only pages `first` to `last` are shown, when credit pages are left out at either end. The pairing
 * keeps the whole chapter's phase, so leaving out a credit page never re-pairs the printed spreads;
 * a pair cut by the window's edge shows its one remaining page alone.
 */
export function useSpreads(
  pageCount: number,
  wide: Record<number, boolean>,
  enabled: boolean,
  first = 0,
  last = pageCount - 1,
): Spread[] {
  return useMemo(() => {
    const spreads: Spread[] = []
    let i = 0
    while (i < pageCount) {
      if (!enabled || i === 0 || wide[i]) {
        spreads.push([i])
        i += 1
        continue
      }
      if (i + 1 < pageCount && !wide[i + 1]) {
        spreads.push([i, i + 1])
        i += 2
        continue
      }
      spreads.push([i])
      i += 1
    }
    if (first <= 0 && last >= pageCount - 1) return spreads
    return spreads.map((spread) => spread.filter((index) => index >= first && index <= last)).filter((spread) => spread.length > 0)
  }, [pageCount, wide, enabled, first, last])
}

/** The spread containing a page, and the first page of a spread. */
export function spreadIndexOf(spreads: Spread[], page: number): number {
  const at = spreads.findIndex((s) => s.includes(page))
  return at < 0 ? 0 : at
}
