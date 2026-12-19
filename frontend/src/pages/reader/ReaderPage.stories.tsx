import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { useLocation } from 'react-router-dom'
import { api, emptyApi, failWith, getHang, getJson, neverResolve } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import { bodyOf, clickBtn, clickText, noRole, phoneViewport, route, seeRole, seeText, type Scope } from '../../../.storybook/storyHelpers'
import type { ReaderManifest } from '../../api/reader'
import ReaderPage from './ReaderPage'
import { setProgressDebounceForTest } from './useReaderProgress'

const open = (id: number | string) => route('/read/:chapterId', [`/read/${id}`])

const meta = {
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...open(1132) },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>
type User = Parameters<NonNullable<Story['play']>>[0]['userEvent']

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms))
const pageImg = (c: Scope, n: number, ch = 'Chapter 132') => c.findByRole('img', { name: `${ch} - page ${n}` })
const seePage = (c: Scope, n: number, ch = 'Chapter 132') => seeRole(c, 'img', `${ch} - page ${n}`)
const hasText = async (c: Scope, t: string) => expect(await c.findByText(t)).toBeInTheDocument()
const expectLeft = async (c: Scope, n: number, left: string) => expect((await pageImg(c, n)).style.left).toBe(left)

const withManifest = (id: number, over: Partial<ReaderManifest> = {}, prefs?: Partial<ReaderManifest['prefs']>) =>
  getJson('/reader/chapter/:id', { ...chapters[id], ...over, ...(prefs ? { prefs: { ...chapters[id].prefs, ...prefs } } : {}) })

const redirectPages = (kind: 'strip' | 'spread', id: number) =>
  http.get(api(`/reader/chapter/${id}/page/:n`), ({ params }) => HttpResponse.redirect(`/mock/${kind}/${id}/${Number(params.n) + 1}.svg`))

const watchProgress = <T,>(arr: T[], filter?: (id: string) => boolean) =>
  http.put(api('/reader/chapter/:id/progress'), async ({ params, request }) => {
    if (!filter || filter(String(params.id))) arr.push((await request.json()) as T)
    return new HttpResponse(null, { status: 204 })
  })

const fastDebounce = (arr: unknown[], ms = 100, max = 5000) => () => {
  arr.length = 0
  setProgressDebounceForTest(ms, max)
  return () => setProgressDebounceForTest(null, null)
}

const chapter = (id: number | string, play?: Story['play'], msw?: HttpHandler[], extra?: Partial<Story>): Story => ({
  parameters: { ...open(id), ...(msw ? { msw } : {}) }, ...(play ? { play } : {}), ...extra,
})

const splitStory = (id: number, play: Story['play'], over: Partial<ReaderManifest> = {}, extraMsw: HttpHandler[] = [], extra?: Partial<Story>) =>
  chapter(id, play, [withManifest(1132, { chapterId: id, ...over }, { splitWide: 'split' }), redirectPages('spread', id), ...extraMsw], extra)

const endStory = (id: number, page: number, ch: string, after: (c: Scope, el: HTMLElement, u: User) => Promise<void>) =>
  chapter(id, async ({ canvas: c, canvasElement: el, userEvent: u }) => { await pageImg(c, page, ch); await u.keyboard('{ArrowLeft}'); await after(c, el, u) })

let chapterRequests = 0
const failStory = (status: number, msg: string, code: string | undefined, check: (c: Scope) => Promise<void>) =>
  chapter(1132, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await check(c)
    const retry = await clickBtn(c, u, 'Try again')
    await waitFor(() => expect(retry).not.toBeInTheDocument())
    await expect(el.querySelector('.reader-page-skeleton')).not.toBeNull()
  }, [http.get(api('/reader/chapter/:id'), () => (chapterRequests++ === 0 ? failWith(status, msg, code) : neverResolve()))], {
    beforeEach: () => { chapterRequests = 0 },
  })

