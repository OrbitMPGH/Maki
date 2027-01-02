import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { chapters, makeManifest, webtoonPrefs } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderManifest } from '../../api/reader'
import ReaderPage from './ReaderPage'

const PAGES = 8
const above: ReaderManifest = {
  ...chapters[3040],
  label: 'Ch.40',
  nextChapterLabel: 'Ch.41',
  pageCount: PAGES,
  resumePage: PAGES - 3,
  prefs: { ...webtoonPrefs, chapterBanner: false, hideCredits: false },
}
const below = makeManifest({
  chapterId: 3041,
  seriesId: 3,
  label: 'Ch.41',
  title: 'A lamp at the ferry landing',
  number: 41,
  pageCount: 18,
  previousChapterId: 3040,
  nextChapterId: 3042,
  nextChapterLabel: 'Ch.42',
  nextChapterNumber: 42,
  prefs: above.prefs,
})

/** The two chapters by id. `next` answers for the second one. */
const reading = (first: ReaderManifest, next: () => Response | Promise<Response> = () => HttpResponse.json(below)) => [
  http.get(api('/reader/chapter/:id'), ({ params }) => (Number(params.id) === first.chapterId ? HttpResponse.json(first) : next())),
]

const meta = {
  title: 'Pages/Reader/ReaderPage/Joined',
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { path: '/read/:chapterId', initialEntries: ['/read/3040'] },
    msw: reading(above),
  },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>

/** Scrolls to the strip's end until `found` is there, then to that. */
async function scrollTo(canvasElement: HTMLElement, found: string): Promise<HTMLElement> {
  const surface = await waitFor(() => {
    const element = canvasElement.querySelector<HTMLElement>('.reader-surface')
    expect(element).not.toBeNull()
    return element!
  })
  return waitFor(() => {
    surface.dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
    const target = canvasElement.querySelector<HTMLElement>(found)
    if (target) target.scrollIntoView({ block: 'center' })
    else surface.scrollTop = surface.scrollHeight
    expect(target).not.toBeNull()
    const box = target!.getBoundingClientRect()
    expect(box.bottom).toBeGreaterThan(0)
    expect(box.top).toBeLessThan(surface.clientHeight)
    return target!
  }, { timeout: 4000 })
}

/** The next chapter stands below the last page, under its own name. */
export const NextChapterBelow: Story = {
  play: async ({ canvasElement }) => {
    const divider = await scrollTo(canvasElement, '.reader-divider[data-state="next"]')
    await expect(within(divider).getByRole('heading', { name: 'Ch. 41' })).toBeVisible()
    await expect(within(divider).getByText('A lamp at the ferry landing')).toBeVisible()
    await expect(divider).toHaveTextContent(/^Ch\. 40 read.*18 pages$/)
    await expect(canvasElement.querySelector('.reader-next-chapter-hint')).toBeNull()
  },
}

/** The page in the middle of the screen decides: the counter follows into the next chapter, in the same strip. */
export const ScrolledIntoTheNext: Story = {
  play: async ({ canvas, canvasElement }) => {
    const surface = canvasElement.querySelector('.reader-surface')
    await scrollTo(canvasElement, '.reader-strip-part[data-chapter="3041"] img[data-page="1"]')
    await expect(await canvas.findByText('Page 2 of 18')).toBeInTheDocument()
    if (surface) await expect(canvasElement.querySelector('.reader-surface')).toBe(surface)
  },
}

/** With Skip recaps on, the break says the recap is left out, and Show puts it back below. */
export const RecapSkipped: Story = {
  parameters: {
    msw: [
      ...reading({ ...above, prefs: { ...above.prefs, autoSkipRecap: true } }),
      http.get(api('/reader/chapter/:id/recap'), () => HttpResponse.json({ page: 2, offset: 0.3 })),
    ],
  },
  play: async ({ canvasElement }) => {
    const divider = await scrollTo(canvasElement, '.reader-divider[data-state="next"]')
    await expect(divider).toHaveTextContent(/16 pages.*Recap skipped/)
    await userEvent.click(within(divider).getByRole('button', { name: 'Show' }))
    await waitFor(() => expect(divider).toHaveTextContent(/18 pages$/))
    await expect(canvasElement.querySelector('.reader-strip-part[data-chapter="3041"] img[data-chapter-page="0"]')).not.toBeNull()
  },
}

