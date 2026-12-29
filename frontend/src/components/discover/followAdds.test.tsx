import { act } from 'react'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { QueryClient } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { createRoot, type Root } from 'react-dom/client'

const hub = vi.hoisted(() => ({
  handlers: new Map<string, (payload: unknown) => void>(),
  up: () => {},
  old: (_: unknown): boolean => false,
}))
vi.mock('../../api/signalr', () => ({
  useHubConnected: () => true,
  stopConnection: () => {},
  onHubEvent: (name: string, handler: (payload: unknown) => void) => {
    hub.handlers.set(name, handler)
    return () => hub.handlers.delete(name)
  },
  onHubUp: (listener: () => void) => {
    hub.up = listener
    return () => {}
  },
  quietInboxToast: (check: (item: unknown) => boolean) => {
    hub.old = check
  },
}))

import { followedAddsNews } from '../../lib/followedAdds'
import { AppThemeProvider } from '../../theme-context'
import { AppToaster, notifications } from '../../lib/toast'
import { clearTabState } from '../../lib/pageState'
import type { SeriesDto } from '../../api/types'
import { beginAdd, followAdd, followedAdds, type Follower } from './followAdds'

const ADMIN: Follower = { hearsQueue: true, mayRemove: true, mayStopQueue: true, mayChooseSource: true }
const MEMBER: Follower = { hearsQueue: false, mayRemove: false, mayStopQueue: false, mayChooseSource: false }

let asked: string[]
let answers: Record<string, unknown>
let root: Root
const json = (body: unknown, status = 200) =>
  new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

beforeEach(async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  vi.useFakeTimers({ shouldAdvanceTime: true })
  asked = []
  answers = {}
  followedAddsNews.path('/discover')
  followedAdds.clear()
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const path = String(input instanceof Request ? input.url : input).replace(/^.*\/api\/v1/, '')
      if (path.includes('initialize.json')) return json({ apiRoot: '/api/v1' })
      const call = `${init?.method ?? 'GET'} ${path}`
      asked.push(call)
      const key = Object.keys(answers).find((one) => call.startsWith(one))
      const answer = key ? answers[key] : {}
      const value = typeof answer === 'function' ? answer() : answer
      return value instanceof Response ? value : json(value)
    }),
  )
  root = createRoot(document.body.appendChild(document.createElement('div')))
  await act(async () => root.render(<I18nProvider i18n={i18n}><AppThemeProvider><AppToaster /></AppThemeProvider></I18nProvider>))
})
afterEach(async () => {
  await act(async () => {
    followedAdds.clear()
    root.unmount()
  })
  document.body.innerHTML = ''
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const realTimeout = window.setTimeout.bind(window)
/** Lets the clock run on, in steps: answers take a real moment to read, and nothing is drawn inside an `act`. */
async function wait(ms = 300) {
  for (const step of [ms, 100, 100, 100, 100, 100]) {
    await act(async () => {
      await vi.advanceTimersByTimeAsync(step)
      await new Promise((done) => realTimeout(done, 5))
    })
  }
}
async function add(id: number, by: Follower = ADMIN, patch: Partial<SeriesDto> = {}) {
  followAdd(
    beginAdd(`p${id}`),
    { id, monitorNewItems: 'All', ...patch } as SeriesDto,
    { providerId: `p${id}`, title: `Series ${id}`, cover: null },
    by,
    new QueryClient(),
  )
  await wait()
}
async function send(event: string, payload: unknown) {
  hub.handlers.get(event)!(payload)
  await wait()
}
const queueRow = (id: number, status: string) => ({
  id, seriesId: 1, chapterId: 100 + id, chapterNumber: String(id), chapterTitle: null, protocol: 'scraper', status, pagesDone: 1, pagesTotal: 4,
})
const toasts = () => [...document.querySelectorAll('.maki-follow')]
const words = () => toasts().map((toast) => [...toast.querySelectorAll(':not([inert]) > .maki-undo-text > *')].map((one) => one.textContent))
const button = (name: string) =>
  [...document.querySelectorAll<HTMLButtonElement>('.maki-follow button')].find((one) => !one.closest('[inert]') && one.textContent === name)
const press = async (name: string) => {
  await act(async () => button(name)!.click())
  await wait()
}

it('looks at a quiet queue once and says what holds the series', async () => {
  answers['GET /queue'] = { items: [queueRow(1, 'Queued')] }
  await add(1)
  expect(words()).toEqual([['Added Series 1', 'Looking for chapters']])
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 2 })
  expect(words()).toEqual([['Series 1', 'Found on 2 of 2 sources']])
  await wait(3000)
  expect(words()).toEqual([['Series 1', 'Waiting in the queue']])
  await wait(10_000)
  expect(asked.filter((call) => call.startsWith('GET /queue'))).toHaveLength(1)
})

