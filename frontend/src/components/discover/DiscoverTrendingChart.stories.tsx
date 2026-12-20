import { discoverPage, trendingRail } from '@sb/mocks/discover'
import { called, clickText, fn, seeText, type Meta, type StoryObj } from '@sb/storyHelpers'
import { DiscoverTrendingChart } from './DiscoverTrendingChart'

const meta = {
  component: DiscoverTrendingChart, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() }, args: { items: trendingRail.items, onOpen: fn(), seriesIdFor: () => null },
} satisfies Meta<typeof DiscoverTrendingChart>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await seeText(canvas, '420 places this month')
    await clickText(canvas, userEvent, args.items[1].title)
    await called(args.onOpen)
  },
}
export const NoClimbs: Story = { args: { items: trendingRail.items.map((item) => ({ ...item, climb: null })) } }
