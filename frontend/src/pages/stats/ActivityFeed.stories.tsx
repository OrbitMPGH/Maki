import { activityFor, feedAdded, longFeed } from '@sb/mocks/insights'
import { clickBtn, expect, noRole, roleCount, seeRole, seeText, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { ActivityFeed } from './ActivityFeed'

const rich = activityFor('2026-09-20', '2026-10-19', 'rich')
const meta = { component: ActivityFeed, tags: ['ai-generated'], parameters: { layout: 'padded' }, decorators: [withMaxWidth(720)], args: { stats: rich } } satisfies Meta<typeof ActivityFeed>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas }) => {
    await roleCount(canvas, 'link', 'Iron Petal Academy', 1)
    await seeText(canvas, /re-added 1×/)
    await noRole(canvas, 'button', /Show all/)
  },
}
export const LongFeed: Story = {
  args: { stats: longFeed }, play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Show all 30'); await seeRole(canvas, 'button', 'Show less') },
}
export const OnlyAdditions: Story = { args: { stats: { ...rich, finished: [], removed: [], dropped: [], added: feedAdded.slice(0, 2) } } }
export const Nothing: Story = {
  args: { stats: { ...rich, finished: [], added: [], removed: [], dropped: [] } },
  play: async ({ canvasElement }) => { await expect(canvasElement.querySelector('.mantine-Paper-root')).toBeNull() },
}
