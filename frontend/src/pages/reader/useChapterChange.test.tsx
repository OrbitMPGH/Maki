import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '@lingui/core'
import { makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import { StoryProviders } from '../../../.storybook/StoryProviders'
import type { ReaderManifest } from '../../api/reader'
import type { ChapterChange } from './useChapterChange'
import type { ChapterVisit } from './useChapterVisit'

// The real reader, with its hooks' answers read on the way out: nothing in it calls `adopt` yet.
const seen = vi.hoisted(() => ({ change: null as unknown, visit: null as unknown, bank: 0 }))
vi.mock('./useChapterChange', async (original) => {
  const real = await original<typeof import('./useChapterChange')>()
  return { ...real, useChapterChange: (options: Parameters<typeof real.useChapterChange>[0]) => (seen.change = real.useChapterChange(options)) }
})
vi.mock('./useChapterVisit', async (original) => {
  const real = await original<typeof import('./useChapterVisit')>()
  return { ...real, useChapterVisit: (...args: Parameters<typeof real.useChapterVisit>) => (seen.visit = real.useChapterVisit(...args)) }
})
vi.mock('./useReadingClock', async (original) => {
  const clock = {
    take: () => {
      const seconds = seen.bank
      seen.bank = 0
      return seconds
    },
    pending: () => seen.bank,
  }
  return { ...(await original<typeof import('./useReadingClock')>()), useReadingClock: () => clock }
})

import ReaderPage from './ReaderPage'
import { setProgressDebounceForTest } from './useReaderProgress'

const change = () => seen.change as ChapterChange
const visit = () => seen.visit as ChapterVisit

const chapter = (chapterId: number, over: Partial<ReaderManifest> = {}) => {
  const base = makeManifest({ chapterId, seriesId: 1 })
  return makeManifest({
    chapterId,
    seriesId: 1,
    label: `Chapter ${chapterId}`,
    number: chapterId,
    previousChapterId: chapterId - 1,
    nextChapterId: chapterId + 1,
    nextChapterLabel: `Chapter ${chapterId + 1}`,
    nextChapterNumber: chapterId + 1,
    prefs: { ...base.prefs, mode: 'paged', autoWebtoon: false, hideCredits: true, preload: 0, enhance: 'off' },
    ...over,
  })
}

interface Write {
  chapter: number
  pageIndex: number
  completed?: boolean
  seconds?: number
  final?: boolean
}
let writes: Write[]
let credits: Record<number, unknown>
let manifests: Record<number, ReaderManifest>
let asked: string[]
let holdWrites: Promise<void> | null
let page: Blob
let path: string
let root: Root
let host: HTMLDivElement

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } })

beforeEach(async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  writes = []
  asked = []
  credits = {}
  holdWrites = null
  seen.bank = 0
  manifests = { 5: chapter(5, { resumePage: 3 }), 6: chapter(6), 7: chapter(7) }
  const canvas = new OffscreenCanvas(80, 120)
  canvas.getContext('2d')!.fillRect(0, 0, 80, 120)
  page = await canvas.convertToBlob()
  setProgressDebounceForTest(20, 20)
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input instanceof Request ? input.url : input)
    if (url.includes('initialize.json')) return json({ apiRoot: '/api/v1' })
    if (url.startsWith('data:') || url.startsWith('blob:')) return new Response(page)
    const [, id, rest] = /reader\/chapter\/(\d+)(\/[^?]*)?/.exec(url) ?? []
    if (!id) return json({}, 404)
    if (rest?.startsWith('/page/')) return new Response(page, { headers: { 'content-type': 'image/png' } })
    if (rest === '/progress') {
      writes.push({ chapter: Number(id), ...JSON.parse(String(init?.body)) })
      await holdWrites
      return json({})
    }
    asked.push(`${id}${rest ?? ''}`)
    if (rest === '/credits' && credits[Number(id)]) return json(credits[Number(id)])
    if (!rest && manifests[Number(id)]) return json(manifests[Number(id)])
    return json({}, 404)
  })
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  setProgressDebounceForTest(null)
  vi.restoreAllMocks()
})

function Where() {
  path = useLocation().pathname
  return null
}

