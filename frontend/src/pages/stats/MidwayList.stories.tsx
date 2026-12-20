import { cover, daysAgo } from '@sb/mocks/api'
import { seriesById } from '@sb/mocks/shared'
import { textPlay, type Meta, type StoryObj } from '@sb/storyHelpers'
import { Panel } from '@/components/ui/Panel'
import { MidwayList } from './MidwayList'

const item = (id: number, read: number, held: number, etaSeconds: number | null) => ({ seriesId: id, title: seriesById(id).title, coverUrl: cover(id), read, held, etaSeconds, lastReadAt: daysAgo(id) })
const meta = {
  component: MidwayList, tags: ['ai-generated'], parameters: { layout: 'padded' }, decorators: [(Story) => <Panel p="md" style={{ maxWidth: 460 }}><Story /></Panel>],
  args: { emptyText: 'Nothing sits half read right now.', items: [item(3, 40, 88, 20_160), item(6, 150, 203, 22_260), item(11, 20, 57, null), item(7, 12, 120, 45_360)] },
} satisfies Meta<typeof MidwayList>
export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {}
export const NoEstimate: Story = { args: { items: [item(11, 20, 57, null), item(7, 12, 120, null)] } }
export const Empty: Story = { args: { items: [] }, play: textPlay('Nothing sits half read right now.') }
