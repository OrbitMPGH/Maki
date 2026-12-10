import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { richRhythm } from '../../../../.storybook/mocks/insights'
import { Panel } from '../../../components/ui/Panel'
import { HourMatrix } from './HourMatrix'

const meta = {
  component: HourMatrix,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <Panel p="md" style={{ maxWidth: 720 }}>
        <Story />
      </Panel>
    ),
  ],
  args: { secondsByWeekdayHour: richRhythm },
} satisfies Meta<typeof HourMatrix>

export default meta
type Story = StoryObj<typeof meta>

export const Evenings: Story = {
  play: async ({ canvasElement, canvas }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.stats-matrix-cell')).toHaveLength(168))
    await expect(await canvas.findByText(/Less/)).toBeVisible()
  },
}

/** A grid of weekday rows: Tab enters on one cell, the arrows move between named cells, and focus draws the shared ring. */
export const KeyboardGrid: Story = {
  play: async ({ canvas, userEvent }) => {
    const grid = await canvas.findByRole('grid', { name: 'Reading time by weekday and hour' })
    await expect(within(grid).getAllByRole('row')).toHaveLength(8)
    await expect(within(grid).getAllByRole('gridcell')).toHaveLength(168)
    await userEvent.tab()
    const first = within(grid).getAllByRole('gridcell')[0]
    await expect(first).toHaveFocus()
    await expect(first).toHaveAccessibleName(/^Monday .*: \d+ min$/)
    await expect(getComputedStyle(first).outlineStyle).toBe('solid')
    await userEvent.keyboard('{ArrowDown}{ArrowRight}')
    const moved = within(grid).getAllByRole('gridcell')[25]
    await expect(moved).toHaveFocus()
    await expect(moved).toHaveAccessibleName(/^Tuesday /)
  },
}

/** One late-night Saturday sitting and nothing else. */
export const SingleSitting: Story = {
  args: { secondsByWeekdayHour: Array.from({ length: 168 }, (_, i) => (i === 5 * 24 + 23 ? 5400 : 0)) },
}

export const Empty: Story = {
  args: { secondsByWeekdayHour: Array.from({ length: 168 }, () => 0) },
}
