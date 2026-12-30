import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it } from 'vitest'
import { makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderEnding, ReaderManifest } from '../../api/reader'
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

it('is the same object until the answer changes', async () => {
  const [first, second] = await stopsFor([[chapter], [chapter]])
  expect(second).toBe(first)
})
