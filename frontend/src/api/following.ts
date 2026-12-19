import { apiPut } from './client'
import { useApiQuery, useOptimisticMutation } from './queryHelpers'
import type { CatalogueCredit, DiscoverFeedRequest } from './hooks'

export interface FollowedCreators { creators?: CatalogueCredit[] | null }

export const FOLLOWED_CREATORS_KEY = ['discover-following']
export const FOLLOWING_RAIL_KEY = 'following'
export const FOLLOWING_RAIL_SIZE = 40
export const FOLLOWING_RAIL_MONTHS = 12

export const useFollowedCreators = (enabled = true) =>
  useApiQuery<FollowedCreators>(FOLLOWED_CREATORS_KEY, '/recommendations/discover/following', {
    enabled,
    staleTime: 60 * 60 * 1000,
  })

export const useSaveFollowedCreators = () =>
  useOptimisticMutation(
    (creators: CatalogueCredit[]) => apiPut<FollowedCreators>('/recommendations/discover/following', { creators }),
    FOLLOWED_CREATORS_KEY,
    (creators) => ({ creators }),
  )

export const sameCredit = (a: CatalogueCredit, b: CatalogueCredit) =>
  (a.role ?? null) === (b.role ?? null) && a.name.trim().toLowerCase() === b.name.trim().toLowerCase()

export function useFollowToggle(credit: CatalogueCredit | null) {
  const { data } = useFollowedCreators(credit != null)
  const save = useSaveFollowedCreators()
  const creators = data?.creators ?? []
  const following = credit != null && creators.some((c) => sameCredit(c, credit))
  const toggle = () => {
    if (!credit) return
    save.mutate(following ? creators.filter((c) => !sameCredit(c, credit)) : [...creators, credit])
  }
  return { following, toggle, pending: save.isPending, ready: data !== undefined }
}

export function followingFeedRequest(
  creators: CatalogueCredit[] | null | undefined,
  limit = FOLLOWING_RAIL_SIZE,
): DiscoverFeedRequest | null {
  if (!creators?.length) return null
  return {
    feed: 'Popular',
    filters: { credits: creators },
    sort: 'newest',
    excludeInteracted: true,
    releasedWithinMonths: FOLLOWING_RAIL_MONTHS,
    limit,
  }
}
