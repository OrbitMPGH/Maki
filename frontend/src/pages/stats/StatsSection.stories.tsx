import type { Meta, StoryObj } from '@storybook/react-vite'
import { IconBook2, IconBooks } from '../../lib/icons'
import { rolePlay, textPlay } from '../../../.storybook/storyHelpers'
import { Panel } from '../../components/ui/Panel'
import { StatsInsight, StatsSection } from './StatsSection'

const meta = {
  component: StatsSection, tags: ['ai-generated'], parameters: { layout: 'padded' },
  args: { sectionKey: 'reading', icon: IconBook2, title: 'Reading', children: <Panel p="md">Panels sit here.</Panel> },
  decorators: [(Story) => <div className="stats-layout"><Story /></div>],
} satisfies Meta<typeof StatsSection>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: rolePlay('region', 'Reading') }
export const WithInsight: Story = {
  args: { insight: <StatsInsight><em>128 chapters</em> across <em>21 reading days</em><span className="stats-insight-dim">, most of it after 9 PM</span>.</StatsInsight> },
}
export const WithScope: Story = { args: { sectionKey: 'library', icon: IconBooks, title: 'Library', scope: 'Whole library' }, play: textPlay('Whole library') }
