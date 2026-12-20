import { api } from '../../api/client'
import type { ReaderFit, ReaderMode } from './prefs'

const saved = new Map<number, number>()

export function seriesPageWidth(seriesId: number, fromManifest: number | null | undefined): number | null { return saved.get(seriesId) ?? fromManifest ?? null }

export function saveSeriesPageWidth(seriesId: number, width: number): void {
  saved.set(seriesId, width)
  void api(`/reader/series/${seriesId}/page-width`, { method: 'PUT', body: JSON.stringify({ width }) }).catch(() => {})
}

export function resetSeriesPageWidths(): void { saved.clear() }

export function sizedByPixels(mode: ReaderMode, fit: ReaderFit): boolean { return fit === 'original' || (mode === 'vertical' && fit === 'height') }

export function median(values: number[]): number { const sorted = [...values].sort((a, b) => a - b); return sorted[Math.floor(sorted.length / 2)] }
