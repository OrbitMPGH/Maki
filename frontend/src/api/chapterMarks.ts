import { useMutation } from '@tanstack/react-query'
import { apiPost, apiPut, useApiMutation, useApiQuery } from './apiHelpers'
import { apiRootNow } from './client'
import { avifParam, avifSupportNow } from '../lib/avifSupport'

export interface MarkedChapterDto {
  id: number
  number: number
  volume: number | null
  title: string | null
  /** Zero-based first page in the file; null when nothing says where the chapter starts. */
  page: number | null
}

export interface ChapterMarksDto {
  fileName: string
  pageCount: number
  /** Identifies the file behind the thumbnails, so they can be cached until it changes. */
  version: string
  /** The number printed on each page as its file name gives it, or null when the names do not count. */
  pages: string[] | null
  from: 'none' | 'pageNames' | 'marked'
  chapters: MarkedChapterDto[]
  /** Goes back with a save, which is refused when somebody saved other marks since. */
  marks: string
}

export interface ChapterStartDto {
  chapter: number
  page: number
}

export interface ChapterStartsSuggestion {
  from: 'none' | 'folders' | 'contentsPage'
  /** Zero-based position of the contents page the starts were read from. */
  contentsPage: number | null
  /** `confirmed` is false for a start only the contents page speaks for. */
  starts: (ChapterStartDto & { confirmed: boolean })[]
}

const base = (fileId: number) => `/chapterfile/${fileId}/marks`

/** Dropped once the window closes, so opening it again never starts from the marks before a save. */
export function useChapterMarks(fileId: number | null) {
  return useApiQuery<ChapterMarksDto>(['chapter-marks', fileId], base(fileId ?? 0), {
    enabled: fileId !== null,
    staleTime: Infinity,
    gcTime: 0,
  })
}

/** Reads the first pages of the file when their names say nothing, which can take a while. Saves nothing. */
export function useSuggestChapterStarts() {
  return useMutation({ mutationFn: (fileId: number) => apiPost<ChapterStartsSuggestion>(`${base(fileId)}/suggest`) })
}

/** No starts leaves the file to its page names again. Moves every reader's progress, bookmarks and notes along. */
export function useSaveChapterMarks() {
  return useApiMutation(
    ({ fileId, ...body }: { fileId: number; pageCount: number; starts: ChapterStartDto[]; marks: string }) => apiPut<void>(base(fileId), body),
    {
      invalidates: [
        'series-files',
        'chapters',
        'series',
        'reader-manifest',
        'reader-ending',
        'reader-credits',
        'reader-recap',
        'reader-progress',
        'reader-continue',
        'reader-bookmarks',
        'notes',
        'home',
      ],
    },
  )
}

export function marksThumbUrl(fileId: number, page: number, version: string): string | null {
  const root = apiRootNow()
  return root === null ? null : `${root}${base(fileId)}/thumb/${page}?v=${encodeURIComponent(version)}`
}

/** The page as the reader shows it, by its position in the file. */
export function marksPageUrl(fileId: number, page: number, version: string): string | null {
  const root = apiRootNow()
  const avif = avifSupportNow()
  if (root === null || avif === null) return null
  const query = [`v=${encodeURIComponent(`${fileId}-${version}`)}`, avifParam(avif)].filter(Boolean).join('&')
  return `${root}/reader/file/${fileId}/page/${page}?${query}`
}
