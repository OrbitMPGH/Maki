import { expect, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { continueReading, notStarted } from '@sb/mocks/home'
import { ContinueRail } from './ContinueRail'

const meta = { component: ContinueRail, tags: ['ai-generated'], args: { items: continueReading }, parameters: { layout: 'padded' } } satisfies Meta<typeof ContinueRail>
export default meta
type Story = StoryObj<typeof meta>
export const Continue: Story = {
  play: async ({ canvas }) => { await wf(() => expect(canvas.getAllByRole('button', { name: /more options for/i })).toHaveLength(continueReading.length)) },
}
export const BetweenChapters: Story = { args: { items: notStarted } }
