import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '@lingui/core'
import { makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import { StoryProviders } from '../../../.storybook/StoryProviders'
import type { ReaderManifest } from '../../api/reader'

const endControl = vi.hoisted(() => ({
  failCount: 0,
  deferred: null as null | { promise: Promise<void>; resolve: () => void },
  loads: 0,
  reset: () => {},
}))

vi.mock('../../lib/retryableLazy', async (importOriginal) => {
  const real = await importOriginal<typeof import('../../lib/retryableLazy')>()
  return {
    ...real,
    retryableLazy: ((load: () => Promise<{ default: never }>) => {
      if (!load.toString().includes('ReaderChapterEnd')) return real.retryableLazy(load)
      const make = () =>
        real.retryableLazy(async () => {
          endControl.loads += 1
          if (endControl.deferred) await endControl.deferred.promise
          if (endControl.failCount > 0) {
            endControl.failCount -= 1
            throw new Error('ReaderChapterEnd chunk failed')
          }
          return load()
        })
      let current = make()
      endControl.reset = () => {
        current = make()
      }
      function Proxy(props: never) {
        return current(props)
      }
      Proxy.reset = () => current.reset()
      Proxy.preload = () => current.preload()
      Proxy.load = () => current.load()
      return Proxy
    }) as unknown as typeof real.retryableLazy,
  }
})

const toastSpy = vi.hoisted(() => ({
  show: vi.fn(),
}))

vi.mock('../../lib/toast', async (importOriginal) => {
  const real = await importOriginal<typeof import('../../lib/toast')>()
  return {
    ...real,
    notifications: {
      ...real.notifications,
      show: toastSpy.show,
    },
  }
})

import ReaderPage from './ReaderPage'
import { setProgressDebounceForTest } from './useReaderProgress'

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
    prefs: {
      ...base.prefs,
      mode: 'paged',
      direction: 'ltr',
      autoNextChapter: false,
      autoWebtoon: false,
      hideCredits: false,
      preload: 0,
      enhance: 'off',
    },
    ...over,
  })
}

let manifests: Record<number, ReaderManifest>
let page: Blob
let path: string
let root: Root
let host: HTMLDivElement

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } })

function Where() {
  path = useLocation().pathname
  return null
}

const until = (check: () => void) =>
  vi.waitFor(async () => {
    await act(async () => new Promise((resolve) => setTimeout(resolve, 10)))
    check()
  }, 2000)

const rest = (ms: number) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
const badge = () =>
  [...host.querySelectorAll('[role="status"]')].map((el) => el.textContent).find((text) => text?.startsWith('Page '))
const press = (key: string) =>
  act(async () =>
    window.dispatchEvent(new KeyboardEvent('keydown', { key, code: key === ' ' ? 'Space' : key, bubbles: true, cancelable: true })),
  )

function makeDeferred() {
  let resolve!: () => void
  const promise = new Promise<void>((r) => {
    resolve = r
  })
  return { promise, resolve }
}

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

describe('ReaderPage lazy ReaderChapterEnd', () => {
  let consoleErrorSpy: ReturnType<typeof vi.spyOn>

  beforeEach(async () => {
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    endControl.reset()
    endControl.failCount = 0
    endControl.deferred = null
    endControl.loads = 0
    toastSpy.show.mockClear()
    consoleErrorSpy = vi.spyOn(console, 'error').mockImplementation(() => {})
    manifests = {
      5: chapter(5, { resumePage: 17 }),
      6: chapter(6, { resumePage: 0 }),
    }
    const canvas = new OffscreenCanvas(80, 120)
    canvas.getContext('2d')!.fillRect(0, 0, 80, 120)
    page = await canvas.convertToBlob()
    setProgressDebounceForTest(20, 20)
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = String(input instanceof Request ? input.url : input)
      if (url.includes('initialize.json')) return json({ apiRoot: '/api/v1' })
      if (url.startsWith('data:') || url.startsWith('blob:')) return new Response(page)
      const [, id, restPath] = /reader\/chapter\/(\d+)(\/[^?]*)?/.exec(url) ?? []
      if (!id) return json({}, 404)
      if (restPath?.startsWith('/page/')) return new Response(page, { headers: { 'content-type': 'image/png' } })
      if (restPath === '/progress') return json({})
      if (!restPath && manifests[Number(id)]) return json(manifests[Number(id)])
      return json({}, 404)
    })
    host = document.body.appendChild(document.createElement('div'))
    root = createRoot(host)
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
    setProgressDebounceForTest(null)
    consoleErrorSpy.mockRestore()
    vi.restoreAllMocks()
  })

  it('recovers with a toast when ReaderChapterEnd fails to load, then loads on retry', async () => {
    endControl.failCount = 2
    await openReader(5, 'Page 18 of 18')

    // Preload on nearEnd may consume one failure; ensure the real render also fails once.
    endControl.failCount = 1
    await press('ArrowRight')

    await until(() => {
      expect(toastSpy.show).toHaveBeenCalledWith(
        expect.objectContaining({
          color: 'var(--danger)',
          message: expect.stringContaining("didn't load"),
        }),
      )
    })
    // Surface stays visible and chapter did not advance.
    expect(host.querySelector('.reader-surface')).not.toBeNull()
    expect(host.querySelector('.reader-end')).toBeNull()
    expect(path).toBe('/read/5')

    // Retry opening the end screen: succeeds now.
    await press('ArrowRight')
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    expect(path).toBe('/read/5')
  })

  it('keeps the page surface visible and blocks forward-skip until ReaderChapterEnd mounts and settles', async () => {
    const gate = makeDeferred()
    endControl.deferred = gate
    await openReader(5, 'Page 18 of 18')

    // Turn past the last page while ReaderChapterEnd is still loading.
    await press('ArrowRight')
    expect(host.querySelector('.reader-end')).toBeNull()
    // Page surface must not blank out while waiting for the chunk.
    expect(host.querySelector('.reader-surface')).not.toBeNull()

    // Even past the 800 ms settle window, forward presses must not skip an unseen end screen.
    await rest(900)
    await press('ArrowRight')
    await press(' ')
    expect(path).toBe('/read/5')
    expect(host.querySelector('.reader-surface')).not.toBeNull()

    // Release the chunk: end screen mounts, surface yields, and settle timer starts from mount.
    endControl.deferred = null
    await act(async () => {
      gate.resolve()
      await Promise.resolve()
    })
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    expect(host.querySelector('.reader-surface')).toBeNull()

    // Immediate forward press right after mount is still blocked by the 800 ms settle timer.
    await press('ArrowRight')
    expect(path).toBe('/read/5')

    // After settling past mount, forward press advances to chapter 6.
    await rest(850)
    await press('ArrowRight')
    await until(() => expect(path).toBe('/read/6'))
  })
})
