import { cover } from '@sb/mocks/api'
import { withBox, type Meta, type StoryObj } from '@sb/storyHelpers'
import { HeroBackdrop } from './HeroBackdrop'

const meta = { component: HeroBackdrop, tags: ['ai-generated'], args: { coverUrl: cover(1) }, decorators: [withBox({ position: 'relative', height: 280, overflow: 'hidden' })] } satisfies Meta<typeof HeroBackdrop>
export default meta
type Story = StoryObj<typeof meta>
export const WithCover: Story = {}
export const NoCover: Story = { args: { coverUrl: null } }
