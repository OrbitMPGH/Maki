import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { daysAgo } from '../../../.storybook/mocks/api'
import { heatmapDays } from '../../../.storybook/mocks/insights'
import { Panel } from '../../components/ui/Panel'
import { ReadingHeatmap } from './ReadingHeatmap'

const meta = {
  component: ReadingHeatmap,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <Panel p="md">
        <Story />
      </Panel>
    ),
  ],
  args: { days: heatmapDays },
} satisfies Meta<typeof ReadingHeatmap>

export default meta
type Story = StoryObj<typeof meta>

export const Year: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('region', { name: 'Reading days' })).toBeVisible()
    await expect(await canvas.findByText('Less')).toBeVisible()
    await expect(canvas.queryByText(/Nothing read in the last/)).toBeNull()
  },
}

/** With a day to open, every square is a button and the open one is ringed. */
export const Pressable: Story = {
  args: { selected: daysAgo(9).slice(0, 10), onPress: fn() },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const open = await canvas.findByRole('button', { pressed: true })
    await expect(open).toHaveAttribute('data-date', args.selected)
    await expect(open).toHaveAttribute('tabindex', '0')
    await userEvent.click(canvasElement.querySelector(`[data-date="${daysAgo(16).slice(0, 10)}"]`)!)
    await expect(args.onPress).toHaveBeenLastCalledWith(daysAgo(16).slice(0, 10), expect.any(HTMLElement), false)
    await userEvent.keyboard('{ArrowRight}{Enter}')
    await expect(args.onPress).toHaveBeenLastCalledWith(args.selected, expect.any(HTMLElement), true)
  },
}

/** An address can name a day from before the grid. Tab still reaches it. */
export const OlderDaySelected: Story = {
  args: { selected: '2020-02-01', onPress: fn() },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('region', { name: 'Reading days' })).toBeVisible()
    await expect(canvasElement.querySelectorAll('.stats-heatmap-cell[tabindex="0"]')).toHaveLength(1)
  },
}

export const NewReader: Story = {
  args: {
    days: [
      { date: daysAgo(2).slice(0, 10), chapters: 3, seconds: 1100 },
      { date: daysAgo(1).slice(0, 10), chapters: 1, seconds: 400 },
    ],
  },
}

/** With no reading days the grid is all empty cells, so the panel says so in words. */
export const NothingYet: Story = {
  args: { days: [] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Nothing read in the last \d+ days\./)).toBeVisible()
  },
}
