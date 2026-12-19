import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { textPlay } from '../../../../.storybook/storyHelpers'
import { Panel } from '../../../components/ui/Panel'
import { SplitBar } from './SplitBar'

const meta = {
  component: SplitBar, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <Panel p="md" style={{ maxWidth: 420 }}><Story /></Panel>],
  args: { items: [{ key: 'manga', label: 'Manga', value: 312 }, { key: 'manhwa', label: 'Manhwa', value: 148 }, { key: 'manhua', label: 'Manhua', value: 37 }] },
} satisfies Meta<typeof SplitBar>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('63%') }
export const FoldsIntoOther: Story = {
  args: {
    items: (['Fantasy', 'Action', 'Romance', 'Slice of Life', 'Drama', 'Comedy', 'Horror'] as const).map((label, i) => ({
      key: String.fromCharCode(97 + i), label, value: [41, 33, 27, 22, 18, 15, 4][i],
    })),
  },
  play: textPlay('Other'),
}
export const SingleCategory: Story = { args: { items: [{ key: 'manga', label: 'Manga', value: 98 }] } }
export const AllZero: Story = {
  args: { items: [{ key: 'manga', label: 'Manga', value: 0 }] },
  play: async ({ canvasElement }) => { await expect(canvasElement.querySelector('.stats-split')).toBeNull() },
}
