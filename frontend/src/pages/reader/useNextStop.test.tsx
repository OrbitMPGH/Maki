import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, expect, it } from 'vitest'
import { makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderEnding, ReaderManifest } from '../../api/reader'
import { passSeries, resetSitting, type Sitting } from '../../lib/sitting'
import { useNextStop, type NextStop } from './useNextStop'

async function stopsFor(steps: [ReaderManifest | undefined, ReaderEnding?][]) {
  const seen: (NextStop | null)[] = []
  function Probe({ manifest, ending }: { manifest?: ReaderManifest; ending?: ReaderEnding }) {
    seen.push(useNextStop(manifest, ending))
    return null
  }
  const root = createRoot(document.createElement('div'))
  for (const [manifest, ending] of steps) await act(async () => root.render(<Probe manifest={manifest} ending={ending} />))
  await act(async () => root.unmount())
  return seen
}

const chapter = makeManifest({
  chapterId: 5,
  seriesId: 1,
  number: 5,
  nextChapterId: 8,
  nextChapterLabel: 'Chapter 8',
  nextChapterNumber: 8,
})
const last = makeManifest({ chapterId: 5, seriesId: 1, number: 5 })
const landed = { nextChapterId: 6, nextChapterLabel: 'Chapter 6', nextChapterNumber: 6 } as ReaderEnding

it('names the next chapter and the ones it passes over', async () => {
  const [stop] = await stopsFor([[chapter]])
  expect(stop).toMatchObject({ chapterId: 8, label: 'Chapter 8', number: 8, seriesId: 1, skips: [6, 7], sameSeries: true })
  expect(stop!.seriesTitle).toBe(chapter.seriesTitle)
})

it('has none before the page list, or after the last chapter', async () => {
  expect(await stopsFor([[undefined], [last]])).toEqual([null, null])
})

it('takes the end screen\'s answer over the page list, also when that one has a chapter less', async () => {
  const [found, gone] = await stopsFor([
    [last, landed],
    [chapter, { ...landed, nextChapterId: null } as ReaderEnding],
  ])
  expect(found).toMatchObject({ chapterId: 6, label: 'Chapter 6', skips: null })
  expect(gone).toBeNull()
})

const chapterOf = (id: number) => ({ id, label: `Ch.${id}`, number: id, end: null, page: 0, pageCount: 0, seconds: null })
const sitting = (): Sitting => ({
  startedAt: Date.now(),
  usedAt: Date.now(),
  series: [
    { id: 1, title: 'One', coverUrl: null, chapters: [chapterOf(5), chapterOf(8)] },
    { id: 2, title: 'Two', coverUrl: '/two.jpg', chapters: [chapterOf(20)] },
    { id: 3, title: 'Three', coverUrl: null, chapters: [chapterOf(30)] },
  ],
  done: [],
  current: 5,
  seconds: 0,
  whole: true,
})
afterEach(() => resetSitting())

it('goes through a sitting, from one series into the next', async () => {
  resetSitting(sitting())
  const [inside, across] = await stopsFor([[chapter], [makeManifest({ chapterId: 8, seriesId: 1, number: 8, nextChapterId: 9 })]])
  expect(inside).toMatchObject({ chapterId: 8, sameSeries: true, skips: null })
  expect(across).toMatchObject({ chapterId: 20, seriesId: 2, seriesTitle: 'Two', coverUrl: '/two.jpg', sameSeries: false, skips: null })
})

it('passes over a skipped series, and stops at the end of the sitting whatever the series still has', async () => {
  const at8 = makeManifest({ chapterId: 8, seriesId: 1, number: 8, nextChapterId: 9 })
  resetSitting({ ...sitting(), done: [5, 8], current: 8 })
  passSeries(2)
  expect((await stopsFor([[at8]]))[0]).toMatchObject({ chapterId: 30 })
  passSeries(3)
  expect(await stopsFor([[at8]])).toEqual([null])
})

it('follows the series in a chapter that is not in the sitting', async () => {
  resetSitting(sitting())
  const [stop] = await stopsFor([[makeManifest({ chapterId: 4, seriesId: 1, number: 4, nextChapterId: 5, nextChapterNumber: 5 })]])
  expect(stop).toMatchObject({ chapterId: 5, sameSeries: true })
})

it('is the same object until the answer changes', async () => {
  const [first, second] = await stopsFor([[chapter], [chapter]])
  expect(second).toBe(first)
})
