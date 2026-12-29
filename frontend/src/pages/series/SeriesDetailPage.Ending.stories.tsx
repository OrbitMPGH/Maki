import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { finishedSeriesDto, seriesMsw } from '../../../.storybook/mocks/series'
import { onPhone } from '../../../.storybook/phone'
import SeriesDetailPage from './SeriesDetailPage'

const again = {
  state: 'again' as const,
  last: null,
  seconds: null,
  sittings: null,
  first: { startedAt: '2026-10-17T18:00:00Z', finishedAt: '2026-11-06T21:00:00Z' },
  reread: { startedAt: '2026-12-01T18:00:00Z', read: 3, total: 62 },
}
let stopped = false

const answers = (dto: () => object) => ({
  router: { path: '/series/:id', initialEntries: ['/series/2'] },
  msw: seriesMsw(http.get(api('/series/:id'), () => HttpResponse.json(dto()))),
})

const meta = {
  component: SeriesDetailPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...answers(() => finishedSeriesDto()) },
} satisfies Meta<typeof SeriesDetailPage>

export default meta
type Story = StoryObj<typeof meta>

/** The panel says how it was read, the page offers it again, and what comes after it replaces the archive hint. */
export const Finished: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'Finished' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Read again' })).toBeVisible()
    await expect(canvas.queryByText('On disk', { selector: '.hero-bar-label' })).toBeNull()
    await expect(await canvas.findByRole('heading', { name: 'After this' })).toBeVisible()
    await expect(canvas.queryByText("You've finished this. Archive it?")).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: 'More actions' }))
    await expect(await within(canvasElement.ownerDocument.body).findByRole('menuitem', { name: 'Search releases' })).toBeVisible()
  },
}

/** The rating question comes first, and what to read next waits for it. */
export const FinishedUnrated: Story = {
  parameters: answers(() => ({ ...finishedSeriesDto(), rating: null, rateHintEligible: true })),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("You've finished this. How was it?")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Rate it' })).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'After this' })).toBeNull()
  },
}

/** Read elsewhere: finished all the same, without a time or dates to show. */
export const FinishedElsewhere: Story = {
  parameters: answers(() => finishedSeriesDto(2, { last: null, seconds: null, sittings: null })),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Finished' })).toBeVisible()
    await expect(canvas.queryByText('start to end')).toBeNull()
  },
}

export const ReadingAgain: Story = {
  beforeEach: () => {
    stopped = false
  },
  parameters: {
    router: { path: '/series/:id', initialEntries: ['/series/2'] },
    msw: seriesMsw(
      http.get(api('/series/:id'), () =>
        HttpResponse.json({ ...finishedSeriesDto(2, stopped ? {} : again), rateHintEligible: false, archiveHintEligible: true }),
      ),
      http.get(api('/series/:id/after'), () => new HttpResponse(null, { status: 204 })),
      http.delete(api('/series/:id/reread'), () => {
        stopped = true
        return HttpResponse.json({ startedAt: again.reread.startedAt })
      }),
      http.post(api('/series/:id/reread'), () => {
        stopped = false
        return HttpResponse.json({ startedAt: again.reread.startedAt, chapterId: 2010 })
      }),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await expect(await canvas.findByRole('heading', { name: 'Reading again' })).toBeVisible()
    await expect(canvas.getByText(/^First read /)).toBeVisible()
    await expect(canvasElement.querySelector('.series-hint')).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: 'More actions' }))
    await userEvent.click(await body.findByRole('menuitem', { name: 'Stop reading again' }))
    await expect(await canvas.findByRole('heading', { name: 'Finished' })).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Undo' }))
    await expect(await canvas.findByRole('heading', { name: 'Reading again' })).toBeVisible()
  },
}

export const FinishedOnAPhone: Story = {
  globals: onPhone().globals,
  parameters: { ...onPhone().parameters },
  play: async ({ canvas }) => {
    const button = await canvas.findByRole('button', { name: 'Read again' })
    await waitFor(() => expect(button.getBoundingClientRect().width).toBeGreaterThan(340))
  },
}

/** The hero's shorter shape and the phone's own order of the parts under the tabs. */
export const OnAPhone: Story = {
  globals: onPhone().globals,
  parameters: {
    ...onPhone().parameters,
    msw: seriesMsw(),
    router: { path: '/series/:id', initialEntries: ['/series/1'] },
  },
  play: async ({ canvas, canvasElement }) => {
    const top = async (name: string) => (await canvas.findByRole('heading', { name })).getBoundingClientRect().top
    await expect(await canvas.findByRole('heading', { name: 'Tags' })).toBeVisible()
    await expect(await top('Synopsis')).toBeLessThan(await top('Tags'))
    await expect(await top('Tags')).toBeLessThan(await top('Sources'))
    await expect(await top('Sources')).toBeLessThan(await top('Metadata'))
    const right = canvasElement.querySelector('.series-body')!.getBoundingClientRect().right
    for (const part of canvasElement.querySelectorAll('.series-body [data-part], .series-body .panel')) {
      await expect(part.getBoundingClientRect().right).toBeLessThanOrEqual(right)
    }
  },
}
