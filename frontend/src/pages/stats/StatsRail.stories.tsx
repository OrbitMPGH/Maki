import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { clickBtn, isChecked, route, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { RangeControl } from './RangeControl'
import { StatsRail } from './StatsRail'
import { StatsSection } from './StatsSection'
import { STATS_SECTIONS } from './sectionList'
import type { RangePreset } from './StatsRange'

function Window() {
  const [preset, setPreset] = useState<RangePreset>('30d')
  return <RangeControl preset={preset} onPresetChange={setPreset} year={2026} onYearChange={() => {}} month={null} onMonthChange={() => {}} yearOptions={['2026']} size="xs" />
}
const meta = {
  component: StatsRail, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...route('/stats') },
  render: (args) => (
    <div className="stats-layout" style={{ padding: 16 }}>
      <StatsRail {...args} />
      {STATS_SECTIONS.map((s) => <StatsSection key={s.key} sectionKey={s.key} icon={s.icon} title={s.key}><div style={{ height: 320 }} /></StatsSection>)}
    </div>
  ),
} satisfies Meta<typeof StatsRail>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'navigation', 'Stats sections')
    await waitFor(() => expect(canvas.getByRole('button', { name: /Reading/ })).toHaveAttribute('aria-current', 'location'))
  },
}
export const WithWindowPicker: Story = {
  args: { end: <Window /> },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /Taste/)
    await waitFor(() => expect(canvas.getByRole('button', { name: /Taste/ })).toHaveAttribute('aria-current', 'location'))
    await isChecked(canvas, 'radio', '30 days')
  },
}
export const DeepLinked: Story = {
  parameters: route('/stats?section=library'),
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /Library/ })).toHaveAttribute('aria-current', 'location'))
    await seeText(canvas, 'everyone')
  },
}
