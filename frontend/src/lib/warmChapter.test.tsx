import { act, type ReactNode } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const manifest = vi.fn()
vi.mock('../api/client', async (original) => ({
  ...(await original<typeof import('../api/client')>()),
  api: (path: string) => manifest(path),
  apiWithOrigin: async (path: string) => ({ data: await manifest(path), servedOffline: false }),
  apiRootNow: () => '/api/v1',
  getInitialize: async () => ({ apiRoot: '/api/v1' }),
}))
vi.mock('./avifSupport', () => ({ avifSupport: async () => 'full', avifSupportNow: () => 'full', avifParam: () => null }))

import { useReaderManifest } from '../api/reader'
import { heldPageUrl, retainHeldPages } from '../pages/reader/pageBlobs'
import { setConnectivity } from './connectivity'
import { resetWarmChapters, useWarmRead, WARM_KEEP_MS, warmChapter, type WarmOptions } from './warmChapter'
import { WARM_DELAY_MS, WARM_TOUCH_MS } from './warmRead'

const list = (over: Record<string, unknown> = {}) => ({
  pageCount: 20,
  pageVersion: 'v1',
  resumePage: 4,
  prefs: { mode: 'paged', hideCredits: true },
  credits: null,
  ...over,
})
const url = (chapterId: number, page: number) => `/api/v1/reader/chapter/${chapterId}/page/${page}?v=v1`

let images: string[]
let root: Root
let host: HTMLDivElement

beforeEach(() => {
  vi.useFakeTimers()
  images = []
  manifest.mockReset().mockResolvedValue(list())
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    images.push(String(input))
    return new Response(new Blob(['page'], { type: 'image/webp' }), { headers: { 'content-type': 'image/webp' } })
  })
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  resetWarmChapters()
  retainHeldPages()()
  setConnectivity('online')
  vi.restoreAllMocks()
  vi.useRealTimers()
})

const settle = (ms = 0) => act(async () => vi.advanceTimersByTimeAsync(ms))
const pages = () => images.filter((src) => src.startsWith('/api')).map((src) => src.replace(/.*chapter\/(\d+)\/page\/(\d+).*/, '$1:$2'))

/** Real time for what no timer drives: the JPEG XL probe decodes an image, and a Blob is read. */
async function loaded(count: number) {
  await vi.waitFor(async () => {
    await vi.advanceTimersByTimeAsync(1)
    expect(pages()).toHaveLength(count)
  })
  await settle(1)
}

describe('warmChapter', () => {
  it('loads the page the chapter resumes on, and the next one with pairs', async () => {
    warmChapter(1)
    await loaded(1)
    manifest.mockResolvedValue(list({ prefs: { mode: 'double', hideCredits: true } }))
    warmChapter(2)
    await loaded(3)
    expect(pages()).toEqual(['1:4', '2:4', '2:5'])
  })

  it('starts after credit pages the reader leaves out, and at the page a link asks for', async () => {
    manifest.mockResolvedValue(list({ resumePage: 0, credits: { headPages: 2, headOffset: 0, tailPages: 0, tailOffset: 0 } }))
    warmChapter(1)
    await loaded(1)
    warmChapter(1, { page: 11, pages: 2 })
    await loaded(3)
    expect(pages()).toEqual(['1:2', '1:11', '1:12'])
    expect(manifest).toHaveBeenCalledTimes(1)
  })

  it('loads the end of a chapter that is turned back into', async () => {
    manifest.mockResolvedValue(list({ credits: { headPages: 0, headOffset: 0, tailPages: 3, tailOffset: 0 } }))
    warmChapter(1, { toEnd: true })
    await loaded(2)
    expect(pages()).toEqual(['1:15', '1:16'])
  })

  it('loads two chapters at a time, then the one asked for last', async () => {
    const answers: (() => void)[] = []
    manifest.mockImplementation(() => new Promise((resolve) => answers.push(() => resolve(list()))))
    for (const id of [1, 2, 3]) warmChapter(id)
    const stop = warmChapter(4)
    warmChapter(5)
    stop()
    await settle(50)
    const asked = () => manifest.mock.calls.map(([path]) => Number(/\d+$/.exec(path)![0]))
    expect(asked()).toEqual([1, 2])
    answers[0]()
    await loaded(1)
    await vi.waitFor(async () => {
      await settle(1)
      expect(asked()).toEqual([1, 2, 5])
    })
  })

  it('keeps its pages for 30 seconds when no reader opens', async () => {
    warmChapter(1)
    await loaded(1)
    await vi.waitFor(() => expect(heldPageUrl(url(1, 4))).toBeDefined())
    await settle(WARM_KEEP_MS - 1000)
    expect(heldPageUrl(url(1, 4))).toBeDefined()
    await settle(1000)
    expect(heldPageUrl(url(1, 4))).toBeUndefined()
  })

  it('hands them to a reader, which drops them when it closes', async () => {
    warmChapter(1)
    await loaded(1)
    await vi.waitFor(() => expect(heldPageUrl(url(1, 4))).toBeDefined())
    const close = retainHeldPages()
    await settle(WARM_KEEP_MS)
    expect(heldPageUrl(url(1, 4))).toBeDefined()
    close()
    expect(heldPageUrl(url(1, 4))).toBeUndefined()
    // Pointed at again after that visit, the page is loaded again.
    warmChapter(1)
    await loaded(2)
  })

  it('holds three chapters at most, the oldest goes first', async () => {
    for (const id of [1, 2, 3]) warmChapter(id)
    await loaded(3)
    warmChapter(1)
    warmChapter(4)
    await loaded(4)
    await vi.waitFor(() => expect(heldPageUrl(url(4, 4))).toBeDefined())
    expect([1, 2, 3, 4].map((id) => heldPageUrl(url(id, 4)) !== undefined)).toEqual([true, false, true, true])
  })

  it('loads no page for a chapter that cannot be opened', async () => {
    manifest.mockRejectedValue(new Error('404'))
    warmChapter(1)
    await settle(50)
    warmChapter(1)
    await settle(50)
    expect([manifest.mock.calls.length, pages().length]).toEqual([1, 0])
  })

  it('does nothing while the browser saves data, or offline', async () => {
    vi.stubGlobal('navigator', { ...navigator, onLine: true, connection: { saveData: true } })
    warmChapter(1)
    vi.unstubAllGlobals()
    setConnectivity('offline')
    warmChapter(2)
    await settle(50)
    expect(manifest).not.toHaveBeenCalled()
  })

  it('leaves the saved place to the answer the reader asks for itself', async () => {
    const client = new QueryClient()
    manifest.mockResolvedValueOnce(list({ resumePage: 4 })).mockResolvedValueOnce(list({ resumePage: 9 }))
    warmChapter(1)
    await loaded(1)
    expect(client.getQueryCache().getAll()).toHaveLength(0)
    let resume: number | undefined
    function Reader() {
      resume = useReaderManifest(1).data?.resumePage
      return null
    }
    await act(async () => root.render(<QueryClientProvider client={client}><Reader /></QueryClientProvider>))
    await settle(10)
    expect([resume, manifest.mock.calls.length]).toEqual([9, 2])
  })
})

