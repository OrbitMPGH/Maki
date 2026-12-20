import { getFail, getHang, getRoutes } from '@sb/mocks/api'
import {
  leaderboard, progressSummaryHandler, progressSummaryNewcomer, progressSummaryOff, progressSummaryRich, sectionProps,
} from '@sb/mocks/insights'
import { mswStory, expect, noRole, noText, qCount, qHas, seeText, textPlay, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import ProgressSection from './ProgressSection'

const meta = {
  component: ProgressSection, tags: ['ai-generated'], parameters: { layout: 'padded', msw: [progressSummaryHandler(progressSummaryRich)] },
  decorators: [(Story) => <div className="stats-layout"><Story /></div>], args: sectionProps,
} satisfies Meta<typeof ProgressSection>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = { play: textPlay('Level 12', 'Goals', 'Leaderboard', 'Badges', /Closest badge/) }
export const NewReader: Story = {
  parameters: { msw: [progressSummaryHandler(progressSummaryNewcomer), ...getRoutes({ '/progress/achievements': [], '/progress/leaderboard': leaderboard.slice(0, 1) })] },
  play: async ({ canvas }) => {
    await seeText(canvas, 'No goals set yet.')
    await expect(await canvas.findByRole('link', { name: 'Set a goal' })).toHaveAttribute('href', '/settings?tab=reading&s=progress')
    await seeText(canvas, 'No one else on this instance has opted in yet.')
    await noText(canvas, 'Badges')
  },
}
export const ViewingAnotherReader: Story = {
  args: { userId: 2 },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Level 12')
    await noText(canvas, 'Leaderboard')
    const grid = (await canvas.findByText('Goals')).closest('.mantine-SimpleGrid-root')!
    await wf(() => expect(getComputedStyle(grid).gridTemplateColumns.split(' ')).toHaveLength(2))
  },
}
export const AnotherReaderWithoutGoals: Story = {
  args: { userId: 2 }, parameters: { msw: [progressSummaryHandler(progressSummaryNewcomer)] },
  play: async ({ canvas }) => { await seeText(canvas, 'No goals set yet.'); await noRole(canvas, 'link', 'Set a goal') },
}
export const SwitchedOff = mswStory([progressSummaryHandler(progressSummaryOff)], textPlay(/Progress tracking is switched off/))
export const Loading: Story = {
  parameters: { msw: [getHang('/progress/summary')] },
  play: async ({ canvasElement }) => {
    await qHas(canvasElement, '.stats-insight')
    await qCount(canvasElement, '.panel', 4)
  },
}
export const LoadFailed = mswStory([getFail('/progress/summary', 500)], textPlay(/Could not load your progress/))
