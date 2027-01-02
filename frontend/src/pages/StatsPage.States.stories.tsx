import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import {
  activityHandler,
  insightsHandler,
  libraryGrowthHandler,
  libraryHandler,
  progressSummaryNewcomer,
  progressSummaryOff,
  statsPageBase,
  standingHandler,
  yearsHandler,
} from '../../.storybook/mocks/insights'
import { fullYear } from '../../.storybook/mocks/rewind'
import { seriesById } from '../../.storybook/mocks/shared'
import { clearTabState } from '../lib/pageState'
import StatsPage from './StatsPage'

const meta = {
  title: 'Pages/StatsPage/States',
  component: StatsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { initialEntries: ['/stats'] }, msw: statsPageBase() },
  beforeEach: () => clearTabState(),
} satisfies Meta<typeof StatsPage>

export default meta
type Story = StoryObj<typeof meta>

export const RewindOpens: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const play = await canvas.findByRole('button', { name: 'Play Rewind' })
    // Disabled until the year's activity has loaded.
    await waitFor(() => expect(play).toBeEnabled())
    await userEvent.click(play)
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name: '2026 Rewind' })).toBeVisible()
    await userEvent.click(await body.findByRole('button', { name: 'Close Rewind' }))
  },
}

/** 2 January, with series added last year and nothing read in it: Rewind plays this year instead. */
export const RewindPassesOverAnEmptyYear: Story = {
  parameters: {
    msw: [
      http.get(api('/stats/rewind'), ({ request }) => {
        const year = Number(new URL(request.url).searchParams.get('year'))
        return HttpResponse.json({ ...fullYear(year), ...(year === 2026 ? { reads: [] } : {}) })
      }),
      yearsHandler([2026, 2027]),
      ...statsPageBase(),
    ],
  },
  beforeEach: () => {
    clearTabState()
    const Shifted = globalThis.Date
    const offset = new Shifted(2027, 0, 2, 12).getTime() - Shifted.now()
    globalThis.Date = class extends Shifted {
      constructor(...args: unknown[]) {
        if (args.length === 0) super(Shifted.now() + offset)
        else super(...(args as [number]))
      }
      static now() {
        return Shifted.now() + offset
      }
    } as DateConstructor
    return () => {
      globalThis.Date = Shifted
    }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Looked at as a whole first, the empty year is known to be empty.
    await userEvent.click(await canvas.findByRole('radio', { name: 'Year' }))
    const picker = await canvas.findByRole('combobox', { name: 'Year' })
    await userEvent.click(picker)
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('option', { name: '2026' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Play Rewind' })).toHaveAttribute('data-tip', 'You read nothing in 2026'))
    await userEvent.click(canvas.getByRole('radio', { name: '30 days' }))
    const play = await canvas.findByRole('button', { name: 'Play Rewind' })
    await waitFor(() => expect(play).toBeEnabled())
    await userEvent.click(play)
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name: '2027 Rewind' })).toBeVisible()
    await expect(body.queryByText('You read nothing in 2026')).toBeNull()
    await userEvent.click(await body.findByRole('button', { name: 'Close Rewind' }))
  },
}

/** A reader who only has Kavita-reported reads, or nothing yet, gets guidance in place of charts. */
export const ReadTrackingOff: Story = {
  parameters: {
    msw: [
      ...statsPageBase(),
      activityHandler('untracked'),
      http.get(api('/stats/years'), () => HttpResponse.json([])),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No reading tracked yet')).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('region', { name: 'Habits' })).toBeNull())
    await expect(canvas.getAllByText('No reading tracked yet')).toHaveLength(1)
    await expect(within(canvas.getByRole('navigation', { name: 'Stats sections' })).queryByRole('button', { name: 'Habits' })).toBeNull()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Play Rewind' })).toBeDisabled())
  },
}

/** A first week: a handful of chapters, no history to chart, nothing to compare. */
export const NewReader: Story = {
  parameters: {
    msw: [
      ...statsPageBase(progressSummaryNewcomer),
      activityHandler('sparse'),
      insightsHandler('sparse'),
      standingHandler('sparse'),
      libraryHandler('empty'),
      libraryGrowthHandler('empty'),
      yearsHandler([2026]),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: seriesById(5).title })).toBeVisible()
    await expect(canvas.queryByText('Day by day')).toBeNull()
  },
}

export const ProgressSwitchedOff: Story = {
  parameters: { msw: statsPageBase(progressSummaryOff) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Progress tracking is switched off/)).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: {
    msw: [
      ...statsPageBase(),
      http.get(api('/stats/activity'), () => neverResolve()),
      http.get(api('/stats/insights'), () => neverResolve()),
      http.get(api('/stats/standing'), () => neverResolve()),
      http.get(api('/stats/library'), () => neverResolve()),
      http.get(api('/stats/years'), () => neverResolve()),
    ],
  },
}

export const ServerError: Story = {
  parameters: {
    msw: [
      ...statsPageBase(),
      http.get(api('/stats/activity'), () => failWith(500)),
      http.get(api('/stats/insights'), () => failWith(500)),
      http.get(api('/stats/standing'), () => failWith(500)),
      http.get(api('/stats/library'), () => failWith(500)),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load library stats")).toBeVisible()
  },
}
