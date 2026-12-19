import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import { calledTimes, calledWith, clickBtn, noRole, seeText } from '../../../.storybook/storyHelpers'
import { RatingCheckpointPrompt } from './RatingCheckpointPrompt'

const meta = { component: RatingCheckpointPrompt, tags: ['ai-generated'], args: { checkpoint: 'hooked', onRate: fn(), onDismiss: fn() } } satisfies Meta<typeof RatingCheckpointPrompt>
export default meta
type Story = StoryObj<typeof meta>

export const Hooked: Story = { play: async ({ canvas }) => { await seeText(canvas, 'How is it going so far?'); await noRole(canvas, 'button', /Still a/) } }
export const CaughtUpKeepsTheScore: Story = {
  args: { checkpoint: 'caughtUp', soFar: 7 },
  play: async ({ args, canvas, userEvent }) => { await seeText(canvas, "You're caught up. How is it so far?"); await clickBtn(canvas, userEvent, 'Still a 7'); await calledWith(args.onRate, 7) },
}
export const Dismiss: Story = { play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Dismiss'); await calledTimes(args.onDismiss, 1) } }
