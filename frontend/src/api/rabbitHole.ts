import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { api } from './client'
import type { RecommendationItem } from './hooks'

/** Where a "Where next" pick comes from. The server's wire values. */
export type HopLens = 'feel' | 'votes' | 'finished' | 'deeper' | 'author'

export const HOP_LENSES: readonly HopLens[] = ['feel', 'votes', 'finished', 'deeper', 'author']

export interface RabbitHoleLane {
  lens: HopLens
  items: RecommendationItem[]
}

export interface RabbitHolePick {
  lens: HopLens
  item: RecommendationItem
}

export interface RabbitHole {
  lanes: RabbitHoleLane[]
  mixed: RabbitHolePick[]
  /** The creator "More by" names, when that lane has anything. */
  author: string | null
}

/**
 * Picks to hop to from one stop. `visited` is every stop seen so far, which the server leaves out
 * with their franchises. The previous stop's answer stays up while the next one loads, so the
 * section keeps its height through a hop; `isPlaceholderData` says when that is what is shown.
 * Nothing is asked for until `enabled`, so opening the modal does not load the vector index.
 */
export function useRabbitHole(providerId: string | null, visited: readonly string[], enabled = true) {
  const key = [...visited].sort().join(',')
  return useQuery({
    queryKey: ['rabbit-hole', providerId, key],
    queryFn: () =>
      api<RabbitHole>(
        `/recommendations/rabbit-hole/${providerId}${key ? `?visited=${encodeURIComponent(key)}` : ''}`,
      ),
    enabled: enabled && providerId != null,
    staleTime: 30 * 60 * 1000,
    placeholderData: keepPreviousData,
  })
}
