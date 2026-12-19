import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { api, apiPost, apiPut, apiRootNow } from './client'
import { useApiMutation } from './queryHelpers'

export type CreditNameSource = 'confirmed' | 'propagated' | 'suggested' | 'none'
export type CreditNoticeKind = 'unknown' | 'group' | 'site'
export type CreditNoticeOverride = 'none' | 'hide' | 'keep'

export interface CreditGroup {
  key: string; name: string | null; nameSource: CreditNameSource; kind: 'group' | 'site' | 'unknown'
  noticeIds: number[]; notices: number; series: number; chapters: number; chaptersWithoutGroup: number
  variants: string[]; joinedNoticeIds: number[]; unconfirmed: number
}

export interface CreditNotice {
  id: number; hidden: boolean; accepted: boolean; override: CreditNoticeOverride; kind: CreditNoticeKind
  groupName: string | null; groupSource: 'none' | 'propagated' | 'confirmed'
  suggestedName: string | null; invite: string | null; excerpt: string | null
  whole: boolean; share: number; tail: boolean; chapters: number; series: number
}

export interface CreditGroupChapter {
  chapterId: number; label: string; number: number | null; volume: number | null
  title: string | null; isOneShot: boolean; group: string | null; noticeIds: number[]
}

export interface CreditGroupSeries { seriesId: number; title: string; chapters: CreditGroupChapter[] }
export interface CreditGroupDetail { notices: CreditNotice[]; series: CreditGroupSeries[] }

export interface UpdateCreditNotice {
  kind?: 'Unknown' | 'Group' | 'Site'; groupName?: string; override?: 'None' | 'Hide' | 'Keep'
}

export interface ApplyCreditGroupsResult {
  chaptersUpdated: number; filesRenamed: number; conflicts: number; warnings: string[]
}

const KEY = ['credit-groups']

export const useCreditGroups = (all: boolean, enabled = true) =>
  useQuery({
    queryKey: [...KEY, 'list', all],
    queryFn: () => api<{ groups: CreditGroup[] }>(`/creditgroups?all=${all}`),
    select: (data) => data.groups,
    placeholderData: keepPreviousData,
    enabled,
  })

export function useCreditGroupDetail(noticeIds: number[] | null) {
  const ids = noticeIds ?? []
  return useQuery({
    queryKey: [...KEY, 'notices', ids],
    queryFn: () => apiPost<CreditGroupDetail>('/creditgroups/notices', { noticeIds: ids }),
    placeholderData: keepPreviousData,
    enabled: ids.length > 0,
  })
}

export const creditNoticeImageUrl = (id: number, large = false): string =>
  `${apiRootNow() ?? '/api/v1'}/creditgroups/notices/${id}/image${large ? '?large=true' : ''}`

export const useUpdateCreditNotice = () =>
  useApiMutation(
    ({ id, change }: { id: number; change: UpdateCreditNotice }) => apiPut<CreditNotice>(`/creditgroups/notices/${id}`, change),
    {
      invalidate: [KEY],
      onSuccess: (notice, _v, qc) => {
        qc.setQueriesData<CreditGroupDetail>({ queryKey: [...KEY, 'notices'] }, (detail) =>
          detail ? { ...detail, notices: detail.notices.map((n) => (n.id === notice.id ? notice : n)) } : detail,
        )
      },
    },
  )

export const useNameCreditNotices = () =>
  useApiMutation((body: { noticeIds: number[]; name: string }) => apiPut<{ named: number }>('/creditgroups/name', body), {
    invalidate: [KEY],
  })

export const useApplyCreditGroups = () =>
  useApiMutation((noticeIds: number[]) => apiPost<ApplyCreditGroupsResult>('/creditgroups/apply', { noticeIds }), {
    invalidate: [KEY, ['series']],
  })
