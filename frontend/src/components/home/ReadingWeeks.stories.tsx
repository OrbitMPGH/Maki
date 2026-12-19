import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import type { HeatmapDay } from '../../api/hooks'
import { continueReading, progressSummary } from '../../../.storybook/mocks/home'
import { noRole, noText, phoneViewport, seeText, type Scope } from '../../../.storybook/storyHelpers'
import { ContinueHero } from './ContinueHero'
import { ReadingWeeks } from './ReadingWeeks'

const localDay = (back: number) => {
  const d = new Date()
  d.setDate(d.getDate() - back)
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
}
const pattern = [0, 9, 14, 2, 5, 0, 3, 12, 0, 21, 5, 3, 0, 7, 1, 0, 9, 4, 6, 0, 2, 11, 3, 0, 8, 5, 2, 0, 4, 9, 1, 6, 0, 3, 7]
const history = (readToday: boolean): HeatmapDay[] =>
  pattern.map((c, back) => ({ date: localDay(back), chapters: back === 0 ? (readToday ? 4 : 0) : c, seconds: 0 }))
    .map((d) => ({ ...d, seconds: d.chapters * 340 })).filter((d) => d.chapters > 0)

const meta = {
  component: ReadingWeeks, tags: ['ai-generated'], args: { days: history(false), summary: progressSummary }, parameters: { layout: 'padded' },
} satisfies Meta<typeof ReadingWeeks>
export default meta
type Story = StoryObj<typeof meta>

const inHero: Story['render'] = (args) => <ContinueHero items={continueReading} glance={<ReadingWeeks {...args} />} />
const glanceStory = (play: (g: Scope, el: HTMLElement) => Promise<unknown>, extra?: Partial<Story>, region = 'Last 5 weeks'): Story => ({
  ...extra,
  play: async ({ canvas }) => { const el = await canvas.findByRole('region', { name: region }); await play(within(el), el) },
})

export const InTheHero = glanceStory(async (g) => {
  await seeText(g, 'Read today to keep it going')
  await expect(g.getByLabelText('Current streak: 6 days')).toBeVisible()
  await waitFor(() => expect(g.getByRole('progressbar', { name: 'This week' })).toHaveAttribute('aria-valuenow', '14'))
}, { args: { hosted: true }, render: inHero })
export const ReadToday = glanceStory((g) => seeText(g, 'You read today. Longest streak: 31 days'), {
  args: { days: history(true), hosted: true }, render: inHero,
})
export const PhoneLinksToStats = glanceStory(async (g) => {
  const links = g.getAllByRole('link')
  await expect(links).toHaveLength(1)
  await expect(links[0]).toHaveAttribute('href', '/stats?section=rhythm')
  await expect(links[0]).toBeVisible()
}, { args: { hosted: true }, globals: phoneViewport.globals, render: inHero }, 'This week')
export const OnItsOwn = glanceStory(async (g, el) => { await expect(el).not.toHaveAttribute('data-hosted'); await seeText(g, 'Days read') })
export const NewReader = glanceStory(async (g) => {
  await seeText(g, 'Read a chapter to start a streak')
  await noRole(g, 'progressbar')
}, { args: { days: [], summary: { ...progressSummary, currentStreak: 0, longestStreak: 0, goals: [] } } })
export const StreaksSwitchedOff = glanceStory(async (g) => {
  await expect(g.queryByLabelText(/Current streak/)).toBeNull()
  await noText(g, 'Read today to keep it going')
}, { args: { summary: { ...progressSummary, showStreaks: false } } })
export const GoalMet = glanceStory((g) => seeText(g, /120 minutes/), {
  args: { summary: { ...progressSummary, goals: [{ id: 1, period: 'Week', metric: 'Minutes', target: 120, progress: 150 }] } },
})
export const OnlyAMonthGoal = glanceStory((g) => noRole(g, 'progressbar'), {
  args: { summary: { ...progressSummary, goals: [{ id: 1, period: 'Month', metric: 'Chapters', target: 120, progress: 80 }] } },
})
