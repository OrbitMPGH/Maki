import { msg, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { ReadingGoal } from '../api/hooks'

export const GOAL_LABELS: Record<ReadingGoal['period'], MessageDescriptor> = {
  Day: msg`Today`,
  Week: msg`This week`,
  Month: msg`This month`,
  Year: msg`This year`,
}

/** Target count, pluralised by metric: "12 / 50 chapters", "1 / 30 minutes". */
export function metricProgress(metric: ReadingGoal['metric'], target: number): string {
  switch (metric) {
    case 'Chapters':
      return plural(target, { one: '# chapter', other: '# chapters' })
    case 'Minutes':
      return plural(target, { one: '# minute', other: '# minutes' })
    case 'SeriesFinished':
      return plural(target, { one: '# series finished', other: '# series finished' })
  }
}

/**
 * Five buckets, thresholded on chapters. Fixed cut points rather than quantiles of the user's own
 * history: a relative scale makes a quiet week look identical to a busy one, which is the one thing
 * a contribution grid exists to distinguish.
 */
export function heatLevel(chapters: number, seconds: number): number {
  if (chapters === 0 && seconds === 0) return 0
  if (chapters >= 20) return 4
  if (chapters >= 8) return 3
  if (chapters >= 3) return 2
  return 1
}

/**
 * Drawn round an empty square, whose fill sits at about 1.05:1 on the card in several backgrounds.
 * It follows the ink colour, which every ground and the light themes redefine.
 */
export const EMPTY_RING = 'inset 0 0 0 1px color-mix(in srgb, var(--ink-3) 45%, transparent)'

export const HEAT_SHADES = [
  'var(--surface-2, rgba(128,128,128,0.14))',
  'color-mix(in srgb, var(--brand) 25%, transparent)',
  'color-mix(in srgb, var(--brand) 45%, transparent)',
  'color-mix(in srgb, var(--brand) 70%, transparent)',
  'var(--brand)',
]