async function tapSurface(el: HTMLElement, u: User, ry = 0.5) {
  const s = el.querySelector<HTMLElement>('.reader-surface')
  if (!s) throw new Error('The reader surface did not render')
  const b = s.getBoundingClientRect()
  await u.pointer({ keys: '[MouseLeft]', target: s, coords: { clientX: b.left + b.width / 2, clientY: b.top + b.height * ry } })
  return s
}

async function openChromeBtn(c: Scope, el: HTMLElement, u: User, name: string) {
  await pageImg(c, 6); await tapSurface(el, u); await clickBtn(c, u, name); return bodyOf(el)
}

async function tallSurface(c: Scope, el: HTMLElement) {
  await pageImg(c, 1, 'Chapter 40')
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  await waitFor(() => expect(s.scrollHeight).toBeGreaterThan(s.clientHeight * 2))
  return s
}

export const PagedManga: Story = chapter(1132, async ({ canvas: c }) => { await seePage(c, 6); await hasText(c, 'Page 6 of 18') })

export const ToolbarOpen: Story = chapter(1132, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await pageImg(c, 6); await tapSurface(el, u)
  await seeRole(c, 'link', 'Back to series'); await seeRole(c, 'button', 'Toggle bookmark'); await seeText(c, '6 / 18')
})

export const SettingsOpen: Story = chapter(1132, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await seeRole(await openChromeBtn(c, el, u, 'Reader settings'), 'button', /^Reading profile: /)
  await waitFor(() => expect(el.ownerDocument.querySelector('.reader-settings-scope')).toHaveTextContent(/profile and every series using it/))
})

export const ChangingLayoutInSettings: Story = chapter(1132, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await clickText(await openChromeBtn(c, el, u, 'Reader settings'), u, 'Continuous')
  await expect(await c.findByRole('img', { name: 'Chapter 132 - page 18' }, { timeout: 5000 })).toBeInTheDocument()
})

export const ThumbnailStrip: Story = chapter(1132, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 6); await u.keyboard('t')
  await expect(await c.findByRole('button', { name: 'Go to page 4 (bookmarked)' })).toBeInTheDocument()
  await waitFor(() => expect(c.getByRole('button', { name: 'Go to page 6' })).toHaveAttribute('aria-current', 'true'))
})

export const NoteMarkersOnThumbnails: Story = chapter(1132, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 6); await u.keyboard('t')
  await expect(await c.findByRole('button', { name: 'Go to page 2 (has notes)' })).toHaveAttribute('data-noted', 'true')
  await expect(await c.findByRole('button', { name: 'Go to page 12 (has notes)' })).toBeInTheDocument()
})

export const NotesPanelOpens: Story = chapter(1132, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  const body = await openChromeBtn(c, el, u, 'Notes (3)')
  await seeRole(body, 'dialog', 'Notes, Chapter 132'); await seeText(body, /tea cups/)
  await u.keyboard('{Escape}')
  await waitFor(() => noRole(body, 'dialog', 'Notes, Chapter 132'))
  await seePage(c, 6)
})

export const NotesPanelKeepsPageKeys: Story = chapter(1132, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  const body = await openChromeBtn(c, el, u, 'Notes (3)')
  await u.type(await body.findByRole('textbox', { name: 'Write a note' }), 'Typing {ArrowLeft}b t')
  await seePage(c, 6)
})

export const NotesFromAnInboxLink: Story = chapter('1132?notes=3', async ({ canvasElement: el }) => {
  await seeRole(bodyOf(el), 'dialog', 'Notes, Chapter 132')
  await waitFor(() => expect(el.ownerDocument.getElementById('note-thread-3')).toHaveAttribute('data-highlight'))
})

export const KeyboardShortcuts: Story = chapter(1132, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 6); await u.keyboard('?')
  const dialog = await c.findByRole('dialog', { name: 'Keyboard shortcuts' })
  await waitFor(() => expect(dialog).toBeVisible())
  await u.keyboard('{Escape}')
  await expect(c.queryByRole('dialog')).not.toBeInTheDocument()
})

