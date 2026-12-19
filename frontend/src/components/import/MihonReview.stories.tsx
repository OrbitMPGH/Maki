import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import { metadataHit } from '../../../.storybook/mocks/operations/common'
import { clickBtn, noRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { MihonReview } from './MihonReview'
import type { MihonRow } from './mihonRows'

const matched = (index: number, title: string): MihonRow => ({
  manga: {
    index, title, author: null, categories: ['Reading'], aniListId: 1000 + index, malId: null,
    kitsuId: null, mangaBakaId: null, readNumbers: [1, 2, 3], trackerLastRead: null, chapterCount: 12, readCount: 3,
  },
  result: { index, status: 'matched', matchedBy: 'anilist', match: metadataHit(`mb-${index}`, title, 2021), candidates: [], library: 'none', seriesId: null },
})
const rows = [matched(0, 'Moth Orchard'), matched(1, 'Starlit Ferry')]
const meta = {
  component: MihonReview, tags: ['ai-generated'], parameters: { layout: 'padded' },
  args: { parsed: { manga: rows.map((r) => r.manga), skippedNonLibrary: 0, categoryCount: 1 }, rows, onStart: fn() },
} satisfies Meta<typeof MihonReview>
export default meta
type Story = StoryObj<typeof meta>

export const AllMatched: Story = { play: textPlay('Moth Orchard') }
export const FilterWithNoRows: Story = {
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Not found (0)'); await seeText(canvas, 'Nothing matches this filter'); await noRole(canvas, 'table') },
}