it('says when nothing of what is there downloads', async () => {
  answers['GET /queue'] = { items: [] }
  await add(1)
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 2 })
  await wait(3000)
  expect(words()).toEqual([['Added Series 1', 'Only new chapters download']])
  expect(button('Go to series')).toBeDefined()
})

it('looks at the queue as well when the match was over before the add answered', async () => {
  answers['GET /queue'] = { items: [] }
  const ticket = beginAdd('p1')
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 2 })
  await wait(3000)
  followAdd(ticket, { id: 1, monitorNewItems: 'All' } as SeriesDto, { providerId: 'p1', title: 'Series 1', cover: null }, ADMIN, new QueryClient())
  await wait(3000)
  expect(words()).toEqual([['Added Series 1', 'Only new chapters download']])
})

it('asks a member nothing about the queue, and names the chapter when it is there', async () => {
  answers['GET /chapter'] = [
    { id: 8, number: 2, hasFile: true }, { id: 7, number: 1, hasFile: true }, { id: 6, number: 0.5, hasFile: false },
  ]
  await add(1, MEMBER)
  expect(button('Undo')).toBeUndefined()
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 2 })
  await wait(5000)
  expect(asked).toEqual([])
  expect(words()).toEqual([['Added Series 1', 'Only new chapters download']])
  await send('chapterImported', { seriesId: 1, chapterId: 7 })
  expect(words()).toEqual([['Series 1', 'Ch. 1 is ready']])
  expect(asked).toEqual(['GET /chapter?seriesId=1'])
})

it('goes after a while, comes back once when a chapter is ready, and stays gone', async () => {
  await add(1, MEMBER)
  await wait(31_000)
  expect(toasts()).toHaveLength(0)
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 0 })
  expect(toasts()).toHaveLength(0)
  answers['GET /chapter'] = []
  await send('chapterImported', { seriesId: 1, chapterId: 7 })
  expect(words()).toEqual([['Series 1', 'Ready to read']])
  await act(async () => document.querySelector<HTMLButtonElement>('.maki-undo-close')!.click())
  await wait(1000)
  await send('chapterImported', { seriesId: 1, chapterId: 8 })
  expect(toasts()).toHaveLength(0)
})

it('puts several adds in one toast', async () => {
  await add(1)
  await add(2)
  await add(3)
  expect(words()).toEqual([['3 series on their way', 'Series 1 and 2 more']])
  expect(button('Go to Library')).toBeDefined()
  followedAdds.landed(2, { id: 7, number: '1', title: null })
  await wait()
  expect(words()).toEqual([['2 on their way, 1 ready', 'Series 1 and 2 more']])
  expect(button('Read')).toBeDefined()
  await send('sourceMatchFinished', { seriesId: 3, mappedCount: 0 })
  expect(words()).toEqual([['1 on its way, 1 ready', 'No source has Series 3 yet']])
})

it('stops the downloads before it removes the series, and lets go of the queue', async () => {
  answers['GET /queue'] = { items: [queueRow(1, 'Downloading'), queueRow(2, 'Queued')] }
  answers['GET /series/1'] = { chapterFileCount: 0 }
  await add(1)
  await send('queueUpdated', queueRow(1, 'Downloading'))
  expect(words()).toEqual([['Series 1', 'Downloading Ch. 1']])
  await press('Undo')
  await wait(1000)
  expect(asked).toEqual([
    'GET /series/1',
    'GET /queue?page=1&pageSize=200&seriesId=1',
    'GET /queue/pause',
    'PUT /queue/pause/series',
    'GET /queue?page=1&pageSize=200&seriesId=1',
    'DELETE /queue/1?blockRelease=false',
    'DELETE /series/1?deleteFiles=false&permanent=false&onlyWithoutFiles=true',
    'DELETE /queue/pause/series/1',
  ])
  expect(toasts()).toHaveLength(0)
  expect(followedAdds.wasRemoved(1)).toBe(true)
})

it('says why the server refused, and puts the downloads back', async () => {
  answers['GET /queue'] = { items: [queueRow(1, 'Downloading')] }
  answers['GET /series/1'] = { chapterFileCount: 0 }
  answers['DELETE /series/1'] = () => json({ error: 'A download is running.' }, 409)
  await add(1)
  await press('Undo')
  expect(words()).toEqual([['Series 1', 'Undo failed: A download is running.']])
  expect(asked).toContain('POST /queue/1/restore')
  expect(asked.at(-1)).toBe('DELETE /queue/pause/series/1')
  answers['DELETE /series/1'] = {}
  await press('Try again')
  await wait(1000)
  expect(toasts()).toHaveLength(0)
})

