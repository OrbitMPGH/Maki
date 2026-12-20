import type { ReaderCredits } from '../../api/reader'

export interface PageWindow { first: number; last: number }

/** Chapters shorter than this hide nothing, so the reader does not ask. Matches `CreditDetector.MinPages`. */
export const CREDITS_MIN_PAGES = 6

export function creditWindow(pageCount: number, credits: ReaderCredits | undefined, head: boolean, tail: boolean): PageWindow {
  const whole = { first: 0, last: Math.max(0, pageCount - 1) }
  if (!credits) return whole
  const first = head ? credits.headPages : 0
  const last = pageCount - 1 - (tail ? credits.tailPages : 0)
  return first >= 0 && first <= last ? { first, last } : whole
}

export function clampToWindow(index: number, window: PageWindow): number { return Math.min(window.last, Math.max(window.first, index)) }

export function tailCut(pageCount: number, credits: ReaderCredits | undefined, window: PageWindow, tail: boolean): number {
  if (!tail || !credits || !(credits.tailOffset > 0) || credits.tailOffset >= 1) return 0
  return window.last === pageCount - 1 - credits.tailPages && window.first < window.last ? credits.tailOffset : 0
}

export function clampToCut(offset: number, cut: number): number { return cut > 0 ? Math.min(offset, 1 - cut) : offset }

export function cutHeight(height: number, cut: number): number { return cut > 0 ? Math.max(0, Math.round(height * (1 - cut))) : height }
