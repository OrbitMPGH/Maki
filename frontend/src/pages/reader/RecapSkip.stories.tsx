import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent } from 'storybook/test'
import { clickBtn, noRole } from '../../../.storybook/storyHelpers'
import RecapSkip from './RecapSkip'

const meta = {
  component: RecapSkip,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { phase: 'offer', onSkip: fn() },
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof RecapSkip>

export default meta
type Story = StoryObj<typeof meta>

export const Offer: Story = {
  play: async ({ canvas, args }) => {
    await clickBtn(canvas, userEvent, 'Skip recap')
    await expect(args.onSkip).toHaveBeenCalledOnce()
  },
}

export const Skipped: Story = {
  args: { phase: 'skipped' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('status')).toHaveTextContent('Recap skipped')
    await noRole(canvas, 'button')
  },
}

export const Gone: Story = {
  args: { phase: null },
  play: async ({ canvasElement }) => { await expect(canvasElement.querySelector('.reader-recap-skip')).toBeNull() },
}
