import type { Meta, StoryObj } from '@storybook/react-vite'
import { sourceReliability, sourceUsage } from '../../../.storybook/mocks/insights'
import { noRole, seeRoles, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { Panel } from '../../components/ui/Panel'
import { SourceReliability } from './SourceReliability'

const meta = {
  component: SourceReliability, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <Panel p="md"><Story /></Panel>], args: { sources: sourceUsage, reliability: sourceReliability },
} satisfies Meta<typeof SourceReliability>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => { await seeRoles(canvas, 'columnheader', /^Success ?30 days$/, /^Median wait ?30 days$/); await seeText(canvas, 'MangaDex', 'Torrent') },
}
export const NoRecentDownloads: Story = {
  args: { reliability: [] },
  play: async ({ canvas }) => {
    await seeText(canvas, 'MangaDex')
    await noRole(canvas, 'columnheader', /^Success ?30 days$/)
    await noRole(canvas, 'columnheader', /^Median wait ?30 days$/)
  },
}
export const NothingDownloaded: Story = { args: { sources: [], reliability: [] }, play: textPlay('Nothing downloaded yet.') }
