import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { chaptersFor, progressFor, type ChapterShape } from '../../../.storybook/mocks/series/fixtures'
import type { ChapterDto } from '../../api/types'
import ChapterList from './ChapterList'

const SERIES = 1
const idOf = (number: number) => SERIES * 1000 + number * 10

const answers = (chapters: ChapterDto[], read: number) => [
  http.get(api('/chapter'), () => HttpResponse.json(chapters)),
  http.get(api('/reader/series/:id/progress'), () =>
    HttpResponse.json([
      ...progressFor(SERIES, chapters, read),
      { chapterId: idOf(read + 1), pageIndex: 6, pageCount: 18, completed: false, external: false, watched: false, unreadAt: null, updatedAt: '2026-10-18T12:00:00Z' },
    ]),
  ),
  http.get(api('/queue/series/:id/chapters'), () => HttpResponse.json([])),
]

const series = (shape: ChapterShape, read: number) => answers(chaptersFor(SERIES, shape), read)

/** One long series, without volumes. */
const longSeries = Array.from({ length: 1200 }, (_, index): ChapterDto => {
  const number = index + 1
  return { ...chaptersFor(SERIES, { limit: 1, trailingMissing: 0 })[0], id: idOf(number), number, numberRaw: String(number), volume: null, title: number % 3 === 0 ? `A day at sea ${number}` : null }
})

const meta = {
  component: ChapterList,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { seriesId: SERIES, chapterId: idOf(26), here: { page: 9, pageCount: 18 }, phone: false, onChoose: fn(), onClose: fn() },
  decorators: [
    (Story, { args }) => (
      <div className="reader-root">
        <div className={`reader-chapters reader-dark${args.phone ? ' reader-chapters-sheet' : ''}`} data-mantine-color-scheme="dark" style={{ width: args.phone ? '100%' : 400, background: 'var(--surface-1)' }}>
          <Story />
        </div>
      </div>
    ),
  ],
} satisfies Meta<typeof ChapterList>

export default meta
type Story = StoryObj<typeof meta>

const scrollerOf = (canvasElement: HTMLElement) => canvasElement.querySelector<HTMLElement>('.reader-chapters-scroll')!
const rowOf = (canvasElement: HTMLElement, number: number) => canvasElement.querySelector<HTMLElement>(`[data-row="${idOf(number)}"]`)
/** Waits for the row of a chapter. */
const findRow = (canvasElement: HTMLElement, number: number) =>
  waitFor(() => {
    const row = rowOf(canvasElement, number)
    if (!row) throw new Error(`Chapter ${number} is not in the list`)
    return row
  })

/** Opens with the chapter on screen in the middle, under its volume. */
export const WithVolumes: Story = {
  parameters: { msw: series({ limit: 64, trailingMissing: 0 }, 25) },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Volume 3')
    const present = await findRow(canvasElement, 26)
    await expect(present).toHaveAttribute('aria-current', 'true')
    await expect(present).toHaveTextContent('Page 9/18')
    const box = scrollerOf(canvasElement).getBoundingClientRect()
    const row = present.getBoundingClientRect()
    await expect(Math.abs(row.top + row.height / 2 - (box.top + box.height / 2))).toBeLessThan(row.height)
    // Chapter 25's title only repeats its number, 24 has one of its own.
    await expect(rowOf(canvasElement, 25)).not.toHaveTextContent('Chapter')
    await expect(rowOf(canvasElement, 24)).toHaveTextContent('The long way round')
    await userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(rowOf(canvasElement, 27)).toHaveFocus())
    await userEvent.keyboard('{Enter}')
    await expect(args.onChoose).toHaveBeenCalledWith(idOf(27), 'Ch. 27', false)
    // An earlier one says so, for the pages to move the other way.
    await userEvent.click(rowOf(canvasElement, 24)!)
    await expect(args.onChoose).toHaveBeenLastCalledWith(idOf(24), 'Ch. 24', true)
  },
}

