import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { genreRails } from '../../../.storybook/mocks/discover'
import { calledWith, clickBtn } from '../../../.storybook/storyHelpers'
import { DiscoverGenreWall } from './DiscoverGenreWall'

const meta = {
  component: DiscoverGenreWall, tags: ['ai-generated'], args: { rails: genreRails, onOpen: fn() }, parameters: { layout: 'padded' },
} satisfies Meta<typeof DiscoverGenreWall>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /Fantasy/)
    await calledWith(args.onOpen, expect.objectContaining({ genre: 'Fantasy' }))
  },
}
export const FewGenres: Story = { args: { rails: genreRails.slice(0, 3) } }
export const NoCovers: Story = { args: { rails: genreRails.slice(0, 4).map((r) => ({ ...r, items: r.items.map((i) => ({ ...i, thumbUrl: null })) })) } }
export const Empty: Story = { args: { rails: [] } }
export const Loading: Story = {
  args: { rails: undefined },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.discover-genre-wall .mantine-Skeleton-root')).toHaveLength(8))
    await expect(canvasElement.querySelector('.discover-genre-tile')).toBeNull()
  },
}
