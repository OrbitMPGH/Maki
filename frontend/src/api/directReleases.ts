import { useMutation, useQueryClient } from '@tanstack/react-query'
import { t as now } from '@lingui/core/macro'
import { apiPost, useApiQuery } from './apiHelpers'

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
  return useApiQuery<DirectReleaseDto[]>(['direct-releases', seriesId], `/release/direct?seriesId=${seriesId}`, {
    enabled,
    meta: { silent: true },
  })
}

export function useBlockDirectRelease(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ guid, blocked }: { guid: string; blocked: boolean }) =>
      apiPost<void>(`/release/direct/${blocked ? 'block' : 'unblock'}`, { seriesId, guid }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['direct-releases', seriesId] }),
  })
}

type Span = readonly [start: number, end: number]

/** Past this many pieces a list of ranges is harder to read than its ends. */
const MAX_PIECES = 3

/** "1-4, 6", or "1-24 with gaps" once the pieces are too many to list. Null for no spans. */
function rangesText(spans: Span[]): string | null {
  const pieces: [number, number][] = []
  for (const [start, end] of [...spans].sort((a, b) => a[0] - b[0])) {
    const last = pieces.at(-1)
    // The next whole number carries a run on, and so does a part of the last one: 2.5 after 1 leaves 2 out.
    if (last && (start <= last[1] || start === Math.floor(last[1]) + 1 || Math.floor(start) === Math.floor(last[1]))) last[1] = Math.max(last[1], end)
    else pieces.push([start, end])
  }
  if (pieces.length === 0) return null
  const text = ([start, end]: Span) => (start === end ? String(start) : `${start}-${end}`)
  if (pieces.length <= MAX_PIECES) return pieces.map(text).join(', ')
  const range = text([pieces[0][0], pieces[pieces.length - 1][1]])
  return now`${range} with gaps`
}

/** The volume numbers a list of releases holds, each once however many uploads there are. */
export function volumeCount(releases: Pick<DirectReleaseDto, 'volumeStart' | 'volumeEnd'>[]): number {
  const volumes = new Set<number>()
  for (const { volumeStart, volumeEnd } of releases) {
    if (volumeStart === null) continue
    for (let v = volumeStart; v <= (volumeEnd ?? volumeStart); v++) volumes.add(v)
  }
  return volumes.size
}

/** "Vol. 1-4, 6" over a whole list, or null when none of them names a volume. */
export function volumesText(releases: Pick<DirectReleaseDto, 'volumeStart' | 'volumeEnd'>[]): string | null {
  const range = rangesText(
    releases.flatMap((r) => (r.volumeStart === null ? [] : [[r.volumeStart, r.volumeEnd ?? r.volumeStart] as const])),
  )
  return range === null ? null : now`Vol. ${range}`
}

function chaptersText(chapters: number[]): string | null {
  const range = rangesText(chapters.map((c) => [c, c] as const))
  return range === null ? null : now`Ch. ${range}`
}

/** The chapters a list of releases is known to hold, "Ch. 1-90, 95-102", or null when none is. */
export function confirmedChaptersText(releases: Pick<DirectReleaseDto, 'chapters' | 'contents'>[]): string | null {
  return chaptersText(releases.flatMap((r) => (r.contents === 'confirmed' ? r.chapters : [])))
}

/** "Vol. 3 · Ch. 17-24", without the chapters while they are not known to be the series' own. */
export function releaseCoverageText(release: DirectReleaseDto): string | null {
  const { chapters, contents } = release
  const parts = [volumesText([release])]
  // A name that gives only a chapter range has nothing else to go by.
  if (chapters.length > 0 && (contents === 'confirmed' || parts[0] === null)) {
    parts.push(chaptersText(chapters))
  }
  return parts.filter((p) => p !== null).join(' · ') || null
}
