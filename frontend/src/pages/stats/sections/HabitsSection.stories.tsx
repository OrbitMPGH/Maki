import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { getFail, getHang } from '../../../../.storybook/mocks/api'
import { activityHandler, sectionProps, standingHandler } from '../../../../.storybook/mocks/insights'
import { noText, seeText, textPlay } from '../../../../.storybook/storyHelpers'
import HabitsSection from './HabitsSection'

const meta = {
  component: HabitsSection, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <div className="stats-layout"><Story /></div>], args: sectionProps,
} satisfies Meta<typeof HabitsSection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('Finish rate', 'Where you stop', 'Slowest pace', 'Backlog', 'Median') }
export const NewReader: Story = {
  parameters: { msw: [activityHandler('sparse'), standingHandler('sparse')] },
  play: async ({ canvas }) => { await seeText(canvas, 'Nothing unfinished to chart.'); await noText(canvas, 'Backlog') },
}
export const ReadTrackingOff: Story = { parameters: { msw: [activityHandler('untracked')] }, play: textPlay('No reading tracked yet') }
export const Loading: Story = { parameters: { msw: [getHang('/stats/standing')] } }
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/stats/standing', 500)] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load your habits"); await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
