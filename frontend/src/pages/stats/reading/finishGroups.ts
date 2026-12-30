import type { SeriesLeftDto } from '../../../api/stats'

export type FinishGroup = 'under2' | 'under3' | 'longer'

const HOUR = 3600

/** Null without a pace: the shelf is then one row by the chapters left. */
export function finishGroup(item: Pick<SeriesLeftDto, 'etaSeconds'>): FinishGroup | null {
  if (item.etaSeconds === null) return null
  if (item.etaSeconds < 2 * HOUR) return 'under2'
  return item.etaSeconds < 3 * HOUR ? 'under3' : 'longer'
}

/**
 * How many sittings of the reader's usual length are left. Null without a pace or a usual sitting, and when
 * that sitting is shorter than one chapter: a count of glances says nothing.
 */
export function sittingsLeft(
  { etaSeconds, left }: Pick<SeriesLeftDto, 'etaSeconds' | 'left'>,
  medianSittingSeconds: number | null,
): number | null {
  if (etaSeconds === null || !medianSittingSeconds || medianSittingSeconds < etaSeconds / left) return null
  return Math.max(1, Math.ceil(etaSeconds / medianSittingSeconds))
}
