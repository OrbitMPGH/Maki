import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { SeriesEnding } from '../../api/types'
import type { ReadingShown } from '../../components/series/readingShown'
import { reduceMotion } from '../../lib/a11yPrefs'
import { clearTabState } from '../../lib/pageState'
import { noteReading, noteRoute, peekReturn, rememberShown } from '../../lib/shownProgress'
import { useReadingReturn } from './useReadingReturn'

vi.mock('../../lib/a11yPrefs', async (original) => ({
  ...(await original<typeof import('../../lib/a11yPrefs')>()),
  reduceMotion: vi.fn(() => false),
}))

type Live = Parameters<typeof useReadingReturn>[0]

const finished: SeriesEnding = { state: 'finished', last: null, seconds: null, sittings: null, first: null, reread: null }
const old: Live = {
  seriesId: 7,
  ready: true,
  read: 8,
  readable: 10,
  continueAt: { chapterId: 9, page: 0 },
  readName: 'Read Ch. 9',
  nextChapter: 'Ch. 9',
  foot: { finishedAt: null, estimate: null },
  ending: null,
}
const further: Live = { ...old, read: 9, continueAt: { chapterId: 10, page: 0 }, readName: 'Read Ch. 10', nextChapter: 'Ch. 10' }
const last: Live = { ...old, read: 10, continueAt: null, readName: 'Read', nextChapter: null, foot: { finishedAt: '2026-12-28T10:00:00Z', estimate: null }, ending: finished }

/** What the page drew, oldest first. */
let drawn: ReadingShown[] = []
const now = () => drawn.at(-1)!
function Page({ live }: { live: Live }) {
  drawn.push(useReadingReturn(live))
  return null
}

const client = new QueryClient()
let root: Root
const show = (live: Live) =>
  act(async () =>
    root.render(
      <QueryClientProvider client={client}>
        <Page live={live} />
      </QueryClientProvider>,
    ),
  )
const wait = (ms: number) => act(async () => vi.advanceTimersByTimeAsync(ms))
function readerClosed() {
  noteRoute('/series/7', '/read/9')
  noteReading(7)
  noteRoute('/read/9', '/series/7')
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.mocked(reduceMotion).mockReturnValue(false)
  drawn = []
  root = createRoot(document.createElement('div'))
  rememberShown(7, { read: 8, readable: 10, nextChapterId: 9, page: 0 })
})
afterEach(async () => {
  await act(async () => root.unmount())
  clearTabState()
  vi.useRealTimers()
})

it('opens as it was left, then moves once to what is true now', async () => {
  readerClosed()
  await show(old)
  expect(drawn.every((d) => d.read === 8 && d.held)).toBe(true)
  await show(further)
  expect(now()).toMatchObject({ read: 8, readName: 'Read Ch. 9', held: true })
  await wait(300)
  expect(now()).toMatchObject({ read: 9, from: 8, was: { readName: 'Read Ch. 9' }, readName: 'Read Ch. 10', held: false })
  await wait(1300)
  expect(now()).toMatchObject({ read: 9, from: null, was: null })
})

it('keeps the old values for as long as the new ones take', async () => {
  readerClosed()
  await show(old)
  await wait(2000)
  expect(now()).toMatchObject({ read: 8, held: true })
  await show(further)
  await wait(50)
  expect(now()).toMatchObject({ read: 9, from: 8 })
})

it('gives up waiting when nothing was read', async () => {
  readerClosed()
  await show(old)
  await wait(3300)
  expect(now()).toMatchObject({ read: 8, from: null, held: false })
})

it('plays the end of a series in order, once', async () => {
  readerClosed()
  await show(old)
  await show(last)
  expect(now().ending).toBeNull()
  await wait(260)
  expect(now()).toMatchObject({ read: 10, from: 8, stage: 0, finishing: true, ending: null, readName: 'Read Ch. 9', foot: old.foot })
  await wait(310)
  expect(now()).toMatchObject({ stage: 1, ending: finished })
  await wait(90)
  expect(now()).toMatchObject({ stage: 2, readName: 'Read', foot: last.foot })
  await wait(320)
  expect(now()).toMatchObject({ stage: 3, finishing: true })
  await wait(1000)
  expect(now()).toMatchObject({ stage: 3, finishing: false, from: null })

  drawn = []
  await act(async () => root.unmount())
  root = createRoot(document.createElement('div'))
  await show(last)
  await wait(3000)
  expect(drawn.every((d) => !d.finishing && d.stage === 3 && d.ending === finished)).toBe(true)
})

it('is simply there with reduced motion, and after a mark by hand', async () => {
  vi.mocked(reduceMotion).mockReturnValue(true)
  readerClosed()
  await show(old)
  await show(last)
  await wait(50)
  expect(now()).toMatchObject({ read: 10, held: false, ending: finished })
  await wait(3000)
  expect(drawn.every((d) => !d.finishing && d.from === null && d.stage === 3)).toBe(true)

  vi.mocked(reduceMotion).mockReturnValue(false)
  drawn = []
  await show(old)
  await show(last)
  await wait(3000)
  expect(drawn.every((d) => !d.finishing && d.from === null && !d.held)).toBe(true)
})

it('never says a chapter was read when one was marked unread meanwhile', async () => {
  readerClosed()
  await show(old)
  await show({ ...old, read: 5 })
  await wait(300)
  expect(now()).toMatchObject({ read: 5, from: null, held: false })
})

it('remembers what it showed at rest, for the next return', async () => {
  await show(further)
  readerClosed()
  expect(peekReturn(7)).toEqual({ read: 9, readable: 10, nextChapterId: 10, page: 0 })
})
