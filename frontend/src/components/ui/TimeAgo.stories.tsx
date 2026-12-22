import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { TimeAgo } from './TimeAgo'

const meta = {
  component: TimeAgo,
  tags: ['ai-generated'],
} satisfies Meta<typeof TimeAgo>

export default meta
type Story = StoryObj<typeof meta>

const ago = (ms: number) => new Date(Date.now() - ms).toISOString()

export const Minutes: Story = {
  args: { value: ago(3 * 60 * 1000) },
  play: async ({ canvas }) => {
    const el = await canvas.findByText(/3.*m.*ago|3 min/i)
    await expect(el.tagName).toBe('TIME')
  },
}

const yesterdayNoon = () => {
  const day = new Date()
  day.setDate(day.getDate() - 1)
  day.setHours(12, 0, 0, 0)
  return day.toISOString()
}

/** The previous calendar date, whatever the hour now. */
export const Yesterday: Story = {
  args: { value: yesterdayNoon() },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/yesterday/i)).toBeVisible()
  },
}

export const OlderThanAWeek: Story = {
  args: { value: ago(20 * 24 * 60 * 60 * 1000) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('time')).toBeVisible()
  },
}

export const Missing: Story = {
  args: { value: null },
}

/** A custom tip (Health's "Failed at ...") is also what a screen reader hears. */
export const CustomTip: Story = {
  args: { value: ago(3 * 60 * 1000), tip: 'Failed at 9 Dec 2026, 14:02' },
  play: async ({ canvas }) => {
    const el = await canvas.findByRole('time')
    await expect(el).toHaveAttribute('data-tip', 'Failed at 9 Dec 2026, 14:02')
    await expect(el).toHaveTextContent('Failed at 9 Dec 2026, 14:02')
  },
}
