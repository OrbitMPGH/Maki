import { apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export interface ScanlationGroupLists { preferred: string[]; blocked: string[] }
export interface SeenScanlationGroup { name: string; chapters: number; machineTranslation?: boolean }

export interface TakenScanlationGroup {
  name: string | null; chapters: number; preferred: boolean; mainGroup: boolean; machineTranslation: boolean
}

export interface TakenUploads {
  groups: TakenScanlationGroup[]; kept: number; incomplete: number; machine: number
}

export interface GlobalScanlationGroups extends ScanlationGroupLists { seen: SeenScanlationGroup[] }

export interface SeriesScanlationGroups extends ScanlationGroupLists {
  global: ScanlationGroupLists; seen: SeenScanlationGroup[]; sources: string[]
  unreachable: string[]; taken: TakenUploads
}

export const useGlobalScanlationGroups = (enabled: boolean) =>
  useApiQuery<GlobalScanlationGroups>(['scanlationgroups'], '/scanlationgroups', { enabled })

export const useSaveGlobalScanlationGroups = () =>
  useApiMutation((lists: ScanlationGroupLists) => apiPut<ScanlationGroupLists>('/scanlationgroups', lists), {
    invalidate: [['scanlationgroups']],
  })

export const useSeriesScanlationGroups = (seriesId: number, enabled: boolean) =>
  useApiQuery<SeriesScanlationGroups>(
    ['scanlationgroups', 'series', seriesId],
    `/scanlationgroups/series/${seriesId}`,
    { enabled, staleTime: 60_000 },
  )

export const useSaveSeriesScanlationGroups = (seriesId: number) =>
  useApiMutation(
    (lists: ScanlationGroupLists) => apiPut<ScanlationGroupLists>(`/scanlationgroups/series/${seriesId}`, lists),
    { invalidate: [['scanlationgroups', 'series', seriesId]] },
  )
