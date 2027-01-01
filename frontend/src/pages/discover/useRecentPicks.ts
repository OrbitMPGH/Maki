import { useMemo, useState } from 'react'
import { useRecommendations, type DiscoverRail, type RecommendationItem } from '../../api/hooks'

/**
 * What the recent activity rail holds. Pressing one of its seeds narrows it to picks from that series
 * alone: a fresh one-seed ask of the recommender, so it is what that series leads to, not a filter over
 * the mix.
 */
export function useRecentPicks(rail: DiscoverRail | null | undefined, enabled: boolean) {
  const [seed, setSeed] = useState<number | null>(null)
  const request = useMemo(
    () => ({ seedIds: seed != null ? [seed] : undefined, filters: rail?.filters ?? undefined }),
    [seed, rail?.filters],
  )
  const query = useRecommendations(request, enabled && seed != null, true)
  const seedItems = useMemo(
    () => (query.data ? [...(query.data.pages[0]?.related ?? []), ...query.data.pages.flatMap((p) => p.similar)] : undefined),
    [query.data],
  )
  const items = useMemo<RecommendationItem[]>(
    () => (seed != null ? (seedItems ?? []) : (rail?.items ?? [])),
    [seed, seedItems, rail],
  )
  return {
    /** The series the rail is narrowed to, by its MangaBaka id. Null shows the whole mix. */
    seed,
    setSeed,
    items,
    /** The previous seed's picks are kept as placeholder while the new seed loads: not this seed's. */
    pending: seed != null && (!seedItems || query.isPlaceholderData),
  }
}
