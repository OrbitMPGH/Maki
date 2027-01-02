import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it } from 'vitest'
import type { ChapterDto } from '../../api/types'
import { useAnimeSpans } from './useAnimeSpans'
import type { SeriesPage } from './useSeriesPage'

it('folds a finished season once its chapters are here, not before', async () => {
  const chapters = Array.from({ length: 20 }, (_, i) => ({ id: i + 1, number: i + 1, hasFile: true }) as ChapterDto)
  const readStateFor = (c: ChapterDto) => ({ read: c.number! <= 10, watched: false })
  const series = { animeStart: 'Vol 1, Chap 1 (S1) / Vol 2, Chap 11 (S2)', animeEnd: 'Vol 1, Chap 10 (S1) / Vol 2, Chap 20 (S2)' }
  const page = (list: ChapterDto[] | undefined) =>
    ({ series, lastChapterNumber: 20, chapters: list, progressRows: [], readStateFor, seriesId: 1 }) as unknown as SeriesPage
  let folded: string[] = []
  function Probe({ at }: { at: SeriesPage }) {
    const spans = useAnimeSpans(at, false)
    folded = spans.animeSpans.filter((span) => spans.foldedSpans.has(span.key)).map((span) => span.label)
    return null
  }
  const root = createRoot(document.createElement('div'))
  // The seasons come with the summary, before the list does.
  await act(async () => root.render(<Probe at={page(undefined)} />))
  expect(folded).toEqual([])
  await act(async () => root.render(<Probe at={page(chapters)} />))
  expect(folded).toEqual(['S1'])
  await act(async () => root.unmount())
})
