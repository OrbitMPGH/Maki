import { plural, t } from '@lingui/core/macro'
import { useCreateBackup, useDownloadChapters, usePauseQueue, useRateSeries, useRefreshSeries, useResumeQueue } from '../../api/hooks'
import { untilText } from '../../api/queue'
import { useRatingFormat } from '../../api/ratings'
import { useMarkRead } from '../../api/reader'
import type { SeriesDto } from '../../api/types'
import { useStableActions } from '../../lib/useStableActions'
import type { ActionDone } from './paletteActions'

export type PauseFor = 'manual' | 'hour' | 'tomorrow'

const MORNING_HOUR = 8

/** The same three as `QueuePause` offers. */
function pauseEnd(choice: PauseFor): string | undefined {
  if (choice === 'manual') return undefined
  const end = new Date()
  if (choice === 'hour') end.setHours(end.getHours() + 1)
  else {
    end.setDate(end.getDate() + 1)
    end.setHours(MORNING_HOUR, 0, 0, 0)
  }
  return end.toISOString()
}

const pausedText = (until: string | null | undefined) => {
  if (!until) return t`Downloads paused`
  const time = untilText(until)
  return t`Downloads paused until ${time}`
}

/**
 * The work behind the actions, each with what its toast says. It stays with the window's shell, so work that
 * was started is seen through when the window is closed over it. Every failure rejects and says nothing itself.
 */
export function useDoer() {
  const silent = { silent: true }
  const pause = usePauseQueue(silent)
  const resume = useResumeQueue(silent)
  const backup = useCreateBackup(silent)
  const refresh = useRefreshSeries(silent)
  const download = useDownloadChapters(silent)
  const rateSeries = useRateSeries(silent)
  const markRead = useMarkRead()
  const { format } = useRatingFormat()

  return useStableActions({
    pause: async (choice: PauseFor): Promise<ActionDone> => {
      const { all } = await pause.mutateAsync({ resumeAt: pauseEnd(choice) })
      return { did: pausedText(all?.until), undo: () => resume.mutateAsync(undefined) }
    },
    resume: async (until: string | null): Promise<ActionDone> => {
      await resume.mutateAsync(undefined)
      return { did: t`Downloads resumed`, undo: () => pause.mutateAsync({ resumeAt: until ?? undefined }) }
    },
    backUp: async (): Promise<ActionDone> => {
      await backup.mutateAsync()
      return { did: t`Backup created` }
    },
    check: async (series: SeriesDto): Promise<ActionDone> => {
      const { newChapters } = await refresh.mutateAsync(series.id)
      return {
        name: series.displayTitle,
        did: plural(newChapters, { one: 'Refreshed, # new chapter', other: 'Refreshed, # new chapters' }),
      }
    },
    download: async (series: SeriesDto, chapterId: number): Promise<ActionDone> => {
      const { queued, error } = await download.mutateAsync([chapterId])
      if (error) throw new Error(error)
      return {
        name: series.displayTitle,
        did: queued > 0 ? plural(queued, { one: 'Queued # chapter', other: 'Queued # chapters' }) : t`Already queued`,
      }
    },
    markRead: async (series: SeriesDto, chapterIds: number[]): Promise<ActionDone> => {
      const { updated, undo } = await markRead(series.id, chapterIds)
      // The server can only mark a chapter whose pages it can count.
      if (updated === 0) throw new Error(t`Nothing was marked read. The files are missing or can't be opened.`)
      return {
        name: series.displayTitle,
        cover: series.coverUrl,
        did: plural(updated, { one: 'Marked read: # chapter', other: 'Marked read: # chapters' }),
        undo,
      }
    },
    rate: (series: SeriesDto, value: number) =>
      new Promise<ActionDone>((done, failed) =>
        rateSeries.rate(
          series,
          value,
          (soFar, undo) => {
            const rating = format(value)
            done({
              name: series.displayTitle,
              cover: series.coverUrl,
              did: soFar ? t`Rated ${rating}/10 so far` : t`Rated ${rating}/10`,
              undo: undo ?? undefined,
            })
          },
          failed,
        ),
      ),
  })
}

export type Doer = ReturnType<typeof useDoer>
