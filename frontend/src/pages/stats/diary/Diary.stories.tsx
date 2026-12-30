import type { Meta, StoryObj } from '@storybook/react-vite'
import { http, HttpResponse } from 'msw'
import { expect, waitFor, within } from 'storybook/test'
import { api, failWith } from '../../../../.storybook/mocks/api'
import { heatmapDays, readingDayFor } from '../../../../.storybook/mocks/insights'
import { formatLongBucket } from '../../../format'
import { Diary } from './Diary'
import { readingDays } from './days'

const read = readingDays(heatmapDays)
const newest = read.at(-1)!.date
const second = read.at(-2)!.date

const meta = {
  component: Diary,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { days: heatmapDays },
} satisfies Meta<typeof Diary>

export default meta
type Story = StoryObj<typeof meta>

/** The newest day is open. A row opens its own, and the arrow keys go on from there. */
export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    const panel = await canvas.findByRole('region', { name: 'Reading day' })
    await expect(await within(panel).findByRole('heading', { name: formatLongBucket(newest) })).toBeVisible()
    const rows = within(canvas.getByRole('group', { name: 'Last reading days' })).getAllByRole('button')
    await expect(rows).toHaveLength(6)
    await userEvent.click(rows[1])
    await expect(await within(panel).findByRole('heading', { name: formatLongBucket(second) })).toBeVisible()
    await expect(rows[1]).toHaveAttribute('aria-pressed', 'true')
    panel.focus()
    await userEvent.keyboard('{ArrowRight}')
    await expect(await within(panel).findByRole('heading', { name: formatLongBucket(newest) })).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(rows[1]).toHaveFocus())
  },
}

/** Notes stand under the covers. A removed series keeps its name and links nowhere. */
export const WithNotes: Story = {
  parameters: {
    msw: [
      http.get(api('/stats/day/:date'), ({ params }) => {
        const day = readingDayFor(String(params.date))
        return HttpResponse.json({
          ...day,
          series: [...day.series, { seriesId: null, title: 'Gone from the library', coverUrl: null, chapters: 0, seconds: 540 }],
          notes: [
            {
              id: 1,
              seriesId: 3,
              seriesTitle: 'Oshi no Ko',
              chapterId: 34,
              chapterNumber: 34,
              volume: null,
              chapterTitle: null,
              page: null,
              text: 'The stage arc is where this turns into something else.',
              created: `${day.date}T20:00:00Z`,
            },
          ],
        })
      }),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The stage arc is where this turns into something else.')).toBeVisible()
    await expect(canvas.queryByRole('link', { name: /Gone from the library/ })).toBeNull()
  },
}

export const NothingYet: Story = {
  args: { days: [] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Nothing read in the last \d+ days\./)).toBeVisible()
    await expect(canvas.queryByRole('region', { name: 'Reading day' })).toBeNull()
  },
}

export const DayFailed: Story = {
  parameters: { msw: [http.get(api('/stats/day/:date'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load this day")).toBeVisible()
  },
}
