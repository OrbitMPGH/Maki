import { useState } from 'react'
import { bodyOf, clickRole, clickText, isChecked, noRole, roleVal, type Meta, type StoryObj } from '@sb/storyHelpers'
import { RangeControl } from './RangeControl'
import type { RangePreset } from './StatsRange'

const meta = {
  component: RangeControl, tags: ['ai-generated'],
  args: { preset: '30d', year: 2026, month: null, yearOptions: ['2024', '2025', '2026'], size: 'sm', onPresetChange: () => {}, onYearChange: () => {}, onMonthChange: () => {} },
  render: function Render(args) {
    const [preset, setPreset] = useState<RangePreset>(args.preset)
    const [year, setYear] = useState(args.year)
    const [month, setMonth] = useState<number | null>(args.month)
    return <RangeControl {...args} preset={preset} onPresetChange={setPreset} year={year} onYearChange={setYear} month={month} onMonthChange={setMonth} />
  },
} satisfies Meta<typeof RangeControl>
export default meta
type Story = StoryObj<typeof meta>
export const Presets: Story = {
  play: async ({ canvas, userEvent }) => { await clickText(canvas, userEvent, '90 days'); await isChecked(canvas, 'radio', '90 days'); await noRole(canvas, 'combobox', 'Year') },
}
export const YearDrillDown: Story = {
  args: { preset: 'year' },
  play: async ({ canvas, userEvent, canvasElement }) => {
    await roleVal(canvas, 'combobox', 'Year', '2026')
    await clickRole(canvas, userEvent, 'combobox', 'Month')
    await clickRole(bodyOf(canvasElement), userEvent, 'option', 'March')
    await roleVal(canvas, 'combobox', 'Month', 'March')
  },
}
export const Compact: Story = { args: { size: 'xs', preset: 'all' } }
