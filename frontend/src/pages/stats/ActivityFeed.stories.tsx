import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { activityFor, feedAdded, longFeed } from '../../../.storybook/mocks/insights'
import { ActivityFeed } from './ActivityFeed'

const rich = activityFor('2026-09-20', '2026-10-19', 'rich')

const meta = {
  component: ActivityFeed,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 720 }}>
        <Story />
      </div>
    ),
  ],
  args: { stats: rich },
} satisfies Meta<typeof ActivityFeed>

export default meta
type Story = StoryObj<typeof meta>

/** Finished, added, removed and stalled in one newest-first list; a series removed and re-added shows once. */
export const Default: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByRole('link', { name: 'Iron Petal Academy' })).toHaveLength(1))
    await expect(await canvas.findByText(/re-added 1×/)).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /Show all/ })).toBeNull()
  },
}

export const LongFeed: Story = {
  args: { stats: longFeed },
  play: async ({ canvas, userEvent }) => {
    const more = await canvas.findByRole('button', { name: 'Show all 30' })
    await userEvent.click(more)
    await expect(await canvas.findByRole('button', { name: 'Show less' })).toBeVisible()
  },
}

/** What the Finished figure opens: as many rows as it counts, with the whole feed one press away. */
export const FinishedOnly: Story = {
  args: { stats: longFeed, finishedOnly: true },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const rows = () => canvasElement.querySelectorAll('.stats-feed-row')
    await waitFor(() => expect(rows()).toHaveLength(longFeed.finished.length))
    await userEvent.click(await canvas.findByRole('button', { name: 'Show all 30' }))
    await waitFor(() => expect(rows()).toHaveLength(30))
  },
}

export const OnlyAdditions: Story = {
  args: { stats: { ...rich, finished: [], removed: [], dropped: [], added: feedAdded.slice(0, 2) } },
}

/** With nothing to list the component renders nothing at all. */
export const Nothing: Story = {
  args: { stats: { ...rich, finished: [], added: [], removed: [], dropped: [] } },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector('.mantine-Paper-root')).toBeNull()
  },
}
