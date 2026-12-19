import { useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { api, apiDelete, apiPatch, apiPost } from './client'
import { invalidateAll, useApiMutation, useApiQuery } from './queryHelpers'
import type { ReaderManifest } from './reader'
import type { SeriesDto } from './types'
import { seriesDetailKey } from './hooks'

export type NoteVisibility = 'private' | 'shared'

export interface NoteDto {
  id: number; chapterId: number; parentId: number | null; pageIndex: number | null
  visibility: NoteVisibility; body: string; author: { id: number; name: string | null } | null
  isMine: boolean; canEdit: boolean; canDelete: boolean; createdAt: string
  editedAt: string | null; deleted: 'author' | 'moderator' | null; replies?: NoteDto[]
}

export interface NoteCountDto { chapterId: number; mine: number; shared: number; total: number }
export interface NotePatch { body?: string; pageIndex?: number | null; visibility?: NoteVisibility; clearPage?: boolean }

export const MAX_NOTE_LENGTH = 4000
export const notesKey = (chapterId: number) => ['notes', chapterId] as const
export const noteCountsKey = (seriesId: number) => ['notes', 'counts', seriesId] as const

const validId = (id: number) => Number.isFinite(id) && id > 0

function syncManifest(qc: QueryClient, chapterId: number, notes: NoteDto[]) {
  const roots = notes.filter((n) => n.deleted === null)
  const noteCount = roots.length
  const notedPages = [...new Set(roots.flatMap((n) => (n.pageIndex === null ? [] : [n.pageIndex])))].sort((a, b) => a - b)
  qc.setQueryData<ReaderManifest>(['reader-manifest', chapterId], (old) => {
    if (!old) return old
    const same =
      old.noteCount === noteCount &&
      old.notedPages?.length === notedPages.length &&
      old.notedPages.every((p, i) => p === notedPages[i])
    return same ? old : { ...old, noteCount, notedPages }
  })
}

const notesQuery = (qc: QueryClient, chapterId: number) => ({
  queryKey: notesKey(chapterId),
  queryFn: async () => {
    const notes = await api<NoteDto[]>(`/chapters/${chapterId}/notes`)
    syncManifest(qc, chapterId, notes)
    return notes
  },
})

export function useChapterNotes(chapterId: number, enabled = true) {
  const qc = useQueryClient()
  return useQuery({ ...notesQuery(qc, chapterId), enabled: enabled && validId(chapterId), meta: { silent: true } })
}

export const useSeriesNoteCounts = (seriesId: number, enabled = true) =>
  useApiQuery<NoteCountDto[]>(noteCountsKey(seriesId), `/series/${seriesId}/notes/counts`, {
    enabled: enabled && validId(seriesId),
    meta: { silent: true },
  })

export const useSeriesIncognito = (seriesId: number, enabled: boolean) =>
  useQuery({
    queryKey: seriesDetailKey(seriesId),
    queryFn: () => api<SeriesDto>(`/series/${seriesId}`),
    enabled: enabled && validId(seriesId),
    staleTime: 60_000,
    meta: { silent: true },
    select: (series) => series.incognito === 'Full',
  })

export function refreshNotes(qc: QueryClient, seriesId: number, chapterId: number) {
  invalidateAll(qc, [notesKey(chapterId), noteCountsKey(seriesId)])
  if (qc.getQueryData(['reader-manifest', chapterId])) {
    void qc.fetchQuery({ ...notesQuery(qc, chapterId), staleTime: 0 }).catch(() => {})
  }
}

export function useNoteActions(chapterId: number, seriesId: number) {
  const qc = useQueryClient()
  const opts = { onSettled: () => refreshNotes(qc, seriesId, chapterId), meta: { silent: true } }
  const create = useApiMutation(
    (body: { body: string; pageIndex: number | null; visibility: NoteVisibility }) =>
      apiPost<NoteDto>(`/chapters/${chapterId}/notes`, body),
    opts,
  )
  const reply = useApiMutation(
    ({ rootId, body }: { rootId: number; body: string }) => apiPost<NoteDto>(`/notes/${rootId}/replies`, { body }),
    opts,
  )
  const update = useApiMutation(
    ({ id, patch }: { id: number; patch: NotePatch }) => apiPatch<NoteDto>(`/notes/${id}`, patch),
    opts,
  )
  const remove = useApiMutation((id: number) => apiDelete(`/notes/${id}`), opts)
  return { create, reply, update, remove }
}

export const notePage = (note: NoteDto, pageCount?: number): number | null =>
  note.pageIndex === null || (pageCount !== undefined && note.pageIndex >= pageCount) ? null : note.pageIndex
