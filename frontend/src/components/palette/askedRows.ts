import { plural, t } from '@lingui/core/macro'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useMemo } from 'react'
import type { SeriesDto } from '../../api/types'
import { useAuth } from '../../auth/AuthProvider'
import { serverChapterLabel } from '../../format'
import { IconBook, IconChecks, IconDownload, IconRefresh, IconStar } from '../../lib/icons'
import { isArchived } from '../../lib/series'
import type { Asked } from './asked'
import { chapterByNumberQuery, type NumberedChapter } from './chapterByNumber'
import type { ActionDone, PaletteAction } from './paletteActions'
import type { Part, Press, Row } from './rows'
import type { Doer } from './useDoer'

const ROW = 'asked'

interface Hands {
  doer: Doer
  go: (press: Extract<Press, { to: string }>) => void
  /** Does something that takes a moment, with the row's own sign of it. */
  work: (key: string, run: () => Promise<ActionDone | void>) => void
  start: (key: string, action: PaletteAction) => void
}

/** The row for "kubo 54", "kubo read to 54", "rate kubo" and "check kubo". */
export function useAskedRow(
  asked: Asked | null,
  series: SeriesDto | undefined,
  rested: boolean,
  { doer, go, work, start }: Hands,
  locale: string,
): Row | null {
  const { can } = useAuth()
  const queryClient = useQueryClient()
  const number = asked?.number ?? null
  const marks = asked?.verb === 'mark'
  const { data } = useQuery({
    ...chapterByNumberQuery(series?.id ?? 0, number ?? 0, asked?.volume ?? null, marks),
    enabled: series !== undefined && number !== null && rested,
  })
  const canDownload = can('DownloadChapters')
  const canCheck = can('EditMetadata')

  return useMemo(() => {
    if (!asked || !series) return null
    const { displayTitle: title } = series
    const row = (look: { icon: typeof IconBook; title: string; line?: string }, part: Omit<Part, 'id' | 'label'>, reads?: number): Row => ({
      look: 'action',
      key: ROW,
      section: null,
      ...look,
      parts: [{ id: 'do', label: look.title, ...part }],
      ctrl: { does: 'series', press: { to: `/series/${series.id}` } },
      reads,
    })

    if (asked.verb === 'rate') {
      const step = { kind: 'rate', seriesId: series.id } as const
      const action = { id: 'rate', words: [], title: '', icon: IconStar, allowed: true, step }
      return row({ icon: IconStar, title: t`Rate ${title}` }, { does: 'choose', press: { act: () => start(ROW, action) } })
    }
    if (asked.verb === 'check') {
      if (!canCheck || isArchived(series)) return null
      return row(
        { icon: IconRefresh, title: t`Check ${title} for chapters` },
        { does: 'do', press: { act: () => work(ROW, () => doer.check(series)) } },
      )
    }
    if (number === null) return null

    const typedLabel = serverChapterLabel(asked.volume === null ? `Ch.${number}` : `Vol.${asked.volume} Ch.${number}`)
    const chapters = { to: `/series/${series.id}?tab=chapters` }
    const mark = async (found: NumberedChapter | null) => {
      const ids = found?.unreadUpTo ?? []
      if (ids.length > 0) return doer.markRead(series, ids)
      go(chapters)
    }
    const read = async (found: NumberedChapter | null) =>
      go(found?.onDisk ? { to: `/read/${found.chapterId}` } : chapters)
    // Enter can come before the answer: then the answer is waited for, and does what its row would.
    const ask = (then: (found: NumberedChapter | null) => Promise<ActionDone | void>): Press => ({
      act: () =>
        work(ROW, async () =>
          then(await queryClient.fetchQuery(chapterByNumberQuery(series.id, number, asked.volume, marks))),
        ),
    })

    if (data === null) {
      return row(
        { icon: IconBook, title: t`${typedLabel} isn't in the list`, line: title },
        { does: 'open', press: chapters },
      )
    }
    const chapter = data ? serverChapterLabel(data.label) : typedLabel
    if (marks) {
      const count = data?.unreadUpTo?.length
      const line =
        count === undefined
          ? title
          : count === 0
            ? t`${title}, nothing left to mark`
            : plural(count, { one: `${title}, marks # chapter`, other: `${title}, marks # chapters` })
      return row(
        { icon: IconChecks, title: t`Mark read up to ${chapter}`, line },
        count === 0
          ? { does: 'open', press: chapters }
          : { does: 'do', press: data ? { act: () => work(ROW, () => mark(data)) } : ask(mark) },
      )
    }
    if (data && !data.onDisk) {
      const missing = t`${chapter} isn't on disk`
      if (!canDownload) return row({ icon: IconBook, title: missing, line: title }, { does: 'open', press: chapters })
      const download: Part = {
        id: 'do',
        label: t`Download`,
        icon: IconDownload,
        does: 'do',
        press: { act: () => work(ROW, () => doer.download(series, data.chapterId)) },
      }
      const open: Part = { id: 'chapters', label: t`Chapters`, does: 'open', press: chapters }
      return { ...row({ icon: IconDownload, title: missing, line: title }, download), parts: [download, open] }
    }
    const page = data && data.page > 0 && data.pageCount > 0 ? data.page + 1 : null
    const pageCount = data?.pageCount ?? 0
    return row(
      {
        icon: IconBook,
        title: t`Read ${chapter}`,
        line: page === null ? title : t`${title}, page ${page} of ${pageCount}`,
      },
      { does: 'read', press: data ? { to: `/read/${data.chapterId}` } : ask(read) },
      data?.chapterId,
    )
  }, [asked, series, number, marks, data, canDownload, canCheck, doer, go, work, start, queryClient, locale])
}
