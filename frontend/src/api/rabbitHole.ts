import { keepPreviousData } from '@tanstack/react-query'
import { qs } from './client'
import { useApiQuery } from './queryHelpers'
import type { RecommendationItem } from './hooks'

export type HopLens = 'feel' | 'votes' | 'finished' | 'deeper' | 'author'
export const HOP_LENSES: readonly HopLens[] = ['feel', 'votes', 'finished', 'deeper', 'author']

export interface RabbitHoleLane { lens: HopLens; items: RecommendationItem[] }
export interface RabbitHolePick { lens: HopLens; item: RecommendationItem }
export interface RabbitHole { lanes: RabbitHoleLane[]; mixed: RabbitHolePick[]; author: string | null }

export function useRabbitHole(providerId: string | null, visited: readonly string[], enabled = true) {
  const key = [...visited].sort().join(',')
  return useApiQuery<RabbitHole>(
    ['rabbit-hole', providerId, key],
    `/recommendations/rabbit-hole/${providerId}${qs({ visited: key || undefined })}`,
    { enabled: enabled && providerId != null, staleTime: 30 * 60 * 1000, placeholderData: keepPreviousData },
  )
}
