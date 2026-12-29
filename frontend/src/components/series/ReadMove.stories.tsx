import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { ReadBar, SwapText } from './ReadMove'

/** The Read bar and its count moving on after a chapter. */
const meta = {
  component: ReadBar,
  tags: ['ai-generated'],
  args: { value: 9, max: 10, size: 6 },
  render: (args) => (
    <div style={{ width: 320 }}>
      <SwapText old={args.from == null ? null : `${args.from} / ${args.max}`}>
        {args.value} / {args.max}
      </SwapText>
      <ReadBar {...args} />
    </div>
  ),
} satisfies Meta<typeof ReadBar>

export default meta
type Story = StoryObj<typeof meta>

export const AtRest: Story = {}

export const MovingOn: Story = {
  args: { from: 6 },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector('.read-bar-lit')).toBeInTheDocument()
  },
}