export const PagingForward: Story = chapter(1132, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 6); await u.keyboard('{ArrowLeft}'); await seePage(c, 7)
})

function LocationProbe() {
  const { pathname, search } = useLocation()
  return <output data-testid="location">{pathname + search}</output>
}

const peekWrites: { pageIndex: number }[] = []
export const OpensAtAnAskedPageWithoutSaving: Story = chapter(
  '7801?page=3',
  async ({ canvas: c, userEvent: u }) => {
    await seePage(c, 3)
    await waitFor(() => expect(c.getByTestId('location')).toHaveTextContent(/^\/read\/7801$/))
    await wait(1300)
    window.dispatchEvent(new PageTransitionEvent('pagehide'))
    await wait(200)
    await expect(peekWrites).toHaveLength(0)
    await u.keyboard('{ArrowLeft}'); await seePage(c, 4)
    await waitFor(() => expect(peekWrites.some((w) => w.pageIndex === 3)).toBe(true))
  },
  [withManifest(1132, { chapterId: 7801 }), watchProgress(peekWrites, (id) => id === '7801')],
  {
    decorators: [(Story) => (<><Story /><LocationProbe /></>)],
    beforeEach: () => {
      const reset = fastDebounce(peekWrites, 100, 100)()
      const hasFocus = document.hasFocus
      document.hasFocus = () => true
      return () => { document.hasFocus = hasFocus; reset() }
    },
  },
)

export const ContinuousWebtoon: Story = chapter(3040, async ({ canvas: c }) => { await seePage(c, 1, 'Chapter 40') })

export const ContinuousTapMovesAScreen: Story = chapter(3040, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  const s = await tallSurface(c, el); const start = s.scrollTop
  await tapSurface(el, u, 0.9)
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(start + s.clientHeight * 0.8))
  await expect(el.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'false')
  await u.keyboard('{Shift>} {/Shift}')
  await waitFor(() => expect(Math.abs(s.scrollTop - start)).toBeLessThan(4))
})

export const ContinuousAutoScroll: Story = chapter(3040, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  const s = await tallSurface(c, el)
  await tapSurface(el, u); await clickBtn(c, u, 'Auto-scroll')
  const start = s.scrollTop
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(start + 20))
})

export const WebtoonChapterOpensContinuous: Story = chapter(
  7701,
  async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await pageImg(c, 6); await expect(el.querySelector('.reader-continuous')).not.toBeNull()
    await seeText(await openChromeBtn(c, el, u, 'Reader settings'), "Continuous, because this chapter's pages are very tall.")
  },
  [withManifest(1132, { chapterId: 7701, prefsSource: 'Global' }, { autoWebtoon: true }), redirectPages('strip', 7701)],
)

export const ProfileLayoutBeatsWebtoonDetection: Story = chapter(
  7702,
  async ({ canvas: c, canvasElement: el }) => { await pageImg(c, 6); await expect(el.querySelector('.reader-continuous')).toBeNull() },
  [withManifest(1132, { chapterId: 7702 }), redirectPages('strip', 7702)],
)

export const SplitSpreadRightToLeft: Story = splitStory(7703, async ({ canvas: c, userEvent: u }) => {
  await expectLeft(c, 6, '-100%')
  await u.keyboard('{ArrowLeft}'); await expectLeft(c, 6, '0%'); await hasText(c, 'Page 6 of 18')
  await u.keyboard('{ArrowLeft}'); await expectLeft(c, 7, '-100%')
  await u.keyboard('{ArrowRight}'); await expectLeft(c, 6, '0%')
})

