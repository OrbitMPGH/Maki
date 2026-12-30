import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { chapters, makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import { catchUpSeries, sitting } from '../../../.storybook/mocks/home'
import type { ReaderEnding } from '../../api/reader'
import { getSitting, resetSitting } from '../../lib/sitting'
import ChapterEnd from './ChapterEnd'

const [first, second, third] = catchUpSeries

/** The last chapter the sitting holds of its first series, which has more. */
const lastOfFirst = makeManifest({ ...chapters[1132], chapterId: 1133, label: 'Ch.133', number: 133, nextChapterId: 1134, nextChapterLabel: 'Ch.134', nextChapterNumber: 134 })
const ending = (over: Partial<ReaderEnding> = {}): ReaderEnding => ({
  nextChapterId: 1134,
  nextChapterLabel: 'Ch.134',
  nextChapterNumber: 134,
  seriesChapterCount: 142,
  seriesReadCount: 133,
  seriesWantedCount: 142,
  completed: true,
  finished: false,
  rating: null,
  provisionalRating: null,
  rateHintDismissed: false,
  leftOutToComplete: null,
  ...over,
})
const withEnding = (body: ReaderEnding) => [http.get(api('/reader/chapter/:id/ending'), () => HttpResponse.json(body))]

const meta = {
  title: 'Pages/reader/ChapterEnd in a sitting',
  component: ChapterEnd,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', msw: withEnding(ending()) },
  args: { manifest: lastOfFirst, readingCounted: true, rtl: true, onNext: fn(), onStay: fn(), onOpenNotes: fn() },
  beforeEach: () => {
    resetSitting(sitting({ done: [1132, 1133], current: 1133, seconds: 1080 }))
    return () => resetSitting()
  },
  decorators: [
    (Story) => (
      <div className="reader-root">
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ChapterEnd>

export default meta
type Story = StoryObj<typeof meta>

export const BetweenSeries: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Next in this sitting')).toBeVisible()
    await expect(canvas.getByText(second.seriesTitle)).toBeVisible()
    await expect(canvasElement.querySelectorAll('.reader-end-cover')).toHaveLength(1)
    await userEvent.click(canvas.getByRole('button', { name: new RegExp(`^Go on with ${first.seriesTitle}\\s*, Ch. 134$`) }))
    await expect(args.onNext).toHaveBeenLastCalledWith(1134)
    await userEvent.click(canvas.getByRole('button', { name: 'Turn the page' }))
    await expect(args.onNext).toHaveBeenLastCalledWith(6151)
  },
}

export const Skipping: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Skip' }))
    await expect(await canvas.findByText(third.seriesTitle)).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Skip' }))
    await expect(await canvas.findByText('That was the last one in this sitting')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: `Back to ${third.seriesTitle}` }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Turn the page' }))
    await expect(args.onNext).toHaveBeenLastCalledWith(9019)
    // Passing over is taken back until a chapter opens.
    await expect(getSitting().sitting?.series).toHaveLength(3)
  },
}

export const SeriesFinishedOnTheWay: Story = {
  args: { manifest: makeManifest({ ...lastOfFirst, nextChapterId: null, nextChapterLabel: null, nextChapterNumber: null, finishesSeries: true }) },
  parameters: { msw: withEnding(ending({ nextChapterId: null, seriesReadCount: 142, finished: true })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('You finished the series')).toBeVisible()
    await expect(await canvas.findByText('Next in this sitting')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Go on with/ })).toBeNull()
  },
}

/** The sitting stopped before a missing chapter, so the way on in the series says so. */
export const TheSeriesGoesOnPastAGap: Story = {
  args: { manifest: makeManifest({ ...lastOfFirst, nextChapterId: 1136, nextChapterLabel: 'Ch.136', nextChapterNumber: 136 }) },
  parameters: { msw: withEnding(ending({ nextChapterId: 1136, nextChapterLabel: 'Ch.136', nextChapterNumber: 136 })) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(`Chapters 134 to 135 of ${first.seriesTitle} aren't downloaded.`)).toBeVisible()
  },
}

const allDone = { done: [1132, 1133, 6151, 9019], current: 9019, seconds: 2520 }

export const TheEnd: Story = {
  args: { manifest: makeManifest({ ...chapters[9019], chapterId: 9019 }) },
  beforeEach: () => {
    resetSitting(sitting(allDone))
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByText("You're caught up")).toBeVisible())
    await expect(canvas.getByText('4 chapters in 42 min')).toBeVisible()
    await expect(canvas.getByRole('link', { name: 'Home' })).toHaveAttribute('href', '/home')
  },
}

/** A list picked for half an hour ends without claiming that nothing is left. */
export const TheEndOfAPart: Story = {
  ...TheEnd,
  beforeEach: () => {
    resetSitting(sitting({ ...allDone, whole: false }))
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('That was the last one in this sitting')).toBeVisible()
  },
}

export const OnAPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Turn the page' })).toBeVisible()
  },
}
