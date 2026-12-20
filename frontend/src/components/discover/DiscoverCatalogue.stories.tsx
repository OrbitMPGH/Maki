import { catalogueRails, discoverPage } from '@sb/mocks/discover'
import { catalogue } from '@sb/mocks/shared'
import { called, calledWith, clickRole, expect, fn, roleAttr, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { DiscoverCatalogue } from './DiscoverCatalogue'

const owned = new Map(catalogue.map((c) => [String(c.mangaBakaId), c.id]))
const meta = {
  component: DiscoverCatalogue, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() },
  args: { rails: catalogueRails, cols: { base: 2, sm: 3, md: 4, lg: 6 }, seriesIdFor: (item) => owned.get(item.providerId) ?? null, onOpen: fn(), onShowMore: fn() },
} satisfies Meta<typeof DiscoverCatalogue>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas }) => { const [first] = await canvas.findAllByRole('tab'); await wf(() => expect(first).toHaveAttribute('aria-selected', 'true')) },
}
export const SwitchFeed: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'tab', 'Top rated')
    await roleAttr(canvas, 'tab', 'Top rated', 'aria-selected', 'true')
    await roleAttr(canvas, 'tab', 'Most popular', 'aria-selected', 'false')
  },
}
export const ShowMore: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Show more' }))[0])
    await calledWith(args.onShowMore, expect.objectContaining({ key: 'popular' }))
  },
}
export const OpenTitle: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^View and add / }))[0])
    await called(args.onOpen)
  },
}
export const SingleFeed: Story = { args: { rails: [catalogueRails[0]] } }
