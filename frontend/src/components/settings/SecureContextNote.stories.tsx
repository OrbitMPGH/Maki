import { roleAttr, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { SecureContextNote } from './SecureContextNote'

const meta = { component: SecureContextNote, tags: ['ai-generated'], decorators: [withMaxWidth(560)] } satisfies Meta<typeof SecureContextNote>

export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = { play: async ({ canvas }) => { await roleAttr(canvas, 'link', 'Reverse proxy setup', 'target', '_blank') } }
