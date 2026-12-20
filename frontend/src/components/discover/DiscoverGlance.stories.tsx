import { detailFor } from '@sb/mocks/discover'
import { called, clickRole, fn, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { DiscoverGlance } from './DiscoverGlance'

const meta = { component: DiscoverGlance, tags: ['ai-generated'], args: { detail: detailFor('30000'), onNavigate: fn() }, decorators: [withMaxWidth(320)], parameters: { layout: 'padded' } } satisfies Meta<typeof DiscoverGlance>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => { await clickRole(canvas, userEvent, 'link', 'Mio Tachibana'); await called(args.onNavigate) },
}
export const Completed: Story = { args: { detail: detailFor('30006') } }
export const ArtistAndStudios: Story = { args: { detail: detailFor('30002') } }
export const SparseRecord: Story = { args: { detail: detailFor('30014') } }
