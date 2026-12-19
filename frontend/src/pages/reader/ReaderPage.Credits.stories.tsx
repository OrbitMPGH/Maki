import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { delay, http, HttpResponse, type HttpHandler } from 'msw'
import { api, getJson } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import { bodyOf, clickBtn, noRole, noText, route, seeRole, seeText, type Scope } from '../../../.storybook/storyHelpers'
import type { ReaderCredits, ReaderManifest } from '../../api/reader'
import ReaderPage, { setCreditsWaitMsForTest } from './ReaderPage'
import { clampToCut, cutHeight, tailCut } from './creditWindow'
import { setProgressDebounceForTest } from './useReaderProgress'

const open = (id: number) => route('/read/:chapterId', [`/read/${id}`])

const meta = {
  title: 'Pages/Reader/ReaderPage/Credits',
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
const hasText = async (c: Scope, text: string) => expect(await c.findByText(text)).toBeInTheDocument()
const cutOf = (el: Element) => el.closest<HTMLElement>('.reader-strip-page')

const withManifest = (id: number, over: Partial<ReaderManifest> = {}, prefs?: Partial<ReaderManifest['prefs']>) =>
  getJson('/reader/chapter/:id', { ...chapters[id], ...over, ...(prefs ? { prefs: { ...chapters[id].prefs, ...prefs } } : {}) })
const hiding = (id: number, over: Partial<ReaderManifest> = {}) => withManifest(id, { resumePage: 0, ...over }, { hideCredits: true })

const creditsAt = (found: Partial<Omit<ReaderCredits, 'pageVersion'>>, ms = 0) =>
  http.get(api('/reader/chapter/:id/credits'), async () => {
    if (ms) await delay(ms)
    return HttpResponse.json({ headPages: 0, headOffset: 0, tailPages: 0, tailOffset: 0, ...found, pageVersion: 'v1' } satisfies ReaderCredits)
  })

const HEAD1_TAIL2 = { headPages: 1, tailPages: 2 }
const TAIL_CUT = { tailPages: 1, tailOffset: 0.3 }
const creditPages = [creditsAt(HEAD1_TAIL2), hiding(1132)]
const recapEndsAt = getJson('/reader/chapter/:id/recap', { page: 4, offset: 0.5 })

const withFastTimers = () => {
  setCreditsWaitMsForTest(100); setProgressDebounceForTest(100, 5000)
  return () => { setCreditsWaitMsForTest(null); setProgressDebounceForTest(null, null) }
}

const creditStory = (id: number, msw: HttpHandler[], play: Story['play'], beforeEach?: Story['beforeEach']): Story => ({
  parameters: { ...open(id), msw }, ...(beforeEach ? { beforeEach } : {}), play,
})

const expectAligned = (target: HTMLElement, surface: HTMLElement, ratio: number) =>
  waitFor(() => expect(Math.abs(target.getBoundingClientRect().top + target.offsetHeight * ratio - surface.getBoundingClientRect().top)).toBeLessThan(4))

async function showHiddenInChapters(c: Scope, el: HTMLElement, u: User, msg: string) {
  const s = el.querySelector<HTMLElement>('.reader-surface')
  if (!s) throw new Error('The reader surface did not render')
  const b = s.getBoundingClientRect()
  await u.pointer({ keys: '[MouseLeft]', target: s, coords: { clientX: b.left + b.width / 2, clientY: b.top + b.height / 2 } })
  await clickBtn(c, u, 'Reader settings')
  const body = bodyOf(el)
  await clickBtn(body, u, /^Chapters/)
  const line = await body.findByText(msg)
  await waitFor(() => expect(line).toBeVisible())
  await clickBtn(body, u, 'Show')
  return body
}

const creditWrites: { chapterId: number; pageIndex: number; completed?: boolean }[] = []
const recordCreditWrites = http.put(api('/reader/chapter/:id/progress'), async ({ params, request }) => {
  creditWrites.push({ chapterId: Number(params.id), ...((await request.json()) as { pageIndex: number; completed?: boolean }) })
  return new HttpResponse(null, { status: 204 })
})

export const ContinuousSkipRecap: Story = creditStory(3040, [recapEndsAt], async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await pageImg(c, 1, 'Chapter 40')
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  await waitFor(() => expect(s.scrollHeight).toBeGreaterThan(s.clientHeight * 2))
  await clickBtn(c, u, 'Skip recap')
  await expectAligned(el.querySelector<HTMLElement>('[data-page="4"]')!, s, 0.5)
  await waitFor(() => noRole(c, 'button', 'Skip recap'))
})

