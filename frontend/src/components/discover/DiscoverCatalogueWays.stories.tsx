import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { discoverPage } from '../../../.storybook/mocks/discover'
import { clickBtn, seeRole, textPlay } from '../../../.storybook/storyHelpers'
import { DiscoverCatalogueWays } from './DiscoverCatalogueWays'

const meta = {
  component: DiscoverCatalogueWays, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() },
  args: { cols: { base: 2, sm: 4, lg: 6 }, onOpen: fn(), seriesIdFor: () => null, children: <p>The catalogue feeds</p> },
} satisfies Meta<typeof DiscoverCatalogueWays>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('The catalogue feeds') }
export const ChooseAWay: Story = {
  play: async ({ canvas, userEvent }) => {
    const door = await clickBtn(canvas, userEvent, /Short and finished/)
    await waitFor(() => expect(door).toHaveAttribute('aria-pressed', 'true'))
    await seeRole(canvas, 'button', /Show all/)
    await waitFor(() => expect(canvas.queryByText('The catalogue feeds')).toBeNull())
  },
}
export const ChooseAGenre: Story = {
  play: async ({ canvas, userEvent }) => {
    const chip = await clickBtn(canvas, userEvent, 'Mystery')
    await waitFor(() => expect(chip).toHaveAttribute('aria-pressed', 'true'))
  },
}
