import { discoverPage } from '@sb/mocks/discover'
import { clickBtn, expect, fn, goneText, seeRole, textPlay, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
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
    await wf(() => expect(door).toHaveAttribute('aria-pressed', 'true'))
    await seeRole(canvas, 'button', /Show all/)
    await goneText(canvas, 'The catalogue feeds')
  },
}
export const ChooseAGenre: Story = {
  play: async ({ canvas, userEvent }) => { const chip = await clickBtn(canvas, userEvent, 'Mystery'); await wf(() => expect(chip).toHaveAttribute('aria-pressed', 'true')) },
}
