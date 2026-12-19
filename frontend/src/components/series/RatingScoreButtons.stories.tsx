import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { calledWith } from '../../../.storybook/storyHelpers'
import { RatingScoreButtons } from './RatingScoreButtons'

const meta = { component: RatingScoreButtons, tags: ['ai-generated'], args: { label: 'Rate this series', onPick: fn() } } satisfies Meta<typeof RatingScoreButtons>
export default meta
type Story = StoryObj<typeof meta>

export const Unrated: Story = {
  play: async ({ args, canvas, userEvent }) => {
    const nine = await canvas.findByRole('button', { name: 'Excellent 9' })
    await userEvent.hover(nine)
    await expect(await canvas.findByText('Excellent 9', { selector: '.rating-scores-caption' })).toBeVisible()
    await userEvent.click(nine); await calledWith(args.onPick, 9)
  },
}
export const SoFarDecimal: Story = {
  args: { soFar: 6.5 },
  play: async ({ canvas }) => {
    for (const [name, fill] of [['Good 7', '50%'], ['Decent 6', '100%'], ['Very good 8', '0%']]) {
      const btn = await canvas.findByRole('button', { name })
      await waitFor(() => expect(btn.style.getPropertyValue('--fill')).toBe(fill))
    }
  },
}
export const Rated: Story = {
  args: { value: 8 },
  play: async ({ canvas }) => {
    const eight = await canvas.findByRole('button', { name: 'Very good 8' })
    await waitFor(() => expect(eight).toHaveAttribute('aria-pressed', 'true'))
  },
}
