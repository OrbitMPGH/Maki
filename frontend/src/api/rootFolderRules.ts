import { apiDelete, apiPost, apiPut, qs } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { AutoTagCondition, AutoTagField } from './autoTagRules'

export const ROOT_FOLDER_RULE_FIELDS: AutoTagField[] = ['genre', 'type', 'contentRating', 'addedVia', 'addedBy']

export interface RootFolderRule {
  id: number; rootFolderId: number; position: number; enabled: boolean; groups: AutoTagCondition[][]
}

export interface SaveRootFolderRule { rootFolderId: number; enabled: boolean; groups: AutoTagCondition[][] }
export interface RootFolderRoute { rootFolderId: number | null; ruleId: number | null }

const KEY = ['root-folder-rules']

export const useRootFolderRules = (enabled = true) =>
  useApiQuery<RootFolderRule[]>(KEY, '/rootfolder/rules', { enabled })

export const useSaveRootFolderRule = () =>
  useApiMutation(
    ({ id, rule }: { id: number | null; rule: SaveRootFolderRule }) =>
      id == null ? apiPost<RootFolderRule>('/rootfolder/rules', rule) : apiPut<RootFolderRule>(`/rootfolder/rules/${id}`, rule),
    { invalidate: [KEY] },
  )

export const useDeleteRootFolderRule = () =>
  useApiMutation((id: number) => apiDelete(`/rootfolder/rules/${id}`), { invalidate: [KEY] })

export const useReorderRootFolderRules = () =>
  useApiMutation((ids: number[]) => apiPut<RootFolderRule[]>('/rootfolder/rules/order', { ids }), { setQuery: KEY })

export const useRootFolderRuleTest = (seriesId: number | null) =>
  useApiQuery<RootFolderRoute>([...KEY, 'test', seriesId], `/rootfolder/rules/test?seriesId=${seriesId}`, {
    enabled: seriesId != null,
    staleTime: 0,
  })

export const useRootFolderRoute = (
  providerId: string | null | undefined,
  addedFrom: 'library' | 'recommendation' | 'request',
  addedBy?: number | null,
) =>
  useApiQuery<RootFolderRoute>(
    [...KEY, 'route', providerId, addedFrom, addedBy ?? null],
    `/rootfolder/route${qs({ providerId, addedFrom, addedBy })}`,
    { enabled: !!providerId, staleTime: 60_000 },
  )
