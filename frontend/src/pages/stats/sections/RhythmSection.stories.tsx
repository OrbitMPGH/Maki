import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { http } from 'msw'
import '@mantine/charts/styles.css'
import { api, failWith, neverResolve } from '../../../../.storybook/mocks/api'
import {
  activityHandler,
  insightsHandler,
  progressSummaryHandler,
  progressSummaryOff,
  progressSummaryRich,
  sectionProps,
  standingHandler,
} from '../../../../.storybook/mocks/insights'
import RhythmSection from './RhythmSection'

const meta = {
  component: RhythmSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: [progressSummaryHandler(progressSummaryRich)] },
  decorators: [
    (Story) => (
      <div className="stats-layout">
        <Story />
      </div>
    ),
  ],
  args: sectionProps,
} satisfies Meta<typeof RhythmSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Hour of day and weekday')).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Diary' })).toBeVisible()
    await expect(await canvas.findByText('Saturday')).toBeVisible()
  },
}

/** With progress tracking off there is no diary, only the bookmarks panel. */
export const WithoutDiary: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryOff)] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Bookmarks added')).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Diary' })).toBeNull()
  },
}

/** Chapters marked read from Kavita or OPDS carry no time, so there is no rhythm to draw. Nothing
 *  else frames that spot, so the empty state carries its own dashed frame. */
export const NoTimedReading: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryRich), insightsHandler('sparse'), standingHandler('sparse')] },
  play: async ({ canvas }) => {
    const title = await canvas.findByText('No timed reading yet')
    await expect(title).toBeVisible()
    await expect(title.closest('.empty-state')).toHaveAttribute('data-framed')
  },
}

/** A reader with nothing timed and no reading days still sees the empty year, with its caption. */
export const NothingReadYet: Story = {
  parameters: {
    msw: [
      progressSummaryHandler(progressSummaryRich),
      insightsHandler('sparse'),
      standingHandler('sparse'),
      http.get(api('/progress/heatmap'), () => Response.json([])),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No timed reading yet')).toBeVisible()
    await expect(await canvas.findByText(/^Nothing read in the last/)).toBeVisible()
  },
}

export const ReadTrackingOff: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryRich), activityHandler('untracked')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No reading tracked yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryRich), http.get(api('/stats/insights'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryRich), http.get(api('/stats/insights'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your reading rhythm")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