export const ContinuousRecapSkippedAutomatically: Story = creditStory(3040, [recapEndsAt, withManifest(3040, {}, { autoSkipRecap: true })], async ({ canvas: c, canvasElement: el }) => {
  await seeText(c, 'Recap skipped')
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(s.clientHeight))
  await noRole(c, 'button', 'Skip recap')
})

export const CreditPagesHidden: Story = creditStory(1132, creditPages, async ({ canvas: c, userEvent: u }) => {
  await seePage(c, 2); await hasText(c, 'Page 1 of 15')
  await u.keyboard('{End}'); await seePage(c, 16); await hasText(c, 'Page 15 of 15')
})

export const LastShownPageCompletesTheChapter: Story = creditStory(1132, [...creditPages, recordCreditWrites], async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 2); await u.keyboard('{End}'); await seePage(c, 16)
  await waitFor(() => expect(creditWrites.some((w) => w.chapterId === 1132 && w.pageIndex === 17)).toBe(true))
}, () => { creditWrites.length = 0; return withFastTimers() })

export const OpeningPastHiddenPagesWritesNothing: Story = creditStory(7710, [creditsAt(HEAD1_TAIL2), hiding(1132, { chapterId: 7710 }), recordCreditWrites], async ({ canvas: c }) => {
  await seePage(c, 2); await wait(300)
  await expect(creditWrites.filter((w) => w.chapterId === 7710)).toHaveLength(0)
}, withFastTimers)

export const LateCreditAnswerSkipsTheStart: Story = creditStory(7711, [creditsAt(HEAD1_TAIL2, 300), hiding(1132, { chapterId: 7711 }), recordCreditWrites], async ({ canvas: c }) => {
  await seePage(c, 1); await hasText(c, 'Page 1 of 18'); await hasText(c, 'Page 1 of 15'); await seePage(c, 2)
  await wait(300)
  await expect(creditWrites.filter((w) => w.chapterId === 7711)).toHaveLength(0)
}, withFastTimers)

let creditSearches = 0
const countCreditSearches = http.get(api('/reader/chapter/:id/credits'), async ({ params }) => {
  if (Number(params.id) === 1132) creditSearches++
  await delay(10_000)
  return HttpResponse.json({ headPages: 0, headOffset: 0, tailPages: 0, tailOffset: 0, pageVersion: 'v1' } satisfies ReaderCredits)
})

export const StoredCreditsOpenTrimmed: Story = creditStory(1132, [countCreditSearches, hiding(1132, { credits: { headPages: 1, headOffset: 0, tailPages: 2, tailOffset: 0 } })], async ({ canvas: c }) => {
  await seePage(c, 2); await hasText(c, 'Page 1 of 15')
  await noRole(c, 'img', 'Chapter 132 - page 1'); await expect(creditSearches).toBe(0)
}, () => { creditSearches = 0 })

export const LateCreditAnswerAfterMovingOnTrimsOnlyTheEnd: Story = creditStory(1132, [creditsAt(HEAD1_TAIL2, 300), hiding(1132)], async ({ canvas: c, userEvent: u }) => {
  await pageImg(c, 1); await hasText(c, 'Page 1 of 18')
  await u.keyboard('{ArrowLeft}'); await hasText(c, 'Page 2 of 18'); await hasText(c, 'Page 2 of 16')
  await expect(c.getByRole('img', { name: 'Chapter 132 - page 2' })).toBeVisible()
}, withFastTimers)

export const HiddenCreditPagesShownAgain: Story = creditStory(1132, creditPages, async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await pageImg(c, 2)
  const body = await showHiddenInChapters(c, el, u, '3 pages hidden in this chapter')
  await seePage(c, 1); await hasText(c, 'Page 1 of 18'); await noText(body, '3 pages hidden in this chapter')
})

export const ContinuousOpensBelowCreditPages: Story = creditStory(3040, [creditsAt({ headPages: 2, headOffset: 0.4 }), hiding(3040)], async ({ canvas: c, canvasElement: el }) => {
  await pageImg(c, 3, 'Chapter 40'); await noRole(c, 'img', 'Chapter 40 - page 1')
  await expectAligned(el.querySelector<HTMLElement>('[data-page="0"]')!, el.querySelector<HTMLElement>('.reader-surface')!, 0.4)
})