describe('useWarmRead', () => {
  const draw = (node: ReactNode) => act(async () => root.render(node))
  function Read({ id = 1, options }: { id?: number | null; options?: WarmOptions }) {
    return <button type="button" {...useWarmRead(id, options)}>Read</button>
  }
  // React derives enter and leave from over and out.
  const point = (type: string, pointerType: string) =>
    act(async () => host.querySelector('button')!.dispatchEvent(new PointerEvent(type, { bubbles: true, pointerType, relatedTarget: document.body })))

  it('waits 80 ms under the mouse, and leaving before that loads nothing', async () => {
    await draw(<Read />)
    await point('pointerover', 'mouse')
    await settle(WARM_DELAY_MS - 1)
    expect(manifest).not.toHaveBeenCalled()
    await point('pointerout', 'mouse')
    await settle(200)
    expect(manifest).not.toHaveBeenCalled()
    await point('pointerover', 'mouse')
    await settle(WARM_DELAY_MS)
    expect(manifest).toHaveBeenCalledTimes(1)
  })

  it('stops the pages when the pointer leaves before the page list is in', async () => {
    let answer: (value: unknown) => void = () => {}
    manifest.mockReturnValue(new Promise((resolve) => (answer = resolve)))
    await draw(<Read />)
    await point('pointerover', 'mouse')
    await settle(WARM_DELAY_MS)
    await point('pointerout', 'mouse')
    await act(async () => answer(list()))
    await settle(50)
    expect(pages()).toEqual([])
  })

  it('starts under a finger that stays or lifts, and goes on after that', async () => {
    await draw(<Read options={{ page: 7 }} />)
    await point('pointerover', 'touch')
    expect(manifest).not.toHaveBeenCalled()
    await point('pointerdown', 'touch')
    expect(manifest).not.toHaveBeenCalled()
    await point('pointerout', 'touch')
    expect(manifest).toHaveBeenCalledTimes(1)
    await settle(WARM_TOUCH_MS)
    await loaded(1)
    expect(pages()).toEqual(['1:7'])
  })

  it('stops when the touch becomes a scroll', async () => {
    await draw(<Read />)
    await point('pointerdown', 'touch')
    await point('pointercancel', 'touch')
    await point('pointerout', 'touch')
    await settle(200)
    expect(manifest).not.toHaveBeenCalled()
  })

  it('has nothing to load without a chapter, and none for a button that is gone', async () => {
    await draw(<Read id={null} />)
    await point('pointerover', 'mouse')
    await settle(200)
    await draw(<Read />)
    await point('pointerout', 'mouse')
    await point('pointerover', 'mouse')
    await draw(null)
    await settle(200)
    expect(manifest).not.toHaveBeenCalled()
  })
})
