import type { Meta, StoryObj } from '@storybook/react-vite'
import { detailFor } from '../../../.storybook/mocks/discover'
import { textPlay, withMaxWidth } from '../../../.storybook/storyHelpers'
import { DiscoverTags } from './DiscoverTags'

const meta = {
  component: DiscoverTags, tags: ['ai-generated'], args: { tags: detailFor('30000').tags },
  decorators: [withMaxWidth(640)], parameters: { layout: 'padded' },
} satisfies Meta<typeof DiscoverTags>
export default meta
type Story = StoryObj<typeof meta>

const crowd = Array.from({ length: 26 }, (_, i) => ({ name: `Incidental theme ${i + 1}`, weight: 'incidental', description: null, isSpoiler: i % 9 === 0 }))

export const Default: Story = { play: textPlay('Travel') }
export const ManyTags: Story = { args: { tags: [...detailFor('30000').tags, ...crowd] } }
export const OnlySpoilers: Story = {
  args: {
    tags: [
      { name: 'Unreliable Narrator', weight: 'core', description: 'The viewpoint character gets key facts wrong.', isSpoiler: true },
      { name: 'Betrayal', weight: 'defining', description: null, isSpoiler: true },
    ],
  },
}
