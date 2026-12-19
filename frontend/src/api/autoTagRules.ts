import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export type AutoTagField = 'genre' | 'type' | 'contentRating' | 'addedVia' | 'addedBy' | 'rootFolder'
export type AutoTagAddedVia = 'manual' | 'discover' | 'request' | 'importList' | 'mihon' | 'libraryImport'

export const AUTO_TAG_FIELDS: AutoTagField[] = ['genre', 'type', 'contentRating', 'addedVia', 'addedBy', 'rootFolder']
export const AUTO_TAG_ADDED_VIA: AutoTagAddedVia[] = ['manual', 'discover', 'request', 'importList', 'mihon', 'libraryImport']

export const AUTO_TAG_FIELD_LABELS: Record<AutoTagField, MessageDescriptor> = {
  genre: msg`Genre`,
  type: msg`Type`,
  contentRating: msg`Content rating`,
  addedVia: msg`How it was added`,
  addedBy: msg`Added by`,
  rootFolder: msg`Root folder`,
}

export const AUTO_TAG_ADDED_VIA_LABELS: Record<AutoTagAddedVia, MessageDescriptor> = {
  manual: msg`Search or the add page`,
  discover: msg`Discover`,
  request: msg`Approved request`,
  importList: msg`Import list`,
  mihon: msg`Mihon import`,
  libraryImport: msg`Library import`,
}

export interface AutoTagCondition { field: AutoTagField; value: string }
export interface AutoTagRule { id: number; tagId: number; enabled: boolean; conditions: AutoTagCondition[]; groups: AutoTagCondition[][] }
export interface SaveAutoTagRule { tagId: number; enabled: boolean; groups: AutoTagCondition[][] }

const KEY = ['auto-tag-rules']

export const useAutoTagRules = (enabled = true) => useApiQuery<AutoTagRule[]>(KEY, '/tags/rules', { enabled })

export const useSaveAutoTagRule = () =>
  useApiMutation(
    ({ id, rule }: { id: number | null; rule: SaveAutoTagRule }) =>
      id == null ? apiPost<AutoTagRule>('/tags/rules', rule) : apiPut<AutoTagRule>(`/tags/rules/${id}`, rule),
    { invalidate: [KEY] },
  )

export const useDeleteAutoTagRule = () =>
  useApiMutation((id: number) => apiDelete(`/tags/rules/${id}`), { invalidate: [KEY] })

export const useAutoTagRulePreview = (id: number | null) =>
  useApiQuery<{ count: number }>([...KEY, 'preview', id], `/tags/rules/${id}/preview`, {
    enabled: id != null,
    staleTime: 0,
    gcTime: 0,
  })

export const useApplyAutoTagRule = () =>
  useApiMutation((id: number) => apiPost<{ tagged: number }>(`/tags/rules/${id}/apply`), {
    invalidate: [['tags'], ['series']],
  })
