import { Activity, act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { clearTabState } from './pageState'
import { noteReading, noteRoute, peekReturn, rememberShown, useReturn, type Return, type Shown } from './shownProgress'

const before: Shown = { read: 3, readable: 10, nextChapterId: 44, page: 0 }

/** Every answer a page drew with, oldest first. */
let answers: (Return | null)[] = []
const froms = () => answers.map((answer) => answer?.from ?? null)
function Page({ id = 7 }: { id?: number }) {
  answers.push(useReturn(id))
  return null
}

let root: Root
const show = (node: React.ReactNode) => act(async () => root.render(node))
const later = () => act(async () => vi.advanceTimersByTimeAsync(10))
/** Opens the reader from `from`, reads a chapter of each series, and leaves for `to`. */
function read(ids: number[], to = '/series/7', from = '/series/7') {
  noteRoute(from, '/read/44')
  for (const id of ids) noteReading(id)
  noteRoute('/read/44', '/read/45')
  noteRoute('/read/45', to)
}

beforeEach(() => {
  vi.useFakeTimers()
  answers = []
  root = createRoot(document.createElement('div'))
  rememberShown(7, before)
})
afterEach(async () => {
  await act(async () => root.unmount())
  clearTabState()
  vi.useRealTimers()
})

it('has the values from before the chapter in the very first draw after the reader', async () => {
  read([7])
  await show(<Page />)
  expect(froms()[0]).toEqual(before)
  await later()
  expect(froms().at(-1)).toEqual(before)
})

it('keeps the values from before while the page shows the new ones', async () => {
  read([7])
  await show(<Page />)
  rememberShown(7, { read: 4, readable: 10, nextChapterId: 45, page: 0 })
  await show(<Page />)
  expect(froms().at(-1)).toEqual(before)
})

it('is null again after done', async () => {
  read([7])
  await show(<Page />)
  await act(async () => answers.at(-1)!.done())
  expect(froms().at(-1)).toBeNull()
})

it('answers every part that opens with the page, and none that opens later', async () => {
  read([7])
  await show([<Page key="a" />, <Page key="b" />])
  expect(froms().slice(0, 2)).toEqual([before, before])
  await later()
  answers = []
  await show([<Page key="a" />, <Page key="b" />, <Page key="c" />])
  expect(froms().filter((from) => from === null)).toHaveLength(1)
})

it('waits for a page whose first draw comes late', async () => {
  read([7])
  await later()
  await show(<Page />)
  expect(froms()[0]).toEqual(before)
})

it('is null on a first visit', async () => {
  await show(<Page />)
  expect(froms()).toEqual([null])
})

it('is null when a link leads there from anywhere but the reader', async () => {
  noteRoute('/library', '/series/7')
  await show(<Page />)
  expect(froms()).toEqual([null])
})

it('is null when another page was opened after the reader', async () => {
  read([7], '/library')
  noteRoute('/library', '/series/7')
  await show(<Page />)
  expect(froms()).toEqual([null])
})

it('is null for a series the reader had no chapter of', async () => {
  rememberShown(8, before)
  read([8])
  await show(<Page />)
  expect(froms()).toEqual([null])
})

it('is null for a series no page has shown yet', async () => {
  read([9])
  await show(<Page id={9} />)
  expect(froms()).toEqual([null])
})

it('knows each series that was read, not only the last one', async () => {
  rememberShown(8, { ...before, read: 1 })
  read([7, 8], '/home')
  await show([<Page key="a" />, <Page key="b" id={8} />])
  expect(froms().slice(0, 2)).toEqual([before, { ...before, read: 1 }])
})

it('stays null after a mark by hand', async () => {
  noteRoute('/library', '/series/7')
  await show(<Page />)
  rememberShown(7, { ...before, read: 4 })
  await show(<Page />)
  expect(froms().every((from) => from === null)).toBe(true)
})

it('answers a kept page when it is shown again, and not the next time', async () => {
  const kept = (mode: 'visible' | 'hidden') => (
    <Activity mode={mode}>
      <Page />
    </Activity>
  )
  await show(kept('visible'))
  await show(kept('hidden'))
  read([7], '/home', '/home')
  await show(kept('visible'))
  expect(froms().at(-1)).toEqual(before)
  await later()
  await show(kept('hidden'))
  noteRoute('/home', '/library')
  noteRoute('/library', '/home')
  answers = []
  await show(kept('visible'))
  expect(froms().at(-1)).toBeNull()
})

it('answers through the start address, which only leads on', async () => {
  read([7], '/')
  noteRoute('/', '/home')
  await show(<Page />)
  expect(froms()[0]).toEqual(before)
})

it('follows a page that moves on to another series', async () => {
  read([7])
  await show(<Page />)
  await show(<Page id={8} />)
  expect(froms().at(-1)).toBeNull()
})

it('keeps the newest 50 series', async () => {
  for (let id = 100; id < 150; id++) rememberShown(id, before)
  read([7, 149])
  await show([<Page key="a" />, <Page key="b" id={149} />])
  expect(froms().slice(0, 2)).toEqual([null, before])
})

it('survives a reload of the app inside the reader, and gives nothing after a reload elsewhere', async () => {
  vi.resetModules()
  const reloaded = await import('./shownProgress')
  expect(reloaded.peekReturn(7)).toBeNull()
  reloaded.noteReading(7)
  reloaded.noteRoute('/read/44', '/series/7')
  expect(reloaded.peekReturn(7)).toEqual(before)
})

it('forgets everything when somebody else signs in', async () => {
  clearTabState()
  expect(sessionStorage.getItem('maki-shown')).toBeNull()
  read([7])
  await show(<Page />)
  expect(froms()).toEqual([null])
})

it('keeps what Home showed apart from what the page of the series showed', async () => {
  const home: Shown = { read: 0, readable: 45, nextChapterId: 41, page: 8 }
  rememberShown(7, home, true)
  read([7], '/home', '/home')
  expect(peekReturn(7)).toEqual(before)
  expect(peekReturn(7, true)).toEqual(home)
})
