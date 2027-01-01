import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, screen, waitFor, within } from 'storybook/test'
import type { HeatmapDay } from '../../api/hooks'
import { continueReading, progressSummary } from '../../../.storybook/mocks/home'
import { ContinueHero } from './ContinueHero'
import { ReadingWeeks } from './ReadingWeeks'

// Local dates, the way the server buckets them for the reader's own time zone.
const localDay = (back: number) => {
  const d = new Date()
  d.setDate(d.getDate() - back)
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
}
const pattern = [0, 9, 14, 2, 5, 0, 3, 12, 0, 21, 5, 3, 0, 7, 1, 0, 9, 4, 6, 0, 2, 11, 3, 0, 8, 5, 2, 0, 4, 9, 1, 6, 0, 3, 7]
const history = (readToday: boolean): HeatmapDay[] =>
  pattern
    .map((chapters, back) => ({ date: localDay(back), chapters: back === 0 ? (readToday ? 4 : 0) : chapters, seconds: 0 }))
    .map((d) => ({ ...d, seconds: d.chapters * 340 }))
    .filter((d) => d.chapters > 0)

const meta = {
  component: ReadingWeeks,
  tags: ['ai-generated'],
  args: { days: history(false), summary: progressSummary },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof ReadingWeeks>

export default meta
type Story = StoryObj<typeof meta>

/** In the Continue hero, which is where Home puts it: a right-hand column when wide, a row under the actions otherwise. */
export const InTheHero: Story = {
  args: { hosted: true },
  render: (args) => <ContinueHero items={continueReading} glance={<ReadingWeeks {...args} />} />,
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(within(glance).getByText('Read today to keep it going')).toBeVisible()
    await expect(within(glance).getByLabelText('Current streak: 6 days')).toBeVisible()
    const { progress, target } = progressSummary.goals[0]
    const fill = glance.querySelector<HTMLElement>('.reading-weeks-goal .progress-bar-fill')
    await expect(parseFloat(fill?.style.width ?? '')).toBeCloseTo((progress / target) * 100, 3)
  },
}

export const ReadToday: Story = {
  args: { days: history(true), hosted: true },
  render: (args) => <ContinueHero items={continueReading} glance={<ReadingWeeks {...args} />} />,
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(within(glance).getByText('Longest streak: 31 days')).toBeVisible()
  },
}

/** On a phone the heading is read but not shown, so the count line is the way to Stats. */
export const PhoneLinksToStats: Story = {
  args: { hosted: true },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  render: (args) => <ContinueHero items={continueReading} glance={<ReadingWeeks {...args} />} />,
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'This week' })
    const links = within(glance).getAllByRole('link')
    await expect(links).toHaveLength(1)
    await expect(links[0]).toHaveAttribute('href', '/stats?section=rhythm')
    await expect(links[0]).toBeVisible()
  },
}

/** A square opens its day beside the card. Escape gives the focus back to it. */
export const ADayOpens: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('region', { name: 'Last 5 weeks' })
    const square = canvasElement.querySelector<HTMLElement>(`[data-date="${localDay(2)}"]`)!
    await userEvent.click(square)
    const panel = await screen.findByRole('dialog', { name: 'Reading day' })
    await expect(await within(panel).findByRole('link', { name: 'Open this day' })).toHaveAttribute(
      'href',
      `/stats?section=rhythm&day=${localDay(2)}`,
    )
    await expect(square).toHaveAttribute('aria-expanded', 'true')
    await waitFor(() => expect(within(panel).getByRole('heading')).toHaveFocus())
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(square).toHaveFocus())
    await userEvent.keyboard('{ArrowUp}')
    await expect(canvasElement.querySelector(`[data-date="${localDay(9)}"]`)).toHaveFocus()
  },
}

/** On a phone the seven squares are one button, which opens the week. */
export const PhoneOpensTheWeek: Story = {
  args: { hosted: true },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^This week: read on/ }))
    const sheet = await screen.findByRole('dialog', { name: 'This week' })
    await waitFor(() => expect(sheet.querySelectorAll('.day-row')).toHaveLength(7))
  },
}

/** At its own slot, when the layout puts it away from the hero. */
export const OnItsOwn: Story = {
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(glance).not.toHaveAttribute('data-hosted')
    await expect(within(glance).getByText('Days read')).toBeVisible()
  },
}

export const NewReader: Story = {
  args: { days: [], summary: { ...progressSummary, currentStreak: 0, longestStreak: 0, goals: [] } },
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(within(glance).getByText('Read a chapter to start a streak')).toBeVisible()
    await expect(glance.querySelector('.progress-bar')).toBeNull()
  },
}

export const StreaksSwitchedOff: Story = {
  args: { summary: { ...progressSummary, showStreaks: false } },
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(within(glance).queryByLabelText(/Current streak/)).toBeNull()
    await expect(within(glance).queryByText('Read today to keep it going')).toBeNull()
  },
}

export const GoalMet: Story = {
  args: { summary: { ...progressSummary, goals: [{ id: 1, period: 'Week', metric: 'Minutes', target: 120, progress: 150 }] } },
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(within(glance).getByText('120 minutes', { exact: false })).toBeVisible()
    // Reached is a check beside the number; the bar stays your accent.
    await expect(glance.querySelector('.reading-weeks-done')).toBeVisible()
    await expect(glance.querySelector('.progress-bar')).toHaveAttribute('data-kind', 'read')
  },
}

/** A month goal does not fit a five-week window, so the card leaves it to Stats. */
export const OnlyAMonthGoal: Story = {
  args: { summary: { ...progressSummary, goals: [{ id: 1, period: 'Month', metric: 'Chapters', target: 120, progress: 80 }] } },
  play: async ({ canvas }) => {
    const glance = await canvas.findByRole('region', { name: 'Last 5 weeks' })
    await expect(glance.querySelector('.progress-bar')).toBeNull()
  },
}
