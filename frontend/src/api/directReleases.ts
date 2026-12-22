import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { t as now } from '@lingui/core/macro'
import { api } from './client'

/** The `protocol` of a release, proposal or queue row that Maki downloads from a linked source itself. */
export const DIRECT_PROTOCOL = 'direct'

/** What the chapter numbers inside an archive are worth. Only `confirmed` ones are the series' own. */
export type ReleaseContents = 'confirmed' | 'unconfirmed' | 'ambiguous' | 'noMarkers' | 'unread'

/** A volume archive a linked source hosts (Madokami). Grabbed whole by its `guid`, like a torrent. */
export interface DirectReleaseDto {
  guid: string
  mappingId: number
  title: string
  size: number | null
  uploadedAt: string | null
  language: string
  volumeStart: number | null
  volumeEnd: number | null
  chapters: number[]
  contents: ReleaseContents
  queued: boolean
  imported: boolean
  blocked: boolean
}

export function useDirectReleases(seriesId: number, enabled: boolean) {
  return useQuery({
    queryKey: ['direct-releases', seriesId],
    queryFn: () => api<DirectReleaseDto[]>(`/release/direct?seriesId=${seriesId}`),
    enabled,
    meta: { silent: true },
  })
}

export function useBlockDirectRelease(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ guid, blocked }: { guid: string; blocked: boolean }) =>
      api<void>(`/release/direct/${blocked ? 'block' : 'unblock'}`, {
        method: 'POST',
        body: JSON.stringify({ seriesId, guid }),
      }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['direct-releases', seriesId] }),
  })
}

function rangeText(start: number, end: number): string {
  return start === end ? String(start) : `${start}-${end}`
}

/** "Vol. 1-24" over a whole list, or null when none of them names a volume. */
export function volumesText(releases: Pick<DirectReleaseDto, 'volumeStart' | 'volumeEnd'>[]): string | null {
  const starts = releases.flatMap((r) => (r.volumeStart === null ? [] : [r.volumeStart]))
  if (starts.length === 0) return null
  const range = rangeText(Math.min(...starts), Math.max(...releases.map((r) => r.volumeEnd ?? r.volumeStart ?? 0)))
  return now`Vol. ${range}`
}

/** "Vol. 3 · Ch. 17-24", without the chapters while they are not known to be the series' own. */
export function releaseCoverageText(release: DirectReleaseDto): string | null {
  const { chapters, contents } = release
  const parts = [volumesText([release])]
  // A name that gives only a chapter range has nothing else to go by.
  if (chapters.length > 0 && (contents === 'confirmed' || parts[0] === null)) {
    const range = rangeText(chapters[0], chapters[chapters.length - 1])
    parts.push(now`Ch. ${range}`)
  }
  return parts.filter((p) => p !== null).join(' · ') || null
}
