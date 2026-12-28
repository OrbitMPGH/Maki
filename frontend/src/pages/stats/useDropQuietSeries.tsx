import { useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useLingui } from '@lingui/react/macro'
import { api } from '../../api/client'
import { errorText } from '../../api/errorText'
import { readingStatusVersion, useSetReadingStatus, type BehaviourSeries } from '../../api/hooks'
import type { SeriesDto } from '../../api/types'
import type { ReadingStatus } from '../../components/ui/status'
import { notifications } from '../../lib/toast'

/** The quiet series still waiting for an answer, the one left longest first. */
export function quietOrder(items: BehaviourSeries[], dropped: ReadonlySet<number>): BehaviourSeries[] {
  return items
    .filter((item) => !dropped.has(item.seriesId))
    .sort((a, b) => (a.lastReadAt ?? '').localeCompare(b.lastReadAt ?? '') || a.seriesId - b.seriesId)
}

/**
 * Marks series as dropped at once, with an Undo that puts back the status each one had. `dropped`
 * holds the ones just marked, so they leave the page before the new figures arrive. `listed` is what
 * the figures name now: once they leave one out, a later answer that names it again is right.
 */
export function useDropQuietSeries(listed: BehaviourSeries[] | undefined) {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const setStatus = useSetReadingStatus()
  const [dropped, setDropped] = useState<ReadonlySet<number>>(new Set())
  if (listed && dropped.size > 0) {
    const open = listed.filter((item) => dropped.has(item.seriesId))
    if (open.length < dropped.size) setDropped(new Set(open.map((item) => item.seriesId)))
  }

  const mark = (seriesId: number, on: boolean) =>
    setDropped((prev) => {
      const next = new Set(prev)
      if (on) next.add(seriesId)
      else next.delete(seriesId)
      return next
    })
  const refresh = () =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: ['stats', 'standing'] }),
      queryClient.invalidateQueries({ queryKey: ['reading-behaviour'] }),
    ])

  const drop = async ({ seriesId, title: seriesTitle, coverUrl }: BehaviourSeries) => {
    mark(seriesId, true)
    let previous: ReadingStatus
    try {
      const series = await queryClient.fetchQuery({
        queryKey: ['series', seriesId],
        queryFn: () => api<SeriesDto>(`/series/${seriesId}`),
      })
      previous = series.readingStatus as ReadingStatus
      await setStatus.mutateAsync({ seriesId, status: 'Dropped' })
    } catch (error) {
      mark(seriesId, false)
      const reason = errorText(error)
      notifications.show({ color: 'var(--danger)', message: t`Could not update ${seriesTitle}: ${reason}` })
      return
    }
    void refresh()
    const applied = readingStatusVersion(seriesId)
    notifications.undo({
      name: seriesTitle,
      cover: coverUrl,
      did: t`Dropped`,
      onUndo: async () => {
        // Another status change since this toast appeared wins.
        if (readingStatusVersion(seriesId) !== applied) return
        await setStatus.mutateAsync({ seriesId, status: previous })
        await refresh()
        mark(seriesId, false)
      },
    })
  }

  return { dropped, drop }
}
