import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { standingFor } from '../../../../.storybook/mocks/insights'
import { seeText } from '../../../../.storybook/storyHelpers'
import { Panel } from '../../../components/ui/Panel'
import { RatingDumbbell } from './RatingDumbbell'

const series = standingFor('rich').ratings!.series
const meta = {
  component: RatingDumbbell, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <Panel p="md" style={{ maxWidth: 560 }}><Story /></Panel>], args: { series },
} satisfies Meta<typeof RatingDumbbell>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, 'Snowfield Letters')
    const link = canvas.getAllByRole('link')[0]
    await expect(link).toHaveAttribute('data-tip', series[0].title)
    await userEvent.tab()
    await expect(link).toHaveFocus()
    await expect(canvas.getAllByText(/^You \d+(\.\d)?, the crowd \d+(\.\d)?$/)).toHaveLength(series.length)
  },
}
export const AgreeingWithTheCrowd: Story = { args: { series: series.filter((s) => s.yours === s.community) } }