export const ContinuousEndsAtTheTailCut: Story = creditStory(3040, [creditsAt(TAIL_CUT), hiding(3040)], async ({ canvas: c, canvasElement: el }) => {
  const credits = { headPages: 0, headOffset: 0, ...TAIL_CUT, pageVersion: 'v1' }
  await expect(tailCut(30, credits, { first: 0, last: 28 }, true)).toBe(0.3)
  await expect(tailCut(30, credits, { first: 0, last: 28 }, false)).toBe(0)
  await expect(tailCut(30, credits, { first: 0, last: 29 }, true)).toBe(0)
  await expect(clampToCut(0.9, 0.3)).toBeCloseTo(0.7)
  await expect(clampToCut(0.9, 0)).toBe(0.9)
  await expect(cutHeight(1000, 0.3)).toBe(700)

  await pageImg(c, 1, 'Chapter 40')
  const img = await pageImg(c, 29, 'Chapter 40')
  await noRole(c, 'img', 'Chapter 40 - page 30')
  const box = cutOf(img)!
  await waitFor(() => expect(box).toHaveAttribute('data-cut'))
  await waitFor(() => expect(Math.abs(box.offsetHeight - img.getBoundingClientRect().height * 0.7)).toBeLessThan(2))
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  s.scrollTo({ top: s.scrollHeight })
  await waitFor(() => expect(Math.abs(img.getBoundingClientRect().top + img.getBoundingClientRect().height * 0.7 - s.getBoundingClientRect().bottom)).toBeLessThan(4))
})

export const LateAnswerStillCutsTheEnd: Story = creditStory(3040, [creditsAt(TAIL_CUT, 300), hiding(3040)], async ({ canvas: c }) => {
  await pageImg(c, 30, 'Chapter 40')
  await waitFor(() => noRole(c, 'img', 'Chapter 40 - page 30'), { timeout: 5000 })
  const img = await pageImg(c, 29, 'Chapter 40')
  await waitFor(() => expect(cutOf(img)).toHaveAttribute('data-cut'))
}, withFastTimers)

export const LateTailTrimKeepsTheImage: Story = creditStory(3040, [creditsAt(TAIL_CUT, 300), hiding(3040)], async ({ canvas: c }) => {
  await pageImg(c, 30, 'Chapter 40')
  const before = await pageImg(c, 29, 'Chapter 40')
  await waitFor(() => noRole(c, 'img', 'Chapter 40 - page 30'), { timeout: 5000 })
  await waitFor(() => expect(cutOf(before)).toHaveAttribute('data-cut'))
  await expect(before.isConnected).toBe(true)
  await expect(c.getByRole('img', { name: 'Chapter 40 - page 29' })).toBe(before)
}, withFastTimers)

export const ACutAloneCanBeShownAgain: Story = creditStory(3040, [creditsAt({ tailOffset: 0.3 }), hiding(3040)], async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  const img = await pageImg(c, 30, 'Chapter 40')
  await waitFor(() => expect(cutOf(img)).toHaveAttribute('data-cut'))
  const body = await showHiddenInChapters(c, el, u, 'End of the last page hidden in this chapter')
  await waitFor(() => expect(cutOf(img)).not.toHaveAttribute('data-cut'))
  await expect(c.getByRole('img', { name: 'Chapter 40 - page 30' })).toBe(img)
  await noText(body, 'End of the last page hidden in this chapter')
})

export const LateAnswerSparesACutOnScreen: Story = creditStory(3040, [creditsAt({ tailOffset: 0.3 }, 400), hiding(3040, { resumePage: 29 })], async ({ canvas: c, canvasElement: el }) => {
  const img = await pageImg(c, 30, 'Chapter 40')
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(s.clientHeight))
  s.dispatchEvent(new WheelEvent('wheel', { deltaY: 10 }))
  s.scrollTo({ top: s.scrollHeight })
  await waitFor(() => expect(s.scrollHeight - s.scrollTop - s.clientHeight).toBeLessThan(2))
  await wait(450)
  await expect(cutOf(img)).not.toHaveAttribute('data-cut')
}, withFastTimers)

export const PagedShowsTheCutPageWhole: Story = creditStory(1132, [creditsAt({ ...HEAD1_TAIL2, tailOffset: 0.4 }), hiding(1132)], async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await pageImg(c, 2); await u.keyboard('{End}'); await seePage(c, 16); await hasText(c, 'Page 15 of 15')
  await expect(el.querySelector('.reader-strip-page[data-cut]')).toBeNull()
})
