import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import { discoverPage, sideInterestRails } from '../../../.storybook/mocks/discover'
import { calledWith } from '../../../.storybook/storyHelpers'
import { DiscoverThemeCards } from './DiscoverThemeCards'

const meta = {
  component: DiscoverThemeCards, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() },
  args: { rails: sideInterestRails, onOpen: fn(), onShowMore: fn(), seriesIdFor: () => null },
} satisfies Meta<typeof DiscoverThemeCards>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^See all in/ }))[0])
    await calledWith(args.onShowMore, args.rails[0])
  },
}
export const OneTheme: Story = { args: { rails: sideInterestRails.slice(0, 1) } }
