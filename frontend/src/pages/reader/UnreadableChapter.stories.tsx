import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { sitting } from '../../../.storybook/mocks/home'
import { ApiError } from '../../api/client'
import type { UnreadableChapterInfo } from '../../api/reader'
import { getSitting, leftIn, resetSitting } from '../../lib/sitting'
import { UnreadableChapter } from './UnreadableChapter'

const info: UnreadableChapterInfo = {
  seriesId: 1,
  seriesTitle: 'Glass Harbour',
  seriesCoverUrl: null,
  label: 'Ch.62',
  hasFile: false,
  nextChapterId: 74,
  nextChapterLabel: 'Ch.74',
}
const refusal = (payload: object) => new ApiError(404, 'Not readable', 'error.reader.chapterNotReadable', false, null, payload)

const meta = {
  component: UnreadableChapter,
  tags: ['ai-generated'],
} satisfies Meta<typeof UnreadableChapter>

export default meta
type Story = StoryObj<typeof meta>

export const NoFile: Story = {
  args: { error: refusal(info) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Ch. 62 has no file here' })).toBeVisible()
    await expect(canvas.getByRole('link', { name: 'Back to series' })).toHaveAttribute('href', '/series/1')
    await expect(canvas.getByRole('link', { name: 'Read Ch. 74' })).toHaveAttribute('href', '/read/74')
  },
}

export const FileGone: Story = {
  args: { error: refusal({ ...info, hasFile: true, nextChapterId: null, nextChapterLabel: null }) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: "Ch. 62 can't be opened" })).toBeVisible()
    await expect(canvas.queryByRole('link', { name: /^Read / })).toBeNull()
  },
}

/** An id that does not exist, or one the reader may not see: the page says nothing more. */
export const Unknown: Story = {
  args: { error: refusal({}) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'Back to library' })).toBeVisible()
  },
}

/** In a sitting the list goes on without it, with the next series. */
export const InASitting: Story = {
  args: { error: refusal({ ...info, hasFile: true }) },
  parameters: { router: { path: '/read/:chapterId', initialEntries: ['/read/1132'] } },
  beforeEach: () => {
    resetSitting(sitting())
    return () => resetSitting()
  },
  play: async ({ canvas }) => {
    const next = sitting().series[1]
    await expect(await canvas.findByRole('link', { name: 'Go on with the next series' })).toHaveAttribute('href', `/read/${next.chapters[0].id}`)
    await expect(leftIn(getSitting().sitting).map((s) => s.id)).not.toContain(sitting().series[0].id)
  },
}
