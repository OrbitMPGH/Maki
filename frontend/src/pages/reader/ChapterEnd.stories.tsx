import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getJson, postJson, putJson } from '../../../.storybook/mocks/api'
import { chapters, makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import { downloadingItem, queuedItems, queuePage } from '../../../.storybook/mocks/operations/queue'
import { finishedOutlook, lateOutlook } from '../../../.storybook/mocks/operations/upcoming'
import { clickBtn, noRole, noText, phoneViewport, seeRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import type { ReaderEnding } from '../../api/reader'
import ChapterEnd from './ChapterEnd'
import { RatingCheckpointPrompt } from '../../components/series/RatingCheckpointPrompt'

const ending = (over: Partial<ReaderEnding> = {}): ReaderEnding => ({
  nextChapterId: null, nextChapterLabel: null, nextChapterNumber: null,
  seriesChapterCount: 96, seriesReadCount: 95, seriesWantedCount: 96,
  completed: false, finished: false, rating: null, provisionalRating: null,
  rateHintDismissed: false, leftOutToComplete: null, ...over,
})

const withEnding = (over: Partial<ReaderEnding> = {}) => getJson('/reader/chapter/:id/ending', ending(over))
const finalChapter = makeManifest({ ...chapters[2096], finishesSeries: true })

const meta = {
  component: ChapterEnd,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { manifest: chapters[1132], readingCounted: true, rtl: true, onNext: fn(), onStay: fn(), onOpenNotes: fn() },
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof ChapterEnd>

export default meta
type Story = StoryObj<typeof meta>
type EndProps = Partial<ComponentProps<typeof ChapterEnd>>

const end = (args: EndProps, play?: Story['play'], msw?: HttpHandler[]): Story => ({
  args,
  ...(msw ? { parameters: { msw } } : {}),
  ...(play ? { play } : {}),
})

const finished = (over: Partial<ReaderEnding>, play: Story['play'], extraMsw: HttpHandler[] = [], args: EndProps = {}) =>
  end({ manifest: finalChapter, ...args }, play, [withEnding(over), ...extraMsw])

const keptChaptersRead = [
  withEnding({ seriesChapterCount: 96, seriesReadCount: 96, seriesWantedCount: 96, completed: true, leftOutToComplete: 3 }),
  getJson('/series/:id/outlook', finishedOutlook),
  putJson('/series/:id/reading-status', { readingStatus: 'Completed' }),
]

export const NextChapterAvailable: Story = {
  play: async ({ args, canvas: c, userEvent: u }) => {
    await waitFor(() => expect(c.getByRole('heading', { name: 'Chapter 132' })).toHaveFocus())
    await seeText(c, '132 of 142 read')
    await clickBtn(c, u, /Read Chapter 133/)
    await expect(args.onNext).toHaveBeenCalledOnce()
    await clickBtn(c, u, 'Stay here')
    await expect(args.onStay).toHaveBeenCalledOnce()
  },
}

export const CaughtUpRatingPrompt: Story = end(
  { ratingPrompt: <RatingCheckpointPrompt checkpoint="caughtUp" soFar={7} onRate={fn()} onDismiss={fn()} /> },
  async ({ canvas: c }) => { await seeText(c, "You're caught up. How is it so far?"); await seeRole(c, 'button', 'Still a 7') },
)

export const LeftToRightHint: Story = end({ rtl: false }, textPlay(/→ or Space opens it/))

export const SkipsOneChapter: Story = end(
  { manifest: makeManifest({ ...chapters[1132], number: 19, nextChapterNumber: 21, nextChapterLabel: 'Chapter 21' }) },
  textPlay("Chapter 20 isn't downloaded, so this skips it."),
)

export const SkipsSeveralChapters: Story = end({ manifest: chapters[6019] }, textPlay("Chapters 20 to 21 aren't downloaded, so this skips them."))
export const ReadingNotCounted: Story = end({ readingCounted: false }, textPlay('131 of 142 read'))

export const MoreChaptersWanted: Story = end({ manifest: chapters[1142] }, async ({ canvas: c }) => {
  await seeText(c, "You're caught up", '8 more chapters are wanted. They show up here once they download.')
  await seeRole(c, 'link', 'Back to series')
})

export const EveryChapterRead: Story = end({ manifest: chapters[2096] }, textPlay("You're caught up"))

export const EveryKeptChapterReadAsksIfDone: Story = end(
  { manifest: chapters[2096] },
  async ({ canvas: c }) => {
    await seeText(c, "You've read every chapter you kept. 3 chapters were left out. Done with this series?")
    await seeRole(c, 'button', 'Not yet')
  },
  keptChaptersRead,
)

export const MarkCompletedFromTheEndScreen: Story = end(
  { manifest: chapters[2096] },
  async ({ canvas: c, userEvent: u }) => { await clickBtn(c, u, 'Mark completed'); await waitFor(() => noRole(c, 'button', 'Mark completed')) },
  keptChaptersRead,
)

export const EarlierChaptersStillUnread: Story = end(
  { manifest: makeManifest({ ...chapters[1142], seriesId: 3, seriesTitle: 'Iron Petal Academy', seriesChapterCount: 88, seriesReadCount: 40, seriesWantedCount: 88 }) },
  textPlay('Last chapter on disk', '47 earlier chapters are still unread.'),
)

export const OneMoreWanted: Story = end(
  { manifest: makeManifest({ ...chapters[1142], seriesWantedCount: 143 }) },
  textPlay('1 more chapter is wanted. It shows up here once it downloads.'),
)

export const NoCover: Story = end({ manifest: makeManifest({ ...chapters[1132], seriesCoverUrl: null }) })
export const Mobile: Story = phoneViewport

export const SharedNotesOnTheChapter: Story = {
  play: async ({ args, canvas: c, userEvent: u }) => {
    await seeText(c, /The last line reads differently/, /Best fight so far/)
    await clickBtn(c, u, 'See all 2 notes')
    await waitFor(() => expect(args.onOpenNotes).toHaveBeenCalledOnce())
  },
}

export const NoNotesInvitesTheFirst: Story = end({ manifest: chapters[1142] }, async ({ args, canvas: c, userEvent: u }) => {
  await clickBtn(c, u, 'Add a note')
  await waitFor(() => expect(args.onOpenNotes).toHaveBeenCalledOnce())
})

export const FinishedAsksForTheFinalRating: Story = finished({}, async ({ canvas: c }) => {
  await seeText(c, 'You finished the series', "You've finished this. How was it?")
  await noText(c, /About .* left in the series/)
})

export const FinishedKeepsTheSoFarScore: Story = finished(
  { provisionalRating: 8 },
  async ({ canvas: c, userEvent: u }) => {
    await seeText(c, 'You had this at 8 so far. Keep it?')
    await clickBtn(c, u, 'Keep 8')
    await seeText(c, 'Rated 8/10')
  },
  [postJson('/series/:id/rating/finalize', { rating: 8, provisionalRating: null })],
)

export const FinishedAlreadyRated: Story = finished({ rating: 9 }, async ({ canvas: c }) => {
  await seeText(c, 'You finished the series')
  await waitFor(() => noText(c, "You've finished this. How was it?"))
})

export const FinishedBeforeTheWriteLands: Story = finished(
  { completed: true, finished: true, seriesReadCount: 96 },
  textPlay('96 of 96 read', "You've finished this. How was it?"),
  [],
  { readingCounted: true },
)

export const FinishedIncognitoAsksNothing: Story = finished(
  { seriesReadCount: 96 },
  async ({ canvas: c }) => { await seeText(c, "You're caught up"); await noText(c, 'You finished the series') },
  [],
  { readingCounted: false },
)

export const TimeLeftInTheSeries: Story = end(
  { manifest: makeManifest({ ...chapters[1132], readingPace: { chapterSeconds: 480, style: 'paged', totalChapters: 150 } }) },
  textPlay('About 2h 24m left in the series'),
)

export const CaughtUpWithReleaseOutlook: Story = end(
  { manifest: makeManifest({ ...chapters[1142], seriesWantedCount: 142 }) },
  textPlay("You're caught up", /The next chapter usually comes in 3 to 5 days/, /High confidence/),
)

export const CaughtUpButLate: Story = end(
  { manifest: makeManifest({ ...chapters[1142], seriesWantedCount: 142 }) },
  textPlay('The next chapter is later than usual'),
  [getJson('/series/:id/outlook', lateOutlook)],
)

export const NextChapterFinishesDownloading: Story = end(
  { manifest: chapters[1142] },
  async ({ args, canvas: c, userEvent: u }) => { await clickBtn(c, u, /Read Chapter 143/); await expect(args.onNext).toHaveBeenCalledWith(1143) },
  [withEnding({ nextChapterId: 1143, nextChapterLabel: 'Chapter 143', nextChapterNumber: 143, seriesChapterCount: 143, seriesReadCount: 141, seriesWantedCount: 150 })],
)

export const NextChapterIsDownloading: Story = end(
  { manifest: chapters[1142] },
  async ({ canvas: c }) => { await seeText(c, "You're caught up", /Downloading Ch. 143, 64%./, /1 more is queued\./); await noText(c, /more chapters are wanted/) },
  [getJson('/queue', queuePage([downloadingItem, queuedItems[0]]))],
)

export const NextChaptersAreQueued: Story = end(
  { manifest: chapters[1142] },
  textPlay('2 chapters are queued to download.'),
  [getJson('/queue', queuePage([queuedItems[0], queuedItems[1]].map((q) => ({ ...q, seriesId: 1 }))))],
)