/** Gone by before it could be read, the heading leaves its news to the card. */
export const ScrolledPastTheHeading: Story = {
  parameters: { msw: reading({ ...above, prefs: { ...above.prefs, chapterBanner: true } }) },
  play: async ({ canvasElement }) => {
    await scrollTo(canvasElement, '.reader-strip-part[data-chapter="3041"] img[data-page="3"]')
    await waitFor(() => expect(canvasElement.querySelector('.reader-chapter-banner')).toHaveTextContent('Ch. 41'))
  },
}

/** A light page gives the heading a light ground to stand on. */
export const OnALightGround: Story = {
  parameters: { msw: reading({ ...above, prefs: { ...above.prefs, background: '#ffffff' } }) },
  play: async ({ canvasElement }) => {
    await scrollTo(canvasElement, '.reader-divider[data-state="next"]')
    await expect(canvasElement.querySelector('.reader-root')).toHaveAttribute('data-ground', 'light')
  },
}

/** Its page list is late: the strip ends at the heading until it comes. */
export const LateNextChapter: Story = {
  parameters: {
    msw: reading(above, async () => {
      await delay('infinite')
      return HttpResponse.json(below)
    }),
  },
  play: async ({ canvasElement }) => {
    const divider = await scrollTo(canvasElement, '.reader-divider[data-state="loading"]')
    await expect(within(divider).getByRole('heading', { name: 'Ch. 41' })).toBeVisible()
    await expect(within(divider).getByRole('status')).toHaveTextContent('Loading…')
  },
}

/** Its file is gone. The chapter above stays as it was. */
export const UnreadableNextChapter: Story = {
  parameters: {
    msw: reading(above, () =>
      HttpResponse.json(
        { seriesId: 3, seriesTitle: 'Series', seriesCoverUrl: null, label: 'Ch.41', hasFile: true, nextChapterId: null, nextChapterLabel: null },
        { status: 404 },
      ),
    ),
  },
  play: async ({ canvas, canvasElement }) => {
    const divider = await scrollTo(canvasElement, '.reader-divider[data-state="failed"]')
    await expect(within(divider).getByRole('heading', { name: "Ch. 41 can't be opened" })).toBeVisible()
    await expect(within(divider).getByRole('link', { name: 'Back to series' })).toHaveAttribute('href', '/series/3')
    await expect(await canvas.findByText(`Page ${PAGES} of ${PAGES}`)).toBeInTheDocument()
  },
}

/** Goes on with the keyboard at the end of a strip that nothing follows, until the end screen is up. */
async function goPastTheEnd(canvasElement: HTMLElement) {
  await waitFor(() => {
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')
    if (surface) {
      surface.scrollTop = surface.scrollHeight
      window.dispatchEvent(new KeyboardEvent('keydown', { key: ' ', code: 'Space', bubbles: true, cancelable: true }))
    }
    expect(canvasElement.querySelector('.reader-end')).not.toBeNull()
  }, { timeout: 6000, interval: 100 })
  await expect(canvasElement.querySelector('.reader-divider')).toBeNull()
}

/** Chapters are missing in between, so the strip stops and the end screen says so. */
export const SkippedNumberStops: Story = {
  parameters: { msw: reading({ ...above, nextChapterId: 3044, nextChapterLabel: 'Ch.44', nextChapterNumber: 44 }) },
  play: async ({ canvasElement }) => goPastTheEnd(canvasElement),
}

/** Nothing follows the last chapter on disk. */
export const LastChapter: Story = {
  parameters: { msw: reading({ ...above, nextChapterId: null, nextChapterLabel: null, nextChapterNumber: null }) },
  play: async ({ canvasElement }) => goPastTheEnd(canvasElement),
}
