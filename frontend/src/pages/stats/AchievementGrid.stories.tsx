import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { achievements } from '../../../.storybook/mocks/insights'
import { AchievementGrid } from './AchievementGrid'

const meta = {
  component: AchievementGrid,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { achievements },
} satisfies Meta<typeof AchievementGrid>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Reading' })).toBeVisible()
  },
}

export const ReaderBadgesOnly: Story = {
  args: { achievements: achievements.filter((a) => a.track === 'Reader') },
}

/** A new reader: everything locked, nothing graded past zero. */
export const AllLocked: Story = {
  args: {
    achievements: achievements.map((a) => ({
      ...a,
      tier: 0,
      tierName: null,
      value: 0,
      nextThreshold: a.tiers[0],
      unlockedAt: null,
    })),
  },
}
