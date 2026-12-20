import { discoverPage, sideInterestRails } from '@sb/mocks/discover'
import { calledWith, fn, type Meta, type StoryObj } from '@sb/storyHelpers'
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
