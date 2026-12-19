import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { catalogueRails, discoverPage } from '../../../.storybook/mocks/discover'
import { catalogue } from '../../../.storybook/mocks/shared'
import { calledWith, clickRole } from '../../../.storybook/storyHelpers'
import { DiscoverCatalogue } from './DiscoverCatalogue'

const owned = new Map(catalogue.map((c) => [String(c.mangaBakaId), c.id]))
const meta = {
  component: DiscoverCatalogue, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() },
  args: { rails: catalogueRails, cols: { base: 2, sm: 3, md: 4, lg: 6 }, seriesIdFor: (item) => owned.get(item.providerId) ?? null, onOpen: fn(), onShowMore: fn() },
} satisfies Meta<typeof DiscoverCatalogue>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => { const [first] = await canvas.findAllByRole('tab'); await waitFor(() => expect(first).toHaveAttribute('aria-selected', 'true')) },
}
export const SwitchFeed: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'tab', 'Top rated')
    await waitFor(() => expect(canvas.getByRole('tab', { name: 'Top rated' })).toHaveAttribute('aria-selected', 'true'))
    await waitFor(() => expect(canvas.getByRole('tab', { name: 'Most popular' })).toHaveAttribute('aria-selected', 'false'))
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
    await waitFor(() => expect(args.onOpen).toHaveBeenCalled())
  },
}
export const SingleFeed: Story = { args: { rails: [catalogueRails[0]] } }
