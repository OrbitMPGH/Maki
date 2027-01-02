import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '@lingui/core'
import { makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import { StoryProviders } from '../../../.storybook/StoryProviders'
import type { ReaderManifest } from '../../api/reader'
import { getSitting, reconcileSitting, resetSitting } from '../../lib/sitting'

const seen = vi.hoisted(() => ({ bank: 0, broken: new Set<string>(), short: new Set<string>(), probe: null as Promise<boolean> | null }))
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

vi.mock('./pageShape', async (original) => {
  const real = await original<typeof import('./pageShape')>()
  return { ...real, probeWebtoon: (...args: Parameters<typeof real.probeWebtoon>) => seen.probe ?? real.probeWebtoon(...args) }
})

// Pages that load, each under its own address.
vi.mock('./usePageUrls', async (original) => {
  const { useMemo } = await import('react')
  const tall = (id: number, index: number) => (seen.short.has(`${id}-${index}`) ? 20 : 200)
  const page = (id: number, index: number) =>
    seen.broken.has(`${id}-${index}`) ? `data:image/png,broken${id}-${index}` : `data:image/svg+xml,${encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="80" height="${tall(id, index)}" id="p${id}-${index}"><rect width="80" height="200" fill="#777"/></svg>`)}`
  return {
    ...(await original<typeof import('./usePageUrls')>()),
    usePageUrls: (id: number, count: number) => useMemo(() => Array.from({ length: count }, (_, index) => page(id, index)), [id, count]),
  }
})

import ReaderPage from './ReaderPage'
import { joinedStartOf } from './useJoinedStrip'
import { setProgressDebounceForTest } from './useReaderProgress'

const PAGES = 6
const TALL: [number, number][] = Array.from({ length: PAGES }, () => [80, 200])

const chapter = (chapterId: number, over: Partial<ReaderManifest> = {}, prefs: Partial<ReaderManifest['prefs']> = {}) => {
  const base = makeManifest({ chapterId, seriesId: 1 })
  return makeManifest({
    chapterId,
    seriesId: 1,
    label: `Ch.${chapterId}`,
    number: chapterId,
    pageCount: PAGES,
    pageSizes: TALL,
    previousChapterId: chapterId - 1,
    nextChapterId: chapterId + 1,
    nextChapterLabel: `Ch.${chapterId + 1}`,
    nextChapterNumber: chapterId + 1,
    prefs: {
      ...base.prefs, mode: 'vertical', fit: 'width', maxWidth: 400, pageGap: 0, autoWebtoon: false, hideCredits: false, preload: 0,
      enhance: 'off', autoNextChapter: true, autoSkipRecap: false, ...prefs,
    },
    ...over,
  })
}

interface Write {
  chapter: number
  pageIndex: number
  completed?: boolean
  seconds?: number
}
let writes: Write[]
let manifests: Record<number, ReaderManifest>
let recaps: Record<number, unknown>
let gone: Record<number, unknown>
/** While set, a position written for this chapter waits. */
let stuck: { chapter: number; until: Promise<void> } | null
let credits: Promise<unknown> | null
let path: string
let root: Root
let host: HTMLDivElement

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } })

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  writes = []
  recaps = {}
  gone = {}
  stuck = null
  credits = null
  seen.bank = 0
  seen.broken.clear()
  seen.short.clear()
  seen.probe = null
  manifests = { 5: chapter(5, { resumePage: 2 }), 6: chapter(6), 7: chapter(7) }
  setProgressDebounceForTest(20, 20)
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input instanceof Request ? input.url : input)
    if (url.includes('initialize.json')) return json({ apiRoot: '/api/v1' })
    const [, id, rest] = /reader\/chapter\/(\d+)(\/[^?]*)?/.exec(url) ?? []
    if (!id) return json({}, 404)
    if (rest === '/progress') {
      writes.push({ chapter: Number(id), ...JSON.parse(String(init?.body)) })
      if (stuck?.chapter === Number(id)) await stuck.until
      return json({})
    }
    if (rest === '/recap') return json(recaps[Number(id)] ?? { page: null, offset: null })
    if (rest === '/bookmarks') return json([])
    if (rest === '/credits' && credits) return json(await credits)
    if (!rest && gone[Number(id)]) return json(gone[Number(id)], 404)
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
  resetSitting()
  vi.restoreAllMocks()
})

function Where() {
  path = useLocation().pathname
  return null
}

const until = (check: () => void) => vi.waitFor(async () => {
  await act(async () => new Promise((resolve) => setTimeout(resolve, 20)))
  check()
}, 4000)
const rest = (ms: number) => act(async () => new Promise((resolve) => setTimeout(resolve, ms)))
const badge = () => [...host.querySelectorAll('[role="status"]')].map((el) => el.textContent).find((text) => text?.startsWith('Page '))
const surface = () => host.querySelector<HTMLElement>('.reader-surface')!
const parts = () => [...host.querySelectorAll<HTMLElement>('.reader-strip-part')].map((el) => Number(el.dataset.chapter))
const image = (id: number, index: number) =>
  host.querySelector<HTMLElement>(`.reader-strip-part[data-chapter="${id}"] img[data-chapter-page="${index}"]`)!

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
/** Scrolls by hand so the middle of the screen is `share` of the way down a page. */
async function middleOn(id: number, index: number, share = 0.5) {
  await act(async () => {
    surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
    const box = image(id, index).getBoundingClientRect()
    surface().scrollTop += box.top + box.height * share - surface().clientHeight / 2
  })
}
const last = `Page ${PAGES} of ${PAGES}`
const toEndOf5 = async () => {
  await openReader(5, `Page 3 of ${PAGES}`)
  await middleOn(5, 4)
  await until(() => expect(parts()).toEqual([5, 6]))
}

it('starts a joined chapter below its banner, whatever the recap says', () => {
  expect(joinedStartOf(1, 0, null)).toBeNull()
  expect(joinedStartOf(1, 0.4, null)).toEqual({ page: 1, cut: 0.4, recap: null, whole: null })
  expect(joinedStartOf(1, 0.4, { page: 0, offset: 0.5 })).toEqual({ page: 1, cut: 0.4, recap: 'skipped', whole: null })
  expect(joinedStartOf(1, 0.4, { page: 1, offset: 0.1 })).toEqual({ page: 1, cut: 0.4, recap: 'skipped', whole: null })
  expect(joinedStartOf(1, 0.4, { page: 1, offset: 0.6 })).toEqual({ page: 1, cut: 0.6, recap: 'skipped', whole: { page: 1, cut: 0.4 } })
  expect(joinedStartOf(1, 0.4, { page: 3, offset: 0.1 })).toEqual({ page: 3, cut: 0.1, recap: 'skipped', whole: { page: 1, cut: 0.4 } })
})

/** Everything written for a chapter that the server would take as having read it. */
const completing = (id: number, pages = PAGES) =>
  writes.filter((write) => write.chapter === id && (write.completed || (write.pageIndex >= pages - 1 && write.completed !== false)))
const press = (key: string) => act(async () => void window.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true })))

describe('a chapter whose end never showed', () => {
  const alone = (over: Partial<ReaderManifest> = {}) => chapter(5, { resumePage: 2, ...over }, { autoNextChapter: false })

  it('is not finished by a jump to its end', async () => {
    seen.broken = new Set(['5-4', '5-5'])
    manifests[5] = alone()
    await openReader(5, `Page 3 of ${PAGES}`)
    await press('End')
    await until(() => expect(image(5, PAGES - 1).dataset.failed).toBe('true'))
    await until(() => expect(image(5, PAGES - 1).getBoundingClientRect().top).toBeLessThan(surface().clientHeight / 2))
    // Again with nothing left to scroll, so the strip does not correct the page asked for.
    await rest(200)
    await press('End')
    await rest(300)
    expect(completing(5)).toEqual([])
    // Nor by going on from there.
    await rest(800)
    for (let i = 0; i < 3; i++) {
      await press('PageDown')
      await rest(400)
    }
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    await rest(100)
    expect(completing(5)).toEqual([])
  })

  it('is finished by the same jump when the page is there', async () => {
    manifests[5] = alone()
    await openReader(5, `Page 3 of ${PAGES}`)
    await press('End')
    await until(() => expect(completing(5)).not.toEqual([]))
  })

  it('is not finished by leaving its only page', async () => {
    seen.broken = new Set(['5-0'])
    manifests[5] = alone({ pageCount: 1, pageSizes: [[80, 200]], resumePage: 0 })
    await openReader(5, 'Page 1 of 1')
    await until(() => expect(image(5, 0).dataset.failed).toBe('true'))
    await rest(800)
    for (let i = 0; i < 4; i++) await press('PageDown')
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    await rest(100)
    expect(completing(5, 1)).toEqual([])
  })

  it('is not finished by the paged layout it has before its settings are in', async () => {
    seen.broken = new Set(['5-0'])
    // A page of a book's shape, which the default settings show one at a time.
    manifests[5] = alone({ pageCount: 1, pageSizes: [[1000, 1400]], resumePage: 0 })
    await openReader(5, 'Page 1 of 1')
    await until(() => expect(image(5, 0).dataset.failed).toBe('true'))
    await rest(800)
    for (let i = 0; i < 4; i++) await press('PageDown')
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    await rest(100)
    expect(completing(5, 1)).toEqual([])
  })

  it('is not finished by leaving while its layout is still being found out', async () => {
    let know!: (webtoon: boolean) => void
    seen.probe = new Promise((resolve) => (know = resolve))
    manifests[5] = chapter(5, { pageCount: 1, pageSizes: undefined, resumePage: 0 }, { autoNextChapter: false, mode: 'paged', autoWebtoon: true })
    await act(async () =>
      root.render(
        <StoryProviders router={{ path: '/read/:chapterId', initialEntries: ['/read/5'] }}>
          <ReaderPage />
        </StoryProviders>,
      ),
    )
    await rest(600)
    expect(badge()).toBeUndefined()
    seen.bank = 9
    await act(async () => void window.dispatchEvent(new Event('pagehide')))
    await rest(100)
    expect(writes).toEqual([])
    await act(async () => know(false))
    await until(() => expect(badge()).toBe('Page 1 of 1'))
    await act(async () => void window.dispatchEvent(new Event('pagehide')))
    await until(() => expect(completing(5, 1)).not.toEqual([]))
  })

  it('is not finished by looking for its layout again while looking back into it', async () => {
    manifests[5] = chapter(5, { pageSizes: undefined, resumePage: 0 }, { autoNextChapter: false, mode: 'paged' })
    manifests[6] = chapter(6, { resumePage: 0 }, { autoNextChapter: false, mode: 'paged' })
    await openReader(6, `Page 1 of ${PAGES}`)
    await rest(900)
    await press('ArrowRight')
    await until(() => expect(path).toBe('/read/5'))
    await until(() => expect(badge()).toBe(last))
    await rest(300)
    const click = (element: Element | null | undefined) => act(async () => void (element as HTMLElement).click())
    await click(host.querySelector('button[aria-label="Reader settings"]'))
    const page = () => [...document.querySelectorAll('button')].find((button) => /^Chapters/.test(button.textContent ?? '') && !button.getAttribute('aria-label'))
    await until(() => expect(page()).toBeDefined())
    await click(page())
    const toggle = () =>
      [...document.querySelectorAll<HTMLInputElement>('input[role="switch"]')].find((input) =>
        /Scroll webtoon chapters/.test(input.getAttribute('aria-label') ?? input.labels?.[0]?.textContent ?? ''))
    await until(() => expect(toggle()).toBeDefined())
    writes = []
    seen.bank = 9
    seen.probe = new Promise(() => {})
    await click(toggle())
    await rest(300)
    expect(completing(5)).toEqual([])
  })

  it('is not finished while its last page is still loading', async () => {
    manifests[5] = alone()
    await openReader(5, `Page 3 of ${PAGES}`)
    await until(() => expect(image(5, PAGES - 1).dataset.loaded).toBe('true'))
    delete image(5, PAGES - 1).dataset.loaded
    await act(async () => {
      surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
      surface().scrollTop = surface().scrollHeight
    })
    await rest(800)
    await press('PageDown')
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    await rest(100)
    expect(completing(5)).toEqual([])
  })
})

describe('the last page of a chapter', () => {
  it('is another one once credit pages are found, and has to be shown itself', async () => {
    let found!: (answer: unknown) => void
    credits = new Promise((resolve) => (found = resolve))
    manifests[5] = chapter(5, { resumePage: 2 }, { autoNextChapter: false, hideCredits: true })
    await openReader(5, `Page 3 of ${PAGES}`)
    await until(() => expect(image(5, PAGES - 1).dataset.loaded).toBe('true'))
    await until(() => expect(image(5, PAGES - 2).dataset.loaded).toBe('true'))
    delete image(5, PAGES - 2).dataset.loaded
    await middleOn(5, 3)
    await act(async () => found({ headPages: 0, headOffset: 0, tailPages: 1, tailOffset: 0, pageVersion: manifests[5].pageVersion }))
    await until(() => expect(badge()).toBe(`Page 4 of ${PAGES - 1}`))
    await press('End')
    await rest(200)
    await press('End')
    await rest(400)
    expect(completing(5)).toEqual([])
    await act(async () => void image(5, PAGES - 2).dispatchEvent(new Event('load')))
    await until(() => expect(completing(5)).not.toEqual([]))
  })

  it('stays read when the layout changes to Continuous behind the warning about a missing chapter', async () => {
    manifests[5] = chapter(
      5,
      { pageCount: 1, pageSizes: [[80, 200]], nextChapterId: 7, nextChapterLabel: 'Ch.7', nextChapterNumber: 7 },
      { mode: 'paged' },
    )
    const click = (button: Element | null | undefined) => act(async () => void button!.dispatchEvent(new MouseEvent('click', { bubbles: true })))
    await openReader(5, 'Page 1 of 1')
    await rest(900)
    await click(host.querySelector('button[aria-label^="Next chapter"]'))
    await until(() => expect(host.querySelector('.reader-end')).not.toBeNull())
    await press('3')
    await rest(900)
    await click([...host.querySelectorAll('.reader-end button')].find((button) => button.textContent?.includes('Ch. 7')))
    await until(() => expect(path).toBe('/read/7'))
    await until(() => expect(completing(5, 1)).not.toEqual([]))
  })
})

describe('auto-scroll', () => {
  it('waits at a last page still on its way with the next chapter below it', async () => {
    localStorage.setItem('maki-reader-autoscroll-speed', '10')
    await toEndOf5()
    await until(() => expect(image(5, PAGES - 1).dataset.loaded).toBe('true'))
    await middleOn(5, PAGES - 1, 0.25)
    delete image(5, PAGES - 1).dataset.loaded
    await press('a')
    const below = () => image(5, PAGES - 1).getBoundingClientRect().bottom - surface().getBoundingClientRect().bottom
    await until(() => expect(Math.abs(below())).toBeLessThan(3))
    await rest(700)
    expect(Math.abs(below())).toBeLessThan(3)
    await act(async () => void image(5, PAGES - 1).dispatchEvent(new Event('load')))
    await until(() => expect(below()).toBeLessThan(-20))
    expect(path).toBe('/read/5')
  })

  it('goes into a short next chapter from a pixel above the end', async () => {
    localStorage.setItem('maki-reader-autoscroll-speed', '10')
    seen.short.add('6-0')
    manifests[6] = chapter(6, { pageCount: 1, pageSizes: [[80, 20]] })
    await toEndOf5()
    await until(() => expect(image(6, 0).dataset.loaded).toBe('true'))
    delete image(6, 0).dataset.loaded
    await act(async () => {
      surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
      surface().scrollTop = surface().scrollHeight - surface().clientHeight - 1
    })
    await rest(300)
    expect(path).toBe('/read/5')
    await press('a')
    await act(async () => void image(6, 0).dispatchEvent(new Event('load')))
    await until(() => expect(path).toBe('/read/6'))
  })
})

describe('the joined strip', () => {
  it('goes into a next chapter of which no page can be loaded, and on from there', async () => {
    seen.broken = new Set(Array.from({ length: PAGES }, (_, index) => `6-${index}`))
    await toEndOf5()
    await middleOn(6, 2)
    await until(() => expect(path).toBe('/read/6'))
    expect(badge()).toBe(`Page 1 of ${PAGES}`)
    await rest(900)
    await act(async () => void (surface().scrollTop = surface().scrollHeight))
    await press('PageDown')
    await until(() => expect(path).toBe('/read/7'))
    await rest(100)
    expect(completing(6)).toEqual([])
  })

  it('goes into a next chapter too short for the middle when its page comes late', async () => {
    seen.short.add('6-0')
    manifests[6] = chapter(6, { pageCount: 1, pageSizes: [[80, 20]] })
    await toEndOf5()
    await until(() => expect(image(6, 0).dataset.loaded).toBe('true'))
    delete image(6, 0).dataset.loaded
    await act(async () => {
      surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
      surface().scrollTop = surface().scrollHeight
    })
    await rest(300)
    expect(path).toBe('/read/5')
    await act(async () => void image(6, 0).dispatchEvent(new Event('load')))
    await until(() => expect(path).toBe('/read/6'))
    await rest(100)
    seen.bank = 9
    await act(async () => void window.dispatchEvent(new Event('pagehide')))
    await until(() => expect(completing(6, 1)).not.toEqual([]))
  })

  it('goes into a next chapter too short for the middle whose only page is lost, and on from there', async () => {
    seen.short.add('6-0')
    seen.broken.add('6-0')
    manifests[6] = chapter(6, { pageCount: 1, pageSizes: [[80, 20]] })
    await toEndOf5()
    await until(() => expect(image(6, 0).dataset.failed).toBe('true'))
    await act(async () => {
      surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
      surface().scrollTop = surface().scrollHeight
    })
    await until(() => expect(path).toBe('/read/6'))
    for (let i = 0; i < 4 && path !== '/read/7'; i++) {
      await rest(900)
      await press('PageDown')
    }
    await until(() => expect(path).toBe('/read/7'))
    await rest(100)
    expect(completing(6, 1)).toEqual([])
    expect(completing(5)).not.toEqual([])
  })

  it.each([false, true])('stays in a lost short chapter at the end while the one above fills the middle, another below it: %s', async (more) => {
    seen.short.add('6-0')
    seen.broken.add('6-0')
    manifests[6] = chapter(6, {
      pageCount: 1, pageSizes: [[80, 20]], ...(more ? {} : { nextChapterId: null, nextChapterLabel: null, nextChapterNumber: null }),
    })
    await toEndOf5()
    await until(() => expect(image(6, 0).dataset.failed).toBe('true'))
    const went: string[] = []
    // The divider out of the way, so the last page of the chapter above is what the middle shows.
    host.querySelector<HTMLElement>('.reader-divider')!.style.display = 'none'
    host.querySelector<HTMLElement>(`.reader-strip-part[data-chapter="6"]`)!.style.cssText = 'height: 60px; overflow: hidden'
    await act(async () => {
      surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
      surface().scrollTop = surface().scrollHeight
    })
    await until(() => expect(path).toBe('/read/6'))
    for (let i = 0; i < 20; i++) {
      await rest(20)
      went.push(path)
    }
    expect(new Set(went)).toEqual(new Set(['/read/6']))
    // Wider pages move the end further down, so the place it was entered at says nothing any more.
    for (const page of host.querySelectorAll<HTMLElement>('.reader-strip-part[data-chapter="5"] img')) page.style.height = '2000px'
    await act(async () => void (surface().scrollTop = surface().scrollHeight))
    await rest(100)
    // Scrolling back up is how to get to the other one.
    await middleOn(5, 4)
    await until(() => expect(path).toBe('/read/5'))
  })

  it('finishes the chapter above and opens the next where the middle is', async () => {
    await toEndOf5()
    expect(host.querySelector('.reader-divider')?.textContent).toBe(`Ch. 5 readCh. 6${PAGES} pages`)
    const strip = surface()
    seen.bank = 42
    writes = []
    await middleOn(6, 1)
    await until(() => expect(path).toBe('/read/6'))
    expect(surface()).toBe(strip)
    expect(badge()).toBe(`Page 2 of ${PAGES}`)
    await rest(80)
    expect(writes.filter((write) => write.chapter === 6)).toEqual([])
    expect(writes.filter((write) => write.chapter === 5).at(-1)).toMatchObject({ pageIndex: PAGES - 1, completed: true, seconds: 42 })
    await middleOn(6, 2)
    await until(() => expect(writes.at(-1)).toMatchObject({ chapter: 6, pageIndex: 2 }))
    expect(writes.filter((write) => write.chapter === 6 && write.completed)).toEqual([])
  })

  it('opens the next without finishing the chapter above when its last pages never showed', async () => {
    await toEndOf5()
    await until(() => expect(image(5, PAGES - 1).dataset.loaded).toBe('true'))
    for (const index of [PAGES - 2, PAGES - 1]) {
      image(5, index).dataset.failed = 'true'
      delete image(5, index).dataset.loaded
    }
    writes = []
    await middleOn(6, 1)
    await until(() => expect(path).toBe('/read/6'))
    await rest(80)
    expect(writes.filter((write) => write.chapter === 5 && (write.completed || write.pageIndex === PAGES - 1))).toEqual([])
  })

  it('looks back over the divider without writing the chapter above', async () => {
    await toEndOf5()
    await middleOn(6, 0)
    await until(() => expect(path).toBe('/read/6'))
    await middleOn(5, 5)
    await until(() => expect(path).toBe('/read/5'))
    expect(badge()).toBe(last)
    writes = []
    seen.bank = 9
    await rest(120)
    expect(writes.filter((write) => write.chapter === 5)).toEqual([])
    // Moving inside it is reading it again.
    await middleOn(5, 3)
    await until(() => expect(writes.at(-1)).toMatchObject({ chapter: 5, pageIndex: 3 }))
  })

  it('writes nothing newer for a chapter while an older position of it is still on its way', async () => {
    await toEndOf5()
    await middleOn(6, 0)
    await until(() => expect(path).toBe('/read/6'))
    await middleOn(6, 1)
    await until(() => expect(writes.at(-1)).toMatchObject({ chapter: 6, pageIndex: 1 }))
    let land = () => {}
    stuck = { chapter: 6, until: new Promise((resolve) => (land = resolve)) }
    writes = []
    await middleOn(5, 5)
    await until(() => expect(path).toBe('/read/5'))
    await until(() => expect(writes.map((write) => write.chapter)).toEqual([6]))
    await middleOn(6, 2)
    await until(() => expect(path).toBe('/read/6'))
    await middleOn(6, 3)
    await until(() => expect(badge()).toBe(`Page 4 of ${PAGES}`))
    await rest(120)
    expect(writes.filter((write) => write.chapter === 6)).toHaveLength(1)
    stuck = null
    await act(async () => land())
    await until(() => expect(writes.at(-1)).toMatchObject({ chapter: 6, pageIndex: 3 }))
  })

  it('lets the chapter above go three screens in, with the page on the screen in its place', async () => {
    manifests[6] = chapter(6, { pageCount: 14, pageSizes: Array.from({ length: 14 }, () => [80, 200]) })
    await toEndOf5()
    await middleOn(6, 0)
    await until(() => expect(path).toBe('/read/6'))
    await middleOn(6, 5)
    await until(() => expect(badge()).toBe('Page 6 of 14'))
    const before = image(6, 5).getBoundingClientRect().top
    expect(parts()).toEqual([5, 6])
    await until(() => expect(parts()).toEqual([6]))
    expect(Math.abs(image(6, 5).getBoundingClientRect().top - before)).toBeLessThan(0.05)
    expect(badge()).toBe('Page 6 of 14')
  })

  it('leaves a chapter already begun to the pull, which opens it at its place', async () => {
    manifests[6] = chapter(6, { resumePage: 3 })
    await openReader(5, `Page 3 of ${PAGES}`)
    await middleOn(5, 5)
    // The break says Loading until chapter 6 has answered.
    await until(() => expect(vi.mocked(fetch).mock.calls.some(([input]) => /chapter\/6$/.test(String(input)))).toBe(true))
    await until(() => expect(host.querySelector('.reader-divider')).toBeNull())
    await rest(100)
    expect(parts()).toEqual([5])
    expect(host.querySelector('.reader-divider')).toBeNull()
  })

  it('does not join over a skipped number, or with auto-advance off', async () => {
    manifests[5] = chapter(5, { resumePage: 2, nextChapterId: 7, nextChapterLabel: 'Ch.7', nextChapterNumber: 7 })
    await openReader(5, `Page 3 of ${PAGES}`)
    await middleOn(5, 5)
    await rest(300)
    expect(host.querySelector('.reader-divider')).toBeNull()
    await act(async () => root.unmount())
    root = createRoot(host)
    manifests[5] = chapter(5, { resumePage: 2 }, { autoNextChapter: false })
    await openReader(5, `Page 3 of ${PAGES}`)
    await middleOn(5, 5)
    await rest(300)
    expect(host.querySelector('.reader-divider')).toBeNull()
  })

  it('says so when the next chapter cannot be opened, and stays', async () => {
    gone[6] = { seriesId: 1, seriesTitle: 'Series', seriesCoverUrl: null, label: 'Ch.6', hasFile: true, nextChapterId: null, nextChapterLabel: null }
    await openReader(5, `Page 3 of ${PAGES}`)
    await middleOn(5, 5)
    await until(() => expect(host.querySelector('.reader-divider[data-state="failed"]')?.textContent).toContain("Ch. 6 can't be opened"))
    expect(path).toBe('/read/5')
  })

  /** Chapters 5 and 6 of the series, then one of another. */
  const startSitting = () =>
    act(async () => {
      const at = (id: number) => ({ id, label: `Ch.${id}`, number: id, end: null, page: 0, pageCount: PAGES, seconds: null })
      const now = Date.now()
      resetSitting({
        startedAt: now, usedAt: now, done: [], current: 5, seconds: 0, whole: true,
        series: [
          { id: 1, title: 'Series', coverUrl: null, chapters: [at(5), at(6)] },
          { id: 2, title: 'Other', coverUrl: null, chapters: [at(20)] },
        ],
      })
    })
  const inBar = () => host.querySelector('.reader-sitting-text')?.textContent

  it('finishes the chapter above for a sitting, which stays named while looking back into it', async () => {
    await openReader(5, `Page 3 of ${PAGES}`)
    await startSitting()
    await middleOn(5, 4)
    await until(() => expect(parts()).toEqual([5, 6]))
    await middleOn(6, 0)
    await until(() => expect(path).toBe('/read/6'))
    await until(() => expect(getSitting().sitting).toMatchObject({ done: [5], current: 6 }))
    expect(inBar()).toBe('1 of 2 series')
    await middleOn(5, 5)
    await until(() => expect(path).toBe('/read/5'))
    expect(inBar()).toBe('1 of 2 series')
    expect(getSitting().sitting).toMatchObject({ done: [5], current: 6 })
  })

  it('takes the joined chapter away again when it was read elsewhere, until it has been scrolled into', async () => {
    await openReader(5, `Page 3 of ${PAGES}`)
    await startSitting()
    await middleOn(5, 4)
    await until(() => expect(parts()).toEqual([5, 6]))
    const leave = () => act(async () => reconcileSitting([6, 20], { left: [{ chapterId: 20, page: 0, pageCount: 0 }], read: [6] }))
    await leave()
    await until(() => expect(parts()).toEqual([5]))
    expect(badge()).toBe(`Page 5 of ${PAGES}`)
  })

  it('does not finish a chapter of a sitting that was only opened at its last page', async () => {
    manifests[4] = chapter(4)
    await openReader(5, `Page 3 of ${PAGES}`)
    await startSitting()
    // Turning back out of its first page opens 5 at its end, as the tile of its last page does.
    await act(async () => root.unmount())
    root = createRoot(host)
    await act(async () =>
      root.render(
        <StoryProviders router={{ path: '/read/:chapterId', initialEntries: [`/read/5?page=${PAGES}`] }}>
          <Where />
          <ReaderPage />
        </StoryProviders>,
      ),
    )
    await until(() => expect(badge()).toBe(last))
    await rest(120)
    expect(inBar()).toBe('1 of 2 series')
    expect(writes.filter((write) => write.chapter === 5)).toEqual([])
    expect(getSitting().sitting?.done).toEqual([])
    // Moving in it and reaching the end again is reading it.
    await middleOn(5, 3)
    await until(() => expect(badge()).toBe(`Page 4 of ${PAGES}`))
    await middleOn(5, 5)
    await until(() => expect(getSitting().sitting?.done).toEqual([5]))
  })

  it('goes on with the next series of a sitting when the next chapter cannot be opened', async () => {
    gone[6] = { seriesId: 1, seriesTitle: 'Series', seriesCoverUrl: null, label: 'Ch.6', hasFile: true, nextChapterId: null, nextChapterLabel: null }
    await openReader(5, `Page 3 of ${PAGES}`)
    await startSitting()
    await middleOn(5, 5)
    await until(() => expect(getSitting().sitting?.series.map((s) => s.chapters.map((c) => c.id))).toEqual([[5], [20]]))
    await until(() => expect(host.querySelector('.reader-divider')).toBeNull())
    // Pulled past its end, the strip opens the end screen with the other series next.
    await until(() => {
      surface()?.scrollTo(0, surface().scrollHeight)
      surface()?.dispatchEvent(new WheelEvent('wheel', { deltaY: 400 }))
      expect(host.querySelector('.reader-end-sitting .reader-end-next-label')?.textContent).toBe('Other')
    })
  })

  it('leaves a recap out with Skip recaps on, and brings it back for a jump into it', async () => {
    manifests[5] = chapter(5, { resumePage: 2 }, { autoSkipRecap: true })
    recaps[6] = { page: 2, offset: 0.25 }
    await toEndOf5()
    expect(image(6, 1)).toBeNull()
    expect(image(6, 2).closest<HTMLElement>('.reader-strip-page')?.dataset.cut).toBe('true')
    await middleOn(6, 2, 0.6)
    await until(() => expect(path).toBe('/read/6'))
    expect(badge()).toBe(`Page 3 of ${PAGES}`)
    await act(async () => void window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Home', code: 'Home', bubbles: true, cancelable: true })))
    await until(() => expect(image(6, 0)).not.toBeNull())
    await until(() => expect(badge()).toBe(`Page 1 of ${PAGES}`))
  })

  const divider = () => host.querySelector<HTMLElement>('.reader-divider')!
  const showButton = () => divider().querySelector('button')
  /** Presses Show. The break stays where it is, give or take half the row that goes from it, with the recap right below. */
  const showRecap = async () => {
    const before = divider().getBoundingClientRect().top
    await act(async () => showButton()!.click())
    await until(() => expect(image(6, 0)).not.toBeNull())
    expect(showButton()).toBeNull()
    expect(divider().textContent).toContain(`${PAGES} pages`)
    await until(() => expect(Math.abs(divider().getBoundingClientRect().top - before)).toBeLessThan(24))
    const gap = image(6, 0).getBoundingClientRect().top - divider().getBoundingClientRect().bottom
    expect(Math.abs(gap)).toBeLessThan(2)
  }
  const middleOnDivider = () =>
    act(async () => {
      surface().dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
      const box = divider().getBoundingClientRect()
      surface().scrollTop += box.top + box.height / 2 - surface().clientHeight / 2
    })

  describe('a skipped recap', () => {
    beforeEach(() => {
      manifests[5] = chapter(5, { resumePage: 2 }, { autoSkipRecap: true })
      manifests[6] = chapter(6, {}, { autoSkipRecap: true })
      recaps[6] = { page: 2, offset: 0.25 }
    })

    it('comes back from the break before the chapter is scrolled into, and is not offered again', async () => {
      await toEndOf5()
      await middleOnDivider()
      expect(divider().textContent).toContain('Recap skipped')
      await showRecap()
      expect(path).toBe('/read/5')
      await middleOn(6, 0)
      await until(() => expect(badge()).toBe(`Page 1 of ${PAGES}`))
      await rest(200)
      expect(host.querySelector('.reader-recap-skip')).toBeNull()
    })

    it('comes back once the chapter is scrolled into', async () => {
      await toEndOf5()
      await middleOn(6, 2, 0.4)
      await until(() => expect(path).toBe('/read/6'))
      await rest(200)
      expect(host.querySelector('.reader-recap-skip')).toBeNull()
      await showRecap()
      await until(() => expect(badge()).toBe(`Page 1 of ${PAGES}`))
      expect(host.querySelector('.reader-recap-skip')).toBeNull()
    })

    it('comes back after looking back into the chapter above', async () => {
      await toEndOf5()
      await middleOn(6, 2, 0.6)
      await until(() => expect(path).toBe('/read/6'))
      await middleOn(5, 5, 0.9)
      await until(() => expect(path).toBe('/read/5'))
      await showRecap()
      await middleOn(6, 0)
      await until(() => expect(path).toBe('/read/6'))
      await until(() => expect(badge()).toBe(`Page 1 of ${PAGES}`))
      expect(image(6, 1)).not.toBeNull()
    })

    it('comes back when it ends on the first page', async () => {
      recaps[6] = { page: 0, offset: 0.5 }
      await toEndOf5()
      await middleOnDivider()
      const box = () => image(6, 0).closest<HTMLElement>('.reader-strip-page')!
      expect(box().dataset.cut).toBe('true')
      await showRecap()
      await until(() => expect(box().dataset.cut).toBeUndefined())
    })
  })

  it('says nothing of a recap in a chapter without one', async () => {
    manifests[5] = chapter(5, { resumePage: 2 }, { autoSkipRecap: true })
    await toEndOf5()
    expect(showButton()).toBeNull()
  })
})
