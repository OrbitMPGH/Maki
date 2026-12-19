import { useQuery } from '@tanstack/react-query'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { DiscoverRail, RecommendationFilters, RecommendationItem, RecommendationSeed, SearchDefaults } from './hooks'

export type CustomRailSource = 'library' | 'recommendations' | 'catalogue'
export type CustomRailPlacement = 'home' | 'discover'
export type CustomRailSort = 'added' | 'read' | 'title' | 'popular' | 'rating' | 'newest' | 'oldest'

export interface CustomRailSpec {
  source: CustomRailSource; filters?: SearchDefaults | null; sort?: CustomRailSort | null
  excludeOwned?: boolean; seeds?: RecommendationSeed[] | null
  obscurity?: number; diversity?: number; libraryFilterId?: number | null
}

export interface CustomRail {
  id: number; name: string; placement: CustomRailPlacement; spec: CustomRailSpec; sortOrder: number
}

export interface CustomRailItems {
  source: CustomRailSource; items: RecommendationItem[]; seriesIds: number[]; unavailable?: string | null
}

export interface SaveCustomRail { name: string; placement: CustomRailPlacement; spec: CustomRailSpec }

export const RAIL_SORTS: Record<CustomRailSource, CustomRailSort[]> = {
  library: ['added', 'read', 'title', 'popular'],
  catalogue: ['popular', 'rating', 'newest', 'oldest'],
  recommendations: [],
}

export const RAIL_SORT_LABELS: Record<CustomRailSort, MessageDescriptor> = {
  added: msg`Recently added`,
  read: msg`Recently read`,
  title: msg`Title`,
  popular: msg`Most popular`,
  rating: msg`Top rated`,
  newest: msg`Newest`,
  oldest: msg`Oldest`,
}

export const RAIL_SOURCE_LABELS: Record<CustomRailSource, MessageDescriptor> = {
  library: msg`Your library`,
  recommendations: msg`Recommendations`,
  catalogue: msg`Catalogue`,
}

export const CUSTOM_RAIL_PREFIX = 'rail:'
export const CUSTOM_RAILS_KEY = ['custom-rails', 'all']
const RAIL_INVALIDATE_KEYS = [['custom-rails'], ['custom-rail-items'], ['settings', 'ui']] as const

const specFilters = (spec: SearchDefaults | null | undefined) =>
  Object.fromEntries(
    Object.entries(spec ?? {}).filter(([, v]) => v != null && !(Array.isArray(v) && v.length === 0)),
  ) as RecommendationFilters

export function customRailAsDiscoverRail(rail: CustomRail, items: RecommendationItem[]): DiscoverRail {
  return {
    key: `${CUSTOM_RAIL_PREFIX}${rail.id}`,
    title: rail.name,
    feed: 'Popular',
    genre: null,
    items,
    filters: specFilters(rail.spec.filters),
    sort: (rail.spec.sort as DiscoverRail['sort']) ?? 'popular',
    excludeOwned: rail.spec.excludeOwned ?? false,
  }
}

export const useCustomRails = (placement?: CustomRailPlacement) =>
  useApiQuery<CustomRail[]>(CUSTOM_RAILS_KEY, '/rails', {
    select: placement ? (rails) => rails.filter((r) => r.placement === placement) : undefined,
    staleTime: 60 * 60 * 1000,
  })

export const useCreateCustomRail = () =>
  useApiMutation((body: SaveCustomRail) => apiPost<CustomRail>('/rails', body), {
    invalidate: RAIL_INVALIDATE_KEYS,
    onSuccess: (rail, _b, qc) => qc.setQueryData<CustomRail[]>(CUSTOM_RAILS_KEY, (r) => (r ? [...r, rail] : r)),
    meta: { silent: true },
  })

export const useUpdateCustomRail = () =>
  useApiMutation(({ id, ...body }: Partial<SaveCustomRail> & { id: number }) => apiPut<CustomRail>(`/rails/${id}`, body), {
    invalidate: RAIL_INVALIDATE_KEYS,
    meta: { silent: true },
  })

export const useDeleteCustomRail = () =>
  useApiMutation((id: number) => apiDelete(`/rails/${id}`), {
    invalidate: RAIL_INVALIDATE_KEYS,
    onSuccess: (_r, id, qc) =>
      qc.setQueryData<CustomRail[]>(CUSTOM_RAILS_KEY, (r) => (r ? r.filter((x) => x.id !== id) : r)),
  })

export const useCustomRailItems = (id: number, limit: number, enabled = true) =>
  useApiQuery<CustomRailItems>(['custom-rail-items', id, limit], `/rails/${id}/items?limit=${limit}`, {
    enabled,
    staleTime: 60_000,
    retry: false,
    meta: { silent: true },
  })

export const useCustomRailCount = (spec: CustomRailSpec | null) =>
  useQuery({
    queryKey: ['custom-rail-count', spec],
    queryFn: () => apiPost<{ count: number | null }>('/rails/count', { spec }).then((r) => r.count),
    enabled: spec != null,
    staleTime: 60_000,
    retry: false,
    meta: { silent: true },
  })