const seriesPrefsSaves: ReaderManifest['prefs'][] = []
export const HandPickedLayoutStaysWithTheSeries: Story = chapter(
  7704,
  async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await pageImg(c, 6)
    await waitFor(() => expect(el.querySelector('.reader-continuous')).not.toBeNull())
    await u.keyboard('1')
    await waitFor(() => expect(seriesPrefsSaves.at(-1)).toMatchObject({ mode: 'paged', autoWebtoon: false }))
    await waitFor(() => expect(el.querySelector('.reader-continuous')).toBeNull())
  },
  [
    withManifest(1132, { chapterId: 7704, prefsSource: 'Global' }, { autoWebtoon: true }),
    redirectPages('strip', 7704),
    http.put(api('/reader/series/:id/prefs'), async ({ request }) => {
      const { prefs } = (await request.json()) as { prefs: ReaderManifest['prefs'] }
      seriesPrefsSaves.push(prefs)
      return HttpResponse.json({ prefs, source: 'Series', profileId: null, pinnedProfileId: null, autoProfileId: 1 })
    }),
  ],
  { beforeEach: () => { seriesPrefsSaves.length = 0 } },
)

const offsetWrites: { pageIndex: number; pageOffset?: number }[] = []
export const ScrollingWithinATallPageWaitsToSave: Story = chapter(
  7790,
  async ({ canvas: c, canvasElement: el }) => {
    const img = await pageImg(c, 1, 'Chapter 40')
    await waitFor(() => expect(img).toHaveAttribute('data-loaded', 'true'))
    const s = el.querySelector<HTMLElement>('.reader-surface')!
    await waitFor(() => expect(img.getBoundingClientRect().height).toBeGreaterThan(s.clientHeight * 1.3))
    s.scrollTop = 150; await wait(250); s.scrollTop = 300; await wait(250)
    await expect(offsetWrites).toHaveLength(0)
    s.scrollTop += img.getBoundingClientRect().height
    await waitFor(() => expect(offsetWrites.some((w) => w.pageIndex === 1)).toBe(true), { timeout: 3000 })
  },
  [withManifest(3040, { chapterId: 7790 }, { fit: 'width', maxWidth: 900, pageGap: 0, adaptiveScroll: false }), watchProgress(offsetWrites)],
  { beforeEach: fastDebounce(offsetWrites) },
)

const progressWrites: { pageIndex: number; completed?: boolean }[] = []
export const SplitLastPageCompletesOnItsSecondHalf: Story = splitStory(
  7705,
  async ({ canvas: c, userEvent: u }) => {
    await pageImg(c, 16)
    for (let i = 0; i < 4; i++) await u.keyboard('{ArrowLeft}')
    await expectLeft(c, 18, '-100%')
    await waitFor(() => expect(progressWrites.some((w) => w.pageIndex === 16)).toBe(true))
    await expect(progressWrites.every((w) => w.pageIndex < 17 && !w.completed)).toBe(true)
    await u.keyboard('{ArrowLeft}'); await expectLeft(c, 18, '0%')
    await waitFor(() => expect(progressWrites.some((w) => w.pageIndex === 17)).toBe(true))
  },
  { resumePage: 15 }, [watchProgress(progressWrites)], { beforeEach: fastDebounce(progressWrites) },
)

export const PageFromTheStripStartsOnTheFirstHalf: Story = splitStory(7706, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 6); await u.keyboard('{ArrowLeft}'); await expectLeft(c, 6, '0%')
  await u.keyboard('31'); await expectLeft(c, 6, '-100%')
})

export const DoublePage: Story = chapter(1201, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 1, 'Chapter 1: The first letter'); await u.keyboard('{ArrowLeft}')
  await seePage(c, 2, 'Chapter 1: The first letter'); await seePage(c, 3, 'Chapter 1: The first letter')
})

export const EndOfChapter: Story = endStory(6019, 14, 'Chapter 19', async (c) => {
  await seeRole(c, 'heading', 'Chapter 19')
  await expect(await c.findByText("Chapters 20 to 21 aren't downloaded, so this skips them.", { exact: false })).toBeInTheDocument()
  await seeRole(c, 'button', /Read Chapter 22/)
})

