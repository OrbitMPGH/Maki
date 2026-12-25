import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { http } from 'msw'
import { api, failWith, neverResolve } from '../../../../.storybook/mocks/api'
import { activityHandler, sectionProps, standingHandler } from '../../../../.storybook/mocks/insights'
import HabitsSection from './HabitsSection'

const meta = {
  component: HabitsSection,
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
} satisfies Meta<typeof HabitsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Where your 24 series stand')).toBeVisible()
    await expect(canvas.getAllByRole('button', { name: 'Mark as dropped' })).toHaveLength(3)
    await expect(await canvas.findByText('Where you stop')).toBeVisible()
    await expect(await canvas.findByText('Slowest pace')).toBeVisible()
    await expect(await canvas.findByText('Backlog')).toBeVisible()
    await expect(await canvas.findByText('Median')).toBeVisible()
  },
}

/** One series, being read: only the bar, with nothing gone quiet under it. */
export const NewReader: Story = {
  parameters: { msw: [activityHandler('sparse'), standingHandler('sparse')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Where your 1 series stands')).toBeVisible()
    await expect(canvas.queryByText('Gone quiet')).toBeNull()
    await expect(canvas.queryByText('Where you stop')).toBeNull()
    await expect(canvas.queryByText('Backlog')).toBeNull()
  },
}

export const ReadTrackingOff: Story = {
  parameters: { msw: [activityHandler('untracked')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No reading tracked yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/stats/standing'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/stats/standing'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your habits")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
