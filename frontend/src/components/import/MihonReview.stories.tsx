import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { metadataHit } from '../../../.storybook/mocks/operations/common'
import type { MihonParsedManga } from '../../api/mihonImport'
import { MihonReview } from './MihonReview'
import type { MihonRow } from './mihonRows'

const manga = (index: number, title: string): MihonParsedManga => ({
  index,
  title,
  author: null,
  categories: ['Reading'],
  aniListId: 1000 + index,
  malId: null,
  kitsuId: null,
  mangaBakaId: null,
  mangaUpdatesId: null,
  readNumbers: [1, 2, 3],
  trackerLastRead: null,
  chapterCount: 12,
  readCount: 3,
})

const matched = (index: number, title: string): MihonRow => ({
  manga: manga(index, title),
  result: {
    index,
    status: 'matched',
    matchedBy: 'anilist',
    match: metadataHit(`mb-${index}`, title, 2021),
    candidates: [],
    library: 'none',
    seriesId: null,
  },
})

const rows = [matched(0, 'Moth Orchard'), matched(1, 'Starlit Ferry')]

const meta = {
  component: MihonReview,
  tags: ['ai-generated'],
  args: {
    parsed: { manga: rows.map((r) => r.manga), skippedNonLibrary: 0, categoryCount: 1 },
    rows,
    onStart: fn(),
  },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof MihonReview>

export default meta
type Story = StoryObj<typeof meta>

export const AllMatched: Story = {
  play: async ({ canvas }) => {
    // Once as the backup names it, once as the match.
    await expect(await canvas.findAllByText('Moth Orchard')).toHaveLength(2)
  },
}

/** A filter with no rows says so instead of leaving a gap under the chips. */
export const FilterWithNoRows: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Not found (0)' }))
    await expect(await canvas.findByText('Nothing matches this filter')).toBeVisible()
    await expect(canvas.queryByRole('table')).toBeNull()
  },
}
