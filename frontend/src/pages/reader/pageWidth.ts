import { api } from '../../api/client'
import type { ReaderFit, ReaderMode } from './prefs'

// Widths saved in this tab win over a manifest fetched before the save, such as the next chapter's prefetch.
const saved = new Map<number, number>()

/**
 * The page width, in source pixels, a series' chapters are drawn against in Original size and
 * Continuous Fit height. A chapter from a group or site at another resolution is scaled to it, so
 * every chapter of the series shows at the same size.
 */
export function seriesPageWidth(seriesId: number, fromManifest: number | null | undefined): number | null {
  return saved.get(seriesId) ?? fromManifest ?? null
}

export function saveSeriesPageWidth(seriesId: number, width: number): void {
  saved.set(seriesId, width)
  void api(`/reader/series/${seriesId}/page-width`, {
    method: 'PUT',
    body: JSON.stringify({ width }),
  }).catch(() => {})
}

/** Clears cached per-series widths between Storybook stories sharing one iframe (`isolate: false`). */
export function resetSeriesPageWidths(): void {
  saved.clear()
}

/** Whether the fit sizes pages from their pixels, which is where the series' page width applies. */
export function sizedByPixels(mode: ReaderMode, fit: ReaderFit): boolean {
  return fit === 'original' || (mode === 'vertical' && fit === 'height')
}

/** The upper median, so the answer is always one of the values. */
export function median(values: number[]): number {
  const sorted = [...values].sort((a, b) => a - b)
  return sorted[Math.floor(sorted.length / 2)]
}
