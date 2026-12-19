import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import '@mantine/charts/styles.css'
import { getFail, getHang } from '../../../../.storybook/mocks/api'
import { activityHandler, insightsHandler, sectionProps, standingHandler } from '../../../../.storybook/mocks/insights'
import { clickRole, isChecked, noText, seeText, textPlay } from '../../../../.storybook/storyHelpers'
import ReadingSection from './ReadingSection'

const meta = {
  component: ReadingSection, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <div className="stats-layout"><Story /></div>], args: sectionProps,
} satisfies Meta<typeof ReadingSection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, 'Day by day', 'Most read', 'Activity feed')
    await clickRole(canvas, userEvent, 'radio', 'Time')
    await isChecked(canvas, 'radio', 'Time')
  },
}
export const AllTime: Story = {
  args: { preset: 'all', previous: null, range: { from: '2024-01-01', to: '2026-10-19' }, windowLabel: 'all time' },
  play: async ({ canvas, canvasElement }) => { await seeText(canvas, 'Day by day'); await expect(canvasElement.querySelector('.figure-strip-delta')).toBeNull() },
}
export const NewReader: Story = {
  parameters: { msw: [activityHandler('sparse'), insightsHandler('sparse'), standingHandler('sparse')] },
  play: textPlay('Day by day', 'Nothing sits half read right now.'),
}
export const ReadTrackingOff: Story = { parameters: { msw: [activityHandler('untracked')] }, play: textPlay('No reading tracked yet') }
export const Loading: Story = { parameters: { msw: [getHang('/stats/activity')] } }
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/stats/activity', 500)] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load your reading"); await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
export const MidwayFailed: Story = {
  parameters: { msw: [getFail('/stats/standing', 500)] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load series read mid-way"); await noText(canvas, 'Nothing sits half read right now.') },
}
