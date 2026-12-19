import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { richRhythm } from '../../../../.storybook/mocks/insights'
import { seeText } from '../../../../.storybook/storyHelpers'
import { Panel } from '../../../components/ui/Panel'
import { formatHour } from '../../../format'
import { HourMatrix } from './HourMatrix'

const meta = {
  component: HourMatrix, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <Panel p="md" style={{ maxWidth: 720 }}><Story /></Panel>], args: { secondsByWeekdayHour: richRhythm },
} satisfies Meta<typeof HourMatrix>
export default meta
type Story = StoryObj<typeof meta>

export const Evenings: Story = {
  play: async ({ canvasElement, canvas }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.stats-matrix-cell')).toHaveLength(168))
    await seeText(canvas, /Less/)
  },
}
export const KeyboardGrid: Story = {
  play: async ({ canvas, userEvent }) => {
    const grid = within(await canvas.findByRole('grid', { name: 'Reading time by weekday and hour' }))
    const [rows, cells] = [grid.getAllByRole('row'), grid.getAllByRole('gridcell')]
    await expect(rows).toHaveLength(8)
    await expect(cells).toHaveLength(168)
    const headers = within(rows[0]).getAllByRole('columnheader')
    const monday = within(rows[1])
    const mondayCells = [monday.getByRole('rowheader'), ...monday.getAllByRole('gridcell')]
    await expect(headers).toHaveLength(mondayCells.length)
    await expect(headers.findIndex((h) => h.getAttribute('aria-label') === formatHour(0))).toBe(mondayCells.indexOf(monday.getAllByRole('gridcell')[0]))
    await expect(headers.at(-1)).toHaveAttribute('aria-label', formatHour(23))
    await userEvent.tab()
    await expect(cells[0]).toHaveFocus()
    await expect(cells[0]).toHaveAccessibleName(/^Monday .*: \d+ min$/)
    await expect(getComputedStyle(cells[0]).outlineStyle).toBe('solid')
    await userEvent.keyboard('{ArrowDown}{ArrowRight}')
    await expect(cells[25]).toHaveFocus()
    await expect(cells[25]).toHaveAccessibleName(/^Tuesday /)
  },
}
export const SingleSitting: Story = { args: { secondsByWeekdayHour: Array.from({ length: 168 }, (_, i) => (i === 5 * 24 + 23 ? 5400 : 0)) } }
export const Empty: Story = { args: { secondsByWeekdayHour: Array.from({ length: 168 }, () => 0) } }