it('puts the title back on the shortlist it was taken from', async () => {
  answers['GET /queue'] = { items: [] }
  answers['GET /series/1'] = { chapterFileCount: 0 }
  await add(1, ADMIN, { shortlistEntry: { mangaBakaId: 7, title: 'Series 1', note: 'from Kaya' } as SeriesDto['shortlistEntry'] })
  await press('Undo')
  await wait(1000)
  expect(asked.slice(-2)).toEqual(['DELETE /series/1?deleteFiles=false&permanent=false&onlyWithoutFiles=true', 'POST /shortlist/7/restore'])
  expect(toasts()).toHaveLength(0)
})

it('never removes a series that has a file', async () => {
  answers['GET /queue'] = { items: [queueRow(1, 'Downloading')] }
  answers['GET /series/1'] = { chapterFileCount: 1 }
  await add(1)
  await press('Undo')
  expect(words()).toEqual([['Series 1', 'Undo failed: A chapter is already on disk.']])
  expect(asked).toEqual(['GET /series/1'])
})

it('takes a release off last, and not when a chapter landed meanwhile', async () => {
  let files = 0
  answers['GET /queue/pause'] = { series: [] }
  answers['GET /queue'] = { items: [{ ...queueRow(1, 'Downloading'), protocol: 'torrent' }, queueRow(2, 'Downloading')] }
  answers['GET /series/1'] = () => json({ chapterFileCount: files })
  answers['DELETE /queue/2'] = () => {
    files = 1
    return json({})
  }
  await add(1)
  await press('Undo')
  expect(words()).toEqual([['Series 1', 'Undo failed: A chapter is already on disk.']])
  expect(asked.filter((call) => /^(DELETE|POST)/.test(call))).toEqual([
    'DELETE /queue/2?blockRelease=false', 'POST /queue/2/restore', 'DELETE /queue/pause/series/1',
  ])
})

it('leaves a hold alone that was there before', async () => {
  answers['GET /queue/pause'] = { series: [{ seriesId: 1, title: 'Series 1', until: null }] }
  answers['GET /queue'] = { items: [queueRow(1, 'Queued')] }
  answers['GET /series/1'] = { chapterFileCount: 0 }
  answers['DELETE /series/1'] = () => json({ error: 'A download is running.' }, 409)
  await add(1)
  await press('Undo')
  expect(words()).toEqual([['Series 1', 'Undo failed: A download is running.']])
  expect(asked.some((call) => /^(PUT|DELETE) .queue.pause/.test(call))).toBe(false)
})

it('goes on when a row left the queue by itself', async () => {
  answers['GET /queue/pause'] = { series: [] }
  answers['GET /queue'] = { items: [queueRow(1, 'Downloading')] }
  answers['DELETE /queue/1'] = () => json({ error: 'Not found' }, 404)
  answers['GET /series/1'] = { chapterFileCount: 0 }
  answers['DELETE /series/1'] = () => json({ error: 'A download is running.' }, 409)
  await add(1)
  await press('Undo')
  expect(followedAdds.wasRemoved(1)).toBe(false)
  expect(words()).toEqual([['Series 1', 'Undo failed: A download is running.']])
  expect(asked.some((call) => call.endsWith('/restore'))).toBe(false)
})

it('drops an add whose answer comes after somebody else signed in', async () => {
  const ticket = beginAdd('p1')
  clearTabState()
  const shortlistEntry = { mangaBakaId: 7, title: 'Series 1', note: 'from Kaya' } as SeriesDto['shortlistEntry']
  expect(
    followAdd(ticket, { id: 1, monitorNewItems: 'All', shortlistEntry, warnings: ['No folder.'] } as SeriesDto,
      { providerId: 'p1', title: 'Series 1', cover: null }, ADMIN, new QueryClient()),
  ).toBe(false)
  await wait()
  expect(document.querySelector('.maki-toast')).toBeNull()
  expect(followedAdds.all()).toEqual([])
})

it('writes nothing more for an Undo once somebody else signed in', async () => {
  answers['GET /series/1'] = () => {
    clearTabState()
    return json({ chapterFileCount: 0 })
  }
  await add(1)
  await press('Undo')
  expect(asked).toEqual(['GET /series/1'])
})

