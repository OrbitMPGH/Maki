import type { Meta, StoryObj } from '@storybook/react-vite'
import { cover } from '../../../.storybook/mocks/api'
import { withBox } from '../../../.storybook/storyHelpers'
import { HeroBackdrop } from './HeroBackdrop'

const meta = { component: HeroBackdrop, tags: ['ai-generated'], args: { coverUrl: cover(1) }, decorators: [withBox({ position: 'relative', height: 280, overflow: 'hidden' })] } satisfies Meta<typeof HeroBackdrop>
export default meta
type Story = StoryObj<typeof meta>

export const WithCover: Story = {}
export const NoCover: Story = { args: { coverUrl: null } }
