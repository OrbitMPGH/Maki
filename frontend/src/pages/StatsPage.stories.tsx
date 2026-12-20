import { statsPageBase } from '@sb/mocks/insights'
import { bodyOf, clickRole, isChecked, isEnabled, noRole, rolePlay, roleVal, route, seeRole, seeText, type Meta, type StoryObj } from '@sb/storyHelpers'
import StatsPage from './StatsPage'

const meta = { component: StatsPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...route('/stats'), msw: statsPageBase() } } satisfies Meta<typeof StatsPage>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Stats'); await seeText(canvas, 'Day by day', 'Hour of day and weekday', 'Finish rate', 'Growth', 'Level 12') },
}
export const AdminReaderPicker: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const picker = await canvas.findByRole('combobox', { name: 'Reader' })
    await isEnabled(canvas, 'button', 'Play Rewind')
    await userEvent.click(picker)
    await clickRole(bodyOf(canvasElement), userEvent, 'option', 'Rin')
    await noRole(canvas, 'button', 'Play Rewind')
  },
}
export const Reader: Story = {
  parameters: { auth: 'reader', msw: statsPageBase() }, play: async ({ canvas }) => { await seeText(canvas, 'Day by day'); await noRole(canvas, 'combobox', 'Reader') },
}
export const AllTime: Story = {
  play: async ({ canvas, userEvent }) => { await clickRole(canvas, userEvent, 'radio', 'All time'); await isChecked(canvas, 'radio', 'All time'); await seeText(canvas, 'Day by day') },
}
export const YearDrillDown: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'radio', 'Year')
    await roleVal(canvas, 'combobox', 'Year', '2026')
    await roleVal(canvas, 'combobox', 'Month', 'Whole year')
  },
}
export const DeepLinkedSection: Story = { parameters: { ...route('/stats?section=progress'), msw: statsPageBase() }, play: rolePlay('region', 'Progress') }