const until = (check: () => void) => vi.waitFor(async () => {
  await act(async () => new Promise((resolve) => setTimeout(resolve, 10)))
  check()
}, 1500)
const rest = (ms: number) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
const badge = () => [...host.querySelectorAll('[role="status"]')].map((el) => el.textContent).find((text) => text?.startsWith('Page '))

async function openReader(id: number, at: string) {
  await act(async () =>
    root.render(
      <StoryProviders router={{ path: '/read/:chapterId', initialEntries: [`/read/${id}`] }}>
        <Where />
        <ReaderPage />
      </StoryProviders>,
    ),
  )
  await until(() => expect(badge()).toBe(at))
}
const press = (key: string) => act(async () => window.dispatchEvent(new KeyboardEvent('keydown', { key, code: key, bubbles: true, cancelable: true })))

describe('adopt', () => {
  it('makes the chapter the present one where the reader is, with no resume', async () => {
    await openReader(5, 'Page 4 of 18')
    const surface = host.querySelector('.reader-surface')
    seen.bank = 42
    asked = []
    await act(async () => {
      const saving = change().saveLeaving({ complete: true })
      expect(saving).not.toBeNull()
      expect(change().adopt(6, manifests[6], { page: 2, offset: 0.25 })).toBe(true)
      seen.bank += 3
    })
    await until(() => expect(badge()).toBe('Page 3 of 18'))
    expect(path).toBe('/read/6')
    // The same surface throughout: neither a loading state nor the end screen came between.
    expect(host.querySelector('.reader-surface')).toBe(surface)
    expect(host.querySelector('.reader-end, .reader-held')).toBeNull()
    expect(visit()).toMatchObject({
      resumedFor: 6,
      startedFor: null,
      finishedFor: null,
      peekFor: null,
      recap: null,
      atEnd: false,
      resumedAt: { chapterId: 6, page: 2, offset: 0.25 },
      creditsVisit: { chapterId: 6, adopted: true, head: false },
    })
    // The page list handed over is the one in use.
    expect(asked).not.toContain('6')

    // The chapter being left is complete, with its own seconds. Nothing is written for the new one yet.
    await rest(100)
    expect(writes).toEqual([expect.objectContaining({ chapter: 5, pageIndex: 17, completed: true, seconds: 42, final: true })])

    // Reading on writes the new chapter's own page and time, and at no point its page 0.
    await press('ArrowLeft')
    await until(() => expect(badge()).toBe('Page 4 of 18'))
    await until(() => expect(writes.some((write) => write.chapter === 6)).toBe(true))
    expect(writes.filter((write) => write.chapter === 6)).toEqual([expect.objectContaining({ pageIndex: 3, seconds: 3 })])
  })

  it('counts a chapter entered at its first page as started, for its recap', async () => {
    await openReader(5, 'Page 4 of 18')
    await act(async () => void change().adopt(6, manifests[6], { page: 0 }))
    await until(() => expect(badge()).toBe('Page 1 of 18'))
    expect(visit()).toMatchObject({ resumedFor: 6, startedFor: 6, peekFor: null })
    await rest(100)
    expect(writes.filter((write) => write.chapter === 6)).toEqual([])
  })

  it('writes nothing for one only looked back into', async () => {
    await openReader(5, 'Page 4 of 18')
    await act(async () => void change().adopt(4, chapter(4), { page: 17, lookBack: true }))
    await until(() => expect(badge()).toBe('Page 18 of 18'))
    expect(visit()).toMatchObject({ resumedFor: 4, startedFor: null, peekFor: 4 })
    seen.bank = 9
    await act(async () => root.unmount())
    root = createRoot(host)
    await rest(50)
    expect(writes.filter((write) => write.chapter === 4)).toEqual([])
  })

  it('takes over after a finished chapter without carrying the end along', async () => {
    await openReader(5, 'Page 4 of 18')
    await act(async () => change().reachEnd())
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    expect(visit().finishedFor).toBe(5)
    await act(async () => void change().adopt(6, manifests[6], { page: 1 }))
    await until(() => expect(badge()).toBe('Page 2 of 18'))
    expect(visit()).toMatchObject({ finishedFor: null, atEnd: false, endEarly: false })
    await rest(100)
    expect(writes.filter((write) => write.chapter === 6)).toEqual([])
  })

  it('moves on past a strip whose end never showed without finishing the chapter', async () => {
    await openReader(5, 'Page 4 of 18')
    visit().stripTracker.endShown = () => false
    await until(() => expect(change().settling()).toBe(false))
    await act(async () => void change().continuousPastEnd())
    await until(() => expect(path).toBe('/read/6'))
    await rest(100)
    expect(writes.filter((write) => write.chapter === 5 && (write.completed || write.pageIndex === 17))).toEqual([])
  })

  it('shows the end screen of a strip whose end never showed without finishing the chapter', async () => {
    manifests[5] = { ...manifests[5], prefs: { ...manifests[5].prefs, autoNextChapter: false } }
    await openReader(5, 'Page 4 of 18')
    visit().stripTracker.endShown = () => false
    await until(() => expect(change().settling()).toBe(false))
    await act(async () => void change().continuousPastEnd())
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    expect(visit()).toMatchObject({ atEnd: true, endEarly: true, finishedFor: null })
    await act(async () => change().openFromEnd(6))
    await until(() => expect(path).toBe('/read/6'))
    await rest(100)
    expect(writes.filter((write) => write.chapter === 5 && (write.completed || write.pageIndex === 17))).toEqual([])
  })

  it('leaves the start alone when the credit pages are known late, and trims the end', async () => {
    let answer: () => void = () => {}
    const late = new Promise<void>((resolve) => (answer = resolve))
    const found = { headPages: 2, headOffset: 0, tailPages: 1, tailOffset: 0, pageVersion: 'v1' }
    const before = vi.mocked(globalThis.fetch).getMockImplementation()!
    vi.mocked(globalThis.fetch).mockImplementation(async (input, init) => {
      if (!String(input).includes('/6/credits')) return before(input, init)
      await late
      return json(found)
    })
    await openReader(5, 'Page 4 of 18')
    await act(async () => void change().adopt(6, manifests[6], { page: 1 }))
    await until(() => expect(badge()).toBe('Page 2 of 18'))
    await act(async () => answer())
    await until(() => expect(badge()).toBe('Page 2 of 17'))
    expect(visit().creditsVisit).toMatchObject({ chapterId: 6, head: false, tail: true })
  })

  it('is refused while a chapter change is under way', async () => {
    await openReader(5, 'Page 4 of 18')
    let release: () => void = () => {}
    holdWrites = new Promise((resolve) => (release = resolve))
    await press('ArrowLeft')
    await act(async () => void change().goTo(6))
    expect(change().adopt(7, manifests[7], { page: 0 })).toBe(false)
    await act(async () => release())
    await until(() => expect(path).toBe('/read/6'))
  })
})

