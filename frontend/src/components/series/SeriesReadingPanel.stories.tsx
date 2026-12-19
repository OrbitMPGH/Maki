import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, within } from 'storybook/test'
import { seriesReadingStats } from '../../../.storybook/mocks/series'
import { noRole, noText, seeRole, seeText, withMaxWidth } from '../../../.storybook/storyHelpers'
import { SeriesReadingPanel } from './SeriesReadingPanel'

const meta = {
  component: SeriesReadingPanel, tags: ['ai-generated'], decorators: [withMaxWidth(920)],
  args: { stats: seriesReadingStats, estimate: { seconds: 20_640, remainingChapters: 43, style: 'paged' as const, sampleChapters: 88, seriesSpecific: true } },
} satisfies Meta<typeof SeriesReadingPanel>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'Your reading')
    await seeText(canvas, '11h 44m', 'across 37 sittings', 'About 5h 44m')
    const bars = await seeRole(canvas, 'list', 'Time per week')
    await expect(within(bars).getAllByRole('listitem').at(-1)).toHaveTextContent(/^Week of .+: /)
  },
}
export const CaughtUp: Story = {
  args: { estimate: null },
  play: async ({ canvas }) => { await seeText(canvas, '11h 44m'); await noText(canvas, 'Time to finish') },
}
export const NoTimeline: Story = {
  args: { stats: { ...seriesReadingStats, sittings: 0, timeline: [], chapterMedianSeconds: null }, estimate: null },
  play: async ({ canvas }) => { await seeText(canvas, 'over 88 chapters'); await noRole(canvas, 'img', 'Time per week'); await noText(canvas, 'Per chapter') },
}
export const MonthlyHistory: Story = {
  args: {
    stats: {
      ...seriesReadingStats, bucketUnit: 'month',
      timeline: [0, 3600, 7200, 5400, 0, 0, 1800, 9000, 12000, 6000, 4000, 2400].map((seconds, i) => ({
        bucket: i === 0 ? '2025-12' : `2026-${String(i).padStart(2, '0')}`, seconds,
      })),
    },
  },
  play: async ({ canvas }) => { await seeRole(canvas, 'list', 'Time per month'); await seeText(canvas, 'This month: 40m') },
}
