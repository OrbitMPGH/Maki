import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import { calledTimes, clickBtn, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { RateHint } from './RateHint'

const meta = { component: RateHint, tags: ['ai-generated'], args: { onRate: fn(), onKeep: fn(), onDismiss: fn() } } satisfies Meta<typeof RateHint>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: async ({ canvas }) => { await seeText(canvas, "You've finished this. How was it?"); await seeRole(canvas, 'group', 'Rate this series') } }
export const KeepSoFar: Story = {
  args: { soFar: 8 },
  play: async ({ args, canvas, userEvent }) => { await seeText(canvas, 'You had this at 8 so far. Keep it?'); await clickBtn(canvas, userEvent, 'Keep 8'); await calledTimes(args.onKeep, 1) },
}
export const Dismiss: Story = { play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Dismiss'); await calledTimes(args.onDismiss, 1) } }
