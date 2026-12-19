import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import '@mantine/charts/styles.css'
import { getFail, getHang, getJson } from '../../../../.storybook/mocks/api'
import {
  activityHandler, insightsHandler, progressSummaryHandler,
  progressSummaryOff, progressSummaryRich, sectionProps, standingHandler,
} from '../../../../.storybook/mocks/insights'
import { noText, seeText, textPlay } from '../../../../.storybook/storyHelpers'
import RhythmSection from './RhythmSection'

const rich = progressSummaryHandler(progressSummaryRich)
const meta = {
  component: RhythmSection, tags: ['ai-generated'], parameters: { layout: 'padded', msw: [rich] },
  decorators: [(Story) => <div className="stats-layout"><Story /></div>], args: sectionProps,
} satisfies Meta<typeof RhythmSection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('Hour of day and weekday', 'Reading days', 'Saturday') }
export const WithoutHeatmap: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryOff)] },
  play: async ({ canvas }) => { await seeText(canvas, 'Bookmarks added'); await noText(canvas, 'Reading days') },
}
export const NoTimedReading: Story = {
  parameters: { msw: [rich, insightsHandler('sparse'), standingHandler('sparse')] },
  play: async ({ canvas }) => { await expect((await seeText(canvas, 'No timed reading yet')).closest('.empty-state')).toHaveAttribute('data-framed') },
}
export const NothingReadYet: Story = {
  parameters: { msw: [rich, insightsHandler('sparse'), standingHandler('sparse'), getJson('/progress/heatmap', [])] },
  play: textPlay('No timed reading yet', /^Nothing read in the last/),
}
export const ReadTrackingOff: Story = { parameters: { msw: [rich, activityHandler('untracked')] }, play: textPlay('No reading tracked yet') }
export const Loading: Story = { parameters: { msw: [rich, getHang('/stats/insights')] } }
export const LoadFailed: Story = {
  parameters: { msw: [rich, getFail('/stats/insights', 500)] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load your reading rhythm"); await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
