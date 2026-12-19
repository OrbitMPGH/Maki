import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { rolePlay, textPlay } from '../../../.storybook/storyHelpers'
import { TimeAgo } from './TimeAgo'

const ago = (min: number) => new Date(Date.now() - min * 60_000).toISOString()
const yesterdayNoon = () => { const d = new Date(); d.setDate(d.getDate() - 1); d.setHours(12, 0, 0, 0); return d.toISOString() }

const meta = { component: TimeAgo, tags: ['ai-generated'] } satisfies Meta<typeof TimeAgo>
export default meta
type Story = StoryObj<typeof meta>

export const Minutes: Story = { args: { value: ago(3) }, play: async ({ canvas }) => { await expect((await canvas.findByText(/3.*m.*ago|3 min/i)).tagName).toBe('TIME') } }
export const Yesterday: Story = { args: { value: yesterdayNoon() }, play: textPlay(/yesterday/i) }
export const OlderThanAWeek: Story = { args: { value: ago(20 * 24 * 60) }, play: rolePlay('time') }
export const Missing: Story = { args: { value: null } }
export const CustomTip: Story = {
  args: { value: ago(3), tip: 'Failed at 9 Dec 2026, 14:02' },
  play: async ({ canvas }) => {
    const el = await canvas.findByRole('time')
    await expect(el).toHaveAttribute('data-tip', 'Failed at 9 Dec 2026, 14:02')
    await expect(el).toHaveTextContent('Failed at 9 Dec 2026, 14:02')
  },
}
