import type { Meta, StoryObj } from '@storybook/react-vite'
import { insightsFor } from '../../../../.storybook/mocks/insights'
import { textPlay } from '../../../../.storybook/storyHelpers'
import { Panel } from '../../../components/ui/Panel'
import { LeanBars } from './LeanBars'

const meta = {
  component: LeanBars, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <Panel p="md" style={{ maxWidth: 560 }}><Story /></Panel>],
  args: { items: insightsFor('2026-09-20', '2026-10-19', 'rich').taste.lean },
} satisfies Meta<typeof LeanBars>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('+13 pt', '−8 pt') }
export const TopThree: Story = { args: { max: 3 } }
export const NoLeanAtAll: Story = { args: { items: [{ name: 'Fantasy', readShare: 0.2, libraryShare: 0.2 }] }, play: textPlay('0 pt') }
