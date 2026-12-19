import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { recentlyAdded } from '../../../.storybook/mocks/home'
import { noRole } from '../../../.storybook/storyHelpers'
import { RecentlyAddedRail } from './RecentlyAddedRail'

const meta = {
  component: RecentlyAddedRail, tags: ['ai-generated'], args: { items: recentlyAdded }, parameters: { layout: 'padded' },
} satisfies Meta<typeof RecentlyAddedRail>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    const withRead = recentlyAdded.filter((i) => i.readChapterId != null).length
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Read next chapter: / })).toHaveLength(withRead))
  },
}
export const SingleItem: Story = { args: { items: recentlyAdded.slice(0, 1) } }
export const AllRead: Story = {
  args: { items: recentlyAdded.map((i) => ({ ...i, readChapterId: null })) },
  play: async ({ canvas }) => { await noRole(canvas, 'button', /^Read next chapter: /) },
}