it('stays when a second add comes while another toast is in front', async () => {
  await add(1)
  await act(async () => void notifications.show({ message: 'Something else', autoClose: false }))
  await wait()
  await add(2)
  await wait(1000)
  expect(words()).toEqual([['2 series on their way', 'Series 1 and 1 more']])
  expect(followedAdds.shown()).toHaveLength(2)
})

it('tells sources that could not be searched from sources without it', async () => {
  await add(1)
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 0, failedSources: ['mangadex'] })
  expect(words()).toEqual([['Series 1', 'Some sources could not be searched']])
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 0, failedSources: [] })
  expect(words()).toEqual([['Series 1', 'No source has it yet']])
})

it('stops saying it downloads once its rows are off the queue', async () => {
  answers['GET /queue'] = { items: [] }
  await add(1)
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 2 })
  await send('queueUpdated', queueRow(1, 'Downloading'))
  expect(words()).toEqual([['Series 1', 'Downloading Ch. 1']])
  await send('queueUpdated', queueRow(1, 'Cancelled'))
  await wait(3000)
  expect(followedAdds.get(1)?.step).toBe('idle')
  expect(followedAdds.marks().size).toBe(0)
})

it('reads each series once after a lost connection', async () => {
  answers['GET /series/1'] = { chapterFileCount: 0, sourceMatchPending: false }
  answers['GET /series/2'] = { chapterFileCount: 1 }
  answers['GET /series/3'] = () => json({ error: 'Not found' }, 404)
  answers['GET /sourcemapping?seriesId=1'] = []
  answers['GET /chapter?seriesId=2'] = [{ id: 7, number: 1, hasFile: true }]
  answers['GET /queue'] = { items: [] }
  for (const id of [1, 2, 3]) await add(id)
  hub.up()
  await wait()
  expect(followedAdds.get(1)?.step).toBe('noSource')
  expect(followedAdds.get(2)).toMatchObject({ step: 'ready', chapter: { number: '1' } })
  expect(followedAdds.get(3)).toBeUndefined()
})

it('forgets a download that ended while the connection was down', async () => {
  answers['GET /series/1'] = { chapterFileCount: 0, sourceMatchPending: false }
  answers['GET /queue'] = { items: [queueRow(1, 'Failed')] }
  await add(1)
  await send('sourceMatchFinished', { seriesId: 1, mappedCount: 2 })
  await send('queueUpdated', queueRow(1, 'Downloading'))
  hub.up()
  await wait()
  expect(words()).toEqual([['Series 1', 'The download failed']])
})

it('shows nothing over the reader, and the right state after it', async () => {
  await add(1)
  await act(async () => followedAddsNews.path('/read/55'))
  await wait(1000)
  expect(toasts()).toHaveLength(0)
  followedAdds.landed(1, { id: 7, number: '1', title: null })
  await wait()
  expect(toasts()).toHaveLength(0)
  await act(async () => followedAddsNews.path('/library'))
  await wait()
  expect(words()).toEqual([['Series 1', 'Ch. 1 is ready']])
  await act(async () => followedAddsNews.path('/read/7'))
  await act(async () => followedAddsNews.path('/library'))
  await wait(1000)
  expect(toasts()).toHaveLength(0)
})

it('keeps the inbox from saying it again', async () => {
  const push = (type: string, seriesId: number, chapterId: number | null = null) => hub.old({ type, seriesId, chapterId })
  await add(1)
  expect(push('sourceMatchFinished', 1)).toBe(true)
  expect(push('chapterDownloaded', 1)).toBe(true)
  expect(push('downloadFailed', 1)).toBe(false)
  expect(push('newChapterAvailable', 1)).toBe(false)
  expect(push('sourceMatchFinished', 2)).toBe(false)
  followedAdds.leave()
  // Nothing on screen says it any more.
  expect(push('sourceMatchFinished', 1)).toBe(false)
  followedAdds.landed(1, { id: 7, number: '1', title: null })
  followedAdds.leave()
  expect(push('chapterDownloaded', 1, 7)).toBe(true)
  // The rest of the batch is news of its own.
  expect(push('chapterDownloaded', 1)).toBe(false)
})

it('leaves the warnings of an add on screen and follows it quietly', async () => {
  await add(1, ADMIN, { warnings: ['No folder.'] })
  expect(toasts()).toHaveLength(0)
  expect(document.querySelector('.maki-toast')!.textContent).toBe('Added Series 1No folder.')
  followedAdds.landed(1, { id: 7, number: '1', title: null })
  await wait()
  expect(toasts()).toHaveLength(1)
})