describe('goTo', () => {
  it('writes the chapter being left before the address changes, then resumes the next', async () => {
    manifests[6] = chapter(6, { resumePage: 8 })
    await openReader(5, 'Page 4 of 18')
    seen.bank = 11
    let release: () => void = () => {}
    holdWrites = new Promise((resolve) => (release = resolve))
    await act(async () => void change().goTo(6, { complete: true }))
    await until(() => expect(writes).toHaveLength(1))
    expect(path).toBe('/read/5')
    expect(change().opening).toMatchObject({ chapterId: 6, label: 'Chapter 6', back: false })
    await act(async () => release())
    await until(() => expect(badge()).toBe('Page 9 of 18'))
    expect(writes[0]).toMatchObject({ chapter: 5, pageIndex: 17, completed: true, seconds: 11 })
  })

  it('opens the chapter before at its last page, and writes nothing on the way through it', async () => {
    manifests[4] = chapter(4)
    await openReader(5, 'Page 4 of 18')
    await act(async () => void change().goTo(4, { toEnd: true }))
    await until(() => expect(badge()).toBe('Page 18 of 18'))
    expect(visit().peekFor).toBe(4)
    expect(change().saveLeaving({ complete: true })).toBeNull()
    expect(writes.filter((write) => write.chapter === 4)).toEqual([])
  })
})
