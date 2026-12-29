import { useEffect, useEffectEvent, useMemo } from 'react'
import type { RecommendationItem } from '../../api/hooks'

const NONE: RecommendationItem[] = []

/**
 * What one row draws when a page keeps a title from standing in two rows. `skip` holds the provider
 * ids left out; a row that would lose everything keeps everything, since an empty one would say there
 * is nothing. `onItems` hears every id the row holds, before the skipping, and null while it loads.
 */
export function useRowItems(
  items: RecommendationItem[] | undefined,
  loading: boolean,
  skip?: ReadonlySet<string>,
  onItems?: (ids: string[] | null) => void,
): RecommendationItem[] | undefined {
  const held = items ?? NONE
  const tell = useEffectEvent((ids: string[] | null) => onItems?.(ids))
  useEffect(() => tell(loading ? null : held.map((item) => item.providerId)), [held, loading])
  return useMemo(() => {
    if (!items || !skip || skip.size === 0) return items
    const left = items.filter((item) => !skip.has(item.providerId))
    return left.length === 0 || left.length === items.length ? items : left
  }, [items, skip])
}
