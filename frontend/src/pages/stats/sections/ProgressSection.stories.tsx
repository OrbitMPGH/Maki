import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../../.storybook/mocks/api'
import {
  leaderboard,
  progressSummaryHandler,
  progressSummaryNewcomer,
  progressSummaryOff,
  progressSummaryRich,
  sectionProps,
} from '../../../../.storybook/mocks/insights'
import ProgressSection from './ProgressSection'

const meta = {
  component: ProgressSection,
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
} satisfies Meta<typeof ProgressSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Level 12')).toBeVisible()
    await expect(await canvas.findByText('Goals')).toBeVisible()
    await expect(await canvas.findByText('Leaderboard')).toBeVisible()
    await expect(await canvas.findByText('Badges')).toBeVisible()
    await expect(await canvas.findByText(/Closest badge/)).toBeVisible()
  },
}

export const NewReader: Story = {
  parameters: {
    msw: [
      progressSummaryHandler(progressSummaryNewcomer),
      http.get(api('/progress/achievements'), () => HttpResponse.json([])),
      http.get(api('/progress/leaderboard'), () => HttpResponse.json(leaderboard.slice(0, 1))),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No goals set yet.')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: 'Set a goal' })).toHaveAttribute(
      'href',
      '/settings?tab=reading&s=progress',
    )
    // Nobody else has opted in, so there is nobody to compare with.
    await expect(canvas.queryByText('Leaderboard')).toBeNull()
    await expect(canvas.queryByText('Badges')).toBeNull()
  },
}

export const LeaderboardFailed: Story = {
  parameters: { msw: [http.get(api('/progress/leaderboard'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the leaderboard")).toBeVisible()
    await expect(canvas.getByText('Goals')).toBeVisible()
  },
}

/** An admin looking at another reader sees no leaderboard: it answers about who opted in, not about
 * them. Level and Goals then share the row in two columns instead of leaving a third empty. */
export const ViewingAnotherReader: Story = {
  args: { userId: 2 },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Level 12')).toBeVisible()
    await expect(canvas.queryByText('Leaderboard')).toBeNull()
    const grid = (await canvas.findByText('Goals')).closest('.mantine-SimpleGrid-root')!
    await waitFor(() => expect(getComputedStyle(grid).gridTemplateColumns.split(' ')).toHaveLength(2))
  },
}

/** Someone else's goals are theirs to set, so their empty Goals panel offers no action. */
export const AnotherReaderWithoutGoals: Story = {
  args: { userId: 2 },
  parameters: { msw: [progressSummaryHandler(progressSummaryNewcomer)] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No goals set yet.')).toBeVisible()
    await expect(canvas.queryByRole('link', { name: 'Set a goal' })).toBeNull()
  },
}

export const SwitchedOff: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryOff)] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Progress tracking is switched off/)).toBeVisible()
  },
}

/** The skeleton holds the loaded layout: the insight line, the three panels and the badges panel. */
export const Loading: Story = {
  parameters: { msw: [http.get(api('/progress/summary'), () => neverResolve())] },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.stats-insight')).not.toBeNull())
    await waitFor(() => expect(canvasElement.querySelectorAll('.panel')).toHaveLength(4))
  },
}

/** A failed request is not reported as "switched off". */
export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/progress/summary'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Could not load your progress/)).toBeVisible()
  },
}
