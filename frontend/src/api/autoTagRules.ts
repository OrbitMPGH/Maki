import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { apiDelete, apiPost, useApiMutation, useApiQuery } from './apiHelpers'
import { api } from './client'

/** Mirrors `AutoTagFields` on the server. Persisted in each rule, so append only. */
export type AutoTagField = 'genre' | 'type' | 'contentRating' | 'addedVia' | 'addedBy' | 'rootFolder'

/** Mirrors `AutoTagAddedVia` on the server. Persisted, append only. */
export type AutoTagAddedVia = 'manual' | 'discover' | 'request' | 'importList' | 'mihon' | 'libraryImport'

export const AUTO_TAG_FIELDS: AutoTagField[] = ['genre', 'type', 'contentRating', 'addedVia', 'addedBy', 'rootFolder']

export const AUTO_TAG_ADDED_VIA: AutoTagAddedVia[] = [
  'manual',
  'discover',
  'request',
  'importList',
  'mihon',
  'libraryImport',
]

/** Descriptors, not strings: render with `useLabel()`, so a language switch reaches them. */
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

export interface AutoTagCondition {
  field: AutoTagField
  value: string
}

export interface AutoTagRule {
  id: number
  tagId: number
  enabled: boolean
  /** The first group alone, kept for older clients. */
  conditions: AutoTagCondition[]
  /** Alternatives: the rule matches when every condition of any one group holds. */
  groups: AutoTagCondition[][]
}

export interface SaveAutoTagRule {
  tagId: number
  enabled: boolean
  groups: AutoTagCondition[][]
}

const KEY = ['auto-tag-rules']

export function useAutoTagRules(enabled = true) {
  return useApiQuery<AutoTagRule[]>(KEY, '/tags/rules', { enabled })
}

export function useSaveAutoTagRule() {
  return useApiMutation(
    ({ id, rule }: { id: number | null; rule: SaveAutoTagRule }) =>
      api<AutoTagRule>(id == null ? '/tags/rules' : `/tags/rules/${id}`, {
        method: id == null ? 'POST' : 'PUT',
        body: JSON.stringify(rule),
      }),
    { invalidates: [KEY] },
  )
}

export function useDeleteAutoTagRule() {
  return useApiMutation((id: number) => apiDelete<void>(`/tags/rules/${id}`), { invalidates: [KEY] })
}

/** How many existing series "Apply to existing series" would tag. Fetched when the confirm opens. */
export function useAutoTagRulePreview(id: number | null) {
  return useApiQuery<{ count: number }>([...KEY, 'preview', id], `/tags/rules/${id}/preview`, {
    enabled: id != null,
    staleTime: 0,
    gcTime: 0,
  })
}

export function useApplyAutoTagRule() {
  return useApiMutation(
    (id: number) => apiPost<{ tagged: number }>(`/tags/rules/${id}/apply`),
    { invalidates: ['tags', 'series'] },
  )
}
