import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { RateHint } from './RateHint'

const meta = {
  component: RateHint,
  tags: ['ai-generated'],
  args: { onRate: fn(), onKeep: fn(), onDismiss: fn() },
} satisfies Meta<typeof RateHint>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("You've finished this. How was it?")).toBeVisible()
  },
}

export const KeepSoFar: Story = {
  args: { soFar: 8 },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Keep 8' }))
    await waitFor(() => expect(args.onKeep).toHaveBeenCalledOnce())
  },
}

export const Dismiss: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Dismiss' }))
    await waitFor(() => expect(args.onDismiss).toHaveBeenCalledOnce())
  },
}