/** The number typed comes first, then the numbers that hold it. */
export const SearchByNumber: Story = {
  parameters: { msw: answers(longSeries.slice(0, 600), 25) },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await findRow(canvasElement, 26)
    await userEvent.type(canvas.getByRole('textbox', { name: 'Number or title' }), '54')
    await waitFor(() => expect(canvasElement.querySelectorAll('[data-row]')[0]).toHaveTextContent('Ch. 54'))
    const found = [...canvasElement.querySelectorAll('.reader-chapter-number')].map((el) => el.textContent)
    await expect(found.slice(0, 4)).toEqual(['Ch. 54', 'Ch. 154', 'Ch. 254', 'Ch. 354'])
    await expect(found).toContain('Ch. 540')
    await userEvent.keyboard('{Enter}')
    await expect(args.onChoose).toHaveBeenCalledWith(idOf(54), 'Ch. 54', false)
  },
}

let queued: number[] = []

/** A missing chapter is asked for from here, and says so at once. */
export const WithMissing: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/series/:id/chapters'), () =>
        HttpResponse.json(queued.map((chapterId, index) => ({ id: index + 1, chapterId, status: 'Queued' }))),
      ),
      http.post(api('/chapter/download'), async ({ request }) => {
        queued = ((await request.json()) as { chapterIds: number[] }).chapterIds
        return HttpResponse.json({ queued: queued.length, error: null })
      }),
      ...series({ limit: 40, missing: [27, 28], unwanted: [29], fileMissing: [24], trailingMissing: 3 }, 25),
    ],
  },
  beforeEach: () => {
    queued = []
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Download Ch. 27' }))
    await waitFor(() => expect(rowOf(canvasElement, 27)).toHaveTextContent('On its way'))
    await expect(canvas.queryByRole('button', { name: 'Download Ch. 27' })).toBeNull()
    await expect(rowOf(canvasElement, 24)).toHaveTextContent('File missing')
    await expect(rowOf(canvasElement, 29)).toHaveTextContent('Not wanted')
  },
}

/** Somebody who may not download only reads that it is not there. */
export const MissingWithoutPermission: Story = {
  parameters: { auth: 'reader', msw: series({ limit: 40, missing: [27, 28] }, 25) },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(rowOf(canvasElement, 27)).toHaveTextContent('Not downloaded'))
    await expect(canvas.queryByRole('button', { name: /^Download/ })).toBeNull()
  },
}

/** Only the rows in view are in the page. */
export const TwelveHundredChapters: Story = {
  args: { chapterId: idOf(700) },
  parameters: { msw: answers(longSeries, 699) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(rowOf(canvasElement, 700)).toBeVisible())
    await expect(canvasElement.querySelectorAll('[data-row]').length).toBeLessThan(60)
    await userEvent.keyboard('{End}')
    await waitFor(() => expect(rowOf(canvasElement, 1200)).toHaveFocus())
    await expect(canvas.getAllByRole('listitem').length).toBeLessThan(60)
  },
}

export const NothingFound: Story = {
  parameters: { msw: series({ limit: 64 }, 25) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await findRow(canvasElement, 26)
    await userEvent.type(canvas.getByRole('textbox', { name: 'Number or title' }), 'zebra')
    await expect(await canvas.findByText('Nothing matches')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/chapter'), () => neverResolve()), ...series({ limit: 64 }, 25)] },
}

export const Failed: Story = {
  parameters: { msw: [http.get(api('/chapter'), () => failWith(500, 'The database is locked')), ...series({ limit: 64 }, 25)] },
  play: async ({ canvasElement }) => {
    const root = within(canvasElement)
    await expect(await root.findByText("Couldn't load the chapters", {}, { timeout: 8000 })).toBeVisible()
    await expect(root.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const OnAPhone: Story = {
  args: { phone: true },
  parameters: { viewport: { defaultViewport: 'mobile1' }, msw: series({ limit: 64, missing: [27], trailingMissing: 0 }, 25) },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement }) => {
    const present = await findRow(canvasElement, 26)
    await expect(present.getBoundingClientRect().height).toBeGreaterThanOrEqual(48)
    // Under 16 px iOS zooms the page into a field.
    await expect(parseFloat(getComputedStyle(canvas.getByRole('textbox')).fontSize)).toBeGreaterThanOrEqual(16)
  },
}