export const DoublePressStopsAtTheEnd: Story = chapter(6019, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 14, 'Chapter 19'); await u.keyboard('{ArrowLeft}{ArrowLeft}'); await wait(500)
  await seeRole(c, 'heading', 'Chapter 19'); await seeRole(c, 'button', /Read Chapter 22/)
})

export const StayHereAfterTheEnd: Story = endStory(6019, 14, 'Chapter 19', async (c, _el, u) => {
  await clickBtn(c, u, 'Stay here'); await seePage(c, 14, 'Chapter 19')
})

export const EndOfFinishedSeries: Story = endStory(2096, 24, 'Chapter 96: The ninth bowl', async (c, el) => {
  await seeText(c, "You're caught up"); await seeRole(within(el.querySelector<HTMLElement>('.reader-end')!), 'link', 'Back to series')
})

export const EndWithMoreChaptersWanted: Story = endStory(1142, 12, 'Chapter 142', async (c) => {
  await seeText(c, '8 more chapters are wanted. They show up here once they download.')
})

export const OneShot: Story = chapter(9001, async ({ canvas: c }) => { await seePage(c, 1, 'Special: Midnight edition') })
export const NightReading: Story = chapter(1132, undefined, [withManifest(1132, {}, { dim: 35, filter: 'sepia', background: '#000000', showPageNumber: true })])

export const NotesBesideOnAWhiteGround: Story = chapter(1132, async ({ canvasElement: el }) => {
  const head = await waitFor(() => { const f = el.querySelector<HTMLElement>('.notes-margin-head'); if (!f) throw new Error('No notes margin yet'); return f })
  await expect(getComputedStyle(head).textTransform).toBe('none')
  await expect(Math.max(...getComputedStyle(head).color.match(/[\d.]+/g)!.map(Number))).toBeLessThan(80)
}, [withManifest(1132, { resumePage: 1 }, { background: '#ffffff' })])

export const LeftToRightWithPageBadge: Story = chapter(1132, async ({ canvas: c, canvasElement: el }) => {
  await pageImg(c, 1)
  await waitFor(() => expect(el.querySelector('.reader-page-badge')).toHaveTextContent('1 / 18'))
}, [withManifest(1132, { previousChapterId: null, resumePage: 0 }, { direction: 'ltr', fit: 'width' })])

export const Mobile: Story = { ...phoneViewport, parameters: { ...phoneViewport.parameters, ...open(1132) }, play: async ({ canvas: c }) => { await seePage(c, 6) } }
export const MobileWebtoon: Story = { ...phoneViewport, parameters: { ...phoneViewport.parameters, ...open(3040) } }
export const Loading: Story = chapter(1132, undefined, [getHang('/reader/chapter/:id')])
export const NoReadableFile: Story = chapter(9999, async ({ canvas: c }) => { await seeText(c, 'This chapter has no readable file'); await seeRole(c, 'link', 'Back to library') })
export const LoadFailed: Story = failStory(500, 'The archive could not be opened', undefined, async (c) => { await seeText(c, 'Could not load this chapter') })
export const NotAvailableOffline: Story = failStory(503, 'Not available offline', 'offline.unavailable', async (c) => {
  await expect(await c.findByRole('heading', { level: 1, name: 'Not available offline' })).toBeVisible()
  await expect(c.getByRole('link', { name: 'Back to library' })).toBeVisible()
})
export const PageFailsToLoad: Story = chapter(4404, async ({ canvas: c }) => { await seeText(c, 'This page failed to load.'); await seeRole(c, 'button', 'Try again') }, [emptyApi('get', '/reader/chapter/4404/page/:n', 500)])

export const BookmarkKeysStepBetweenBookmarks: Story = chapter(1132, async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 6)
  await u.keyboard('.'); await hasText(c, 'Page 10 of 18')
  await u.keyboard('.'); await expect(c.getByText('Page 10 of 18')).toBeInTheDocument()
  await u.keyboard(','); await hasText(c, 'Page 4 of 18')
})
