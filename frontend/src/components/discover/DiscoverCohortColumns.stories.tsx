import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import { cohortRail, discoverPage } from '../../../.storybook/mocks/discover'
import { calledWith, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { DiscoverCohortColumns } from './DiscoverCohortColumns'

const meta = {
  component: DiscoverCohortColumns, tags: ['ai-generated'], parameters: { layout: 'padded', msw: discoverPage() },
  args: { rail: cohortRail, onOpen: fn(), onSeeAll: fn(), seriesIdFor: () => null },
} satisfies Meta<typeof DiscoverCohortColumns>
export default meta
type Story = StoryObj<typeof meta>

export const Groups: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await seeText(canvas, '42%')
    await userEvent.click((await canvas.findAllByRole('button', { name: /See all/ }))[1])
    await calledWith(args.onSeeAll, 7)
  },
}
export const OneGroup: Story = { args: { rail: { ...cohortRail, groups: cohortRail.groups?.slice(0, 1) } }, play: textPlay('Most of them finished') }
