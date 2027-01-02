import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { useState } from 'react'
import { http, HttpResponse } from 'msw'
import '@mantine/charts/styles.css'
import { api, failWith, neverResolve } from '../../../../.storybook/mocks/api'
import {
  activityFor,
  activityHandler,
  insightsHandler,
  sectionProps,
  standingFor,
  standingHandler,
} from '../../../../.storybook/mocks/insights'
import { cover } from '../../../../.storybook/mocks/api'
import { seriesById } from '../../../../.storybook/mocks/shared'
import ReadingSection from './ReadingSection'

const meta = {
  component: ReadingSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <div className="stats-layout">
        <Story />
      </div>
    ),
  ],
  args: sectionProps,
} satisfies Meta<typeof ReadingSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Day by day')).toBeVisible()
    await expect(await canvas.findByText('Most read')).toBeVisible()
    await expect(await canvas.findByText('Activity feed')).toBeVisible()
    await userEvent.click(await canvas.findByRole('radio', { name: 'Time' }))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'Time' })).toBeChecked())
    // Three sittings of 28 minutes for the 1h 17m of the nearest one.
    await expect(await canvas.findByText(/Three sittings/)).toBeVisible()
    await expect(canvas.getAllByText(/^(Under two hours|Two to three hours|Longer)$/)).toHaveLength(3)
    await expect(canvas.getByRole('radio', { name: 'By time' })).toBeChecked()
    await userEvent.click(canvas.getByRole('radio', { name: 'By chapters' }))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'By chapters' })).toBeChecked())
  },
}

/** "Show list" opens the feed on what was finished. The next window's feed starts with everything again. */
export const ShowListIsForOneWindow: Story = {
  render: function Windows(args) {
    const [range, setRange] = useState(args.range)
    return (
      <>
        <button onClick={() => setRange({ from: '2026-09-13', to: '2026-10-12' })}>Another window</button>
        <ReadingSection {...args} range={range} />
      </>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const others = () => [...canvasElement.querySelectorAll('.stats-feed-row')].filter((row) => !row.textContent?.includes('Finished'))
    await waitFor(() => expect(others()).not.toHaveLength(0))
    await userEvent.click(await canvas.findByRole('button', { name: /Show list/ }))
    await waitFor(() => expect(others()).toHaveLength(0))
    await userEvent.click(canvas.getByRole('button', { name: 'Another window' }))
    await waitFor(() => expect(others()).not.toHaveLength(0))
  },
}

/** All time has nothing before it, so the tiles show no change against a previous window. */
export const AllTime: Story = {
  args: { preset: 'all', previous: null, range: { from: '2024-01-01', to: '2026-10-19' }, windowLabel: 'all time' },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Month by month')).toBeVisible()
    await expect(canvasElement.querySelector('.figure-strip-delta')).toBeNull()
  },
}

/** Under three reading days: the series read last and a window with more in it, in place of the panels. */
export const QuietMonth: Story = {
  args: { onRange: fn(), earliestYear: 2024 },
  parameters: {
    msw: [
      http.get(api('/stats/activity'), ({ request }) => {
        const params = new URL(request.url).searchParams
        const from = params.get('from')!
        const to = params.get('to')!
        const wide = new Date(to).getTime() - new Date(from).getTime() > 100 * 86_400_000
        return HttpResponse.json(activityFor(from, to, wide ? 'rich' : 'sparse'))
      }),
      insightsHandler('sparse'),
      standingHandler('sparse'),
    ],
  },
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByText('A quiet month.')).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: seriesById(5).title })).toBeVisible()
    await expect(await canvas.findByRole('link', { name: /^Continue/ })).toBeVisible()
    await expect(canvas.queryByText('Day by day')).toBeNull()
    await expect(canvas.queryByText('Most read')).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show 12 months' }))
    await expect(args.onRange).toHaveBeenCalledWith('12m', undefined)
  },
}

/** Somebody else's quiet month: the same panel, without the way into the reader. */
export const QuietMonthOfAnother: Story = {
  args: { userId: 2 },
  parameters: { msw: [activityHandler('sparse'), insightsHandler('sparse'), standingHandler('sparse')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: seriesById(5).title })).toBeVisible()
    await expect(canvas.queryByRole('link', { name: /^Continue/ })).toBeNull()
  },
}

export const NeverRead: Story = {
  parameters: {
    msw: [
      http.get(api('/stats/activity'), ({ request }) => {
        const params = new URL(request.url).searchParams
        const off = activityFor(params.get('from')!, params.get('to')!, 'untracked')
        return HttpResponse.json({ ...off, readTrackingAvailable: true })
      }),
      insightsHandler('sparse'),
      http.get(api('/stats/standing'), () => {
        const base = standingFor('sparse')
        return HttpResponse.json({ ...base, lastRead: null, behaviour: { ...base.behaviour, chaptersRead: 0 } })
      }),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No reading tracked yet')).toBeVisible()
  },
}

const withMost = (count: number) =>
  http.get(api('/stats/activity'), ({ request }) => {
    const params = new URL(request.url).searchParams
    const rich = activityFor(params.get('from')!, params.get('to')!, 'rich')
    const most = Array.from({ length: count }, (_, i) => ({
      seriesId: i + 1,
      title: seriesById(i + 1).title,
      coverUrl: cover(i + 1),
      count: 40 - i * 3,
      seconds: 9000 - i * 700,
    }))
    return HttpResponse.json({ ...rich, topRead: most, topByTime: most, leastRead: [] })
  })

/** However few series were read, their covers leave no cell empty. */
export const TwoSeriesRead: Story = { parameters: { msw: [withMost(2)] } }
export const FiveSeriesRead: Story = { parameters: { msw: [withMost(5)] } }
export const EightSeriesRead: Story = {
  parameters: { msw: [withMost(8)] },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.what-read-most > li')).toHaveLength(8))
    const shelf = canvasElement.querySelector('.what-read-most')!.getBoundingClientRect()
    const area = [...canvasElement.querySelectorAll('.what-read-most > li')]
      .map((li) => li.getBoundingClientRect())
      .reduce((sum, box) => sum + box.width * box.height, 0)
    // All of the shelf but the gaps between the covers.
    await expect(area / (shelf.width * shelf.height)).toBeGreaterThan(0.85)
  },
}

export const ReadTrackingOff: Story = {
  parameters: { msw: [activityHandler('untracked')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No reading tracked yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/stats/activity'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/stats/activity'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your reading")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const FinishNextFailed: Story = {
  parameters: { msw: [http.get(api('/stats/standing'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load what is left to finish")).toBeVisible()
    await expect(await canvas.findByText('Most read')).toBeVisible()
  },
}
