import { useCallback, useMemo, useState } from 'react'
import { median } from './pageWidth'

const NONE: Record<number, boolean> = {}

/** Measures page aspect ratios and single-page widths client-side as images load. */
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
          widths: isWide ? base.widths : { ...base.widths, [index]: image.naturalWidth },
        }
      })
    },
    [urls],
  )

  const widths = current?.widths
  const { pageWidth, pageWidthSamples } = useMemo(() => {
    const values = widths ? Object.values(widths) : []
    return { pageWidth: values.length > 0 ? median(values) : null, pageWidthSamples: values.length }
  }, [widths])

  return { wide: current?.wide ?? NONE, measure, pageWidth, pageWidthSamples }
}

export type Spread = number[]

/** Groups pages into spreads: cover (0) and wide pages stand alone; window trimming preserves whole-chapter phase. */
export function useSpreads(
  pageCount: number,
  wide: Record<number, boolean>,
  enabled: boolean,
  first = 0,
  last = pageCount - 1,
): Spread[] {
  return useMemo(() => {
    const spreads: Spread[] = []
    for (let i = 0; i < pageCount; ) {
      const pair = enabled && i > 0 && !wide[i] && i + 1 < pageCount && !wide[i + 1]
      spreads.push(pair ? [i, i + 1] : [i])
      i += pair ? 2 : 1
    }
    if (first <= 0 && last >= pageCount - 1) return spreads
    return spreads.map((s) => s.filter((i) => i >= first && i <= last)).filter((s) => s.length > 0)
  }, [pageCount, wide, enabled, first, last])
}

export function spreadIndexOf(spreads: Spread[], page: number): number {
  const at = spreads.findIndex((s) => s.includes(page))
  return at < 0 ? 0 : at
}
