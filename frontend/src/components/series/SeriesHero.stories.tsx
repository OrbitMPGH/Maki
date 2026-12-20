import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { Button, Tabs } from '@mantine/core'
import { getHang, getJson } from '../../../.storybook/mocks/api'
import { seriesDto, seriesMsw } from '../../../.storybook/mocks/series'
import { chaptersFor } from '../../../.storybook/mocks/series/fixtures'
import { bodyOf, calledTimes, calledWith, clickBtn, clickRole, noRole, noText, openDialog, route, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { SeriesHero, SeriesHeroSkeleton } from './SeriesHero'

const RATE = 'Rate from 1 to 10'
const COUNTS = 'How these chapter counts add up'
const chapterMsw = (shape: Parameters<typeof chaptersFor>[1]) => ({ msw: seriesMsw(getJson('/chapter', chaptersFor(1, shape))) })
const meta = {
  component: SeriesHero,
  tags: ['ai-generated'],
  args: {
    series: seriesDto(1), onRate: fn(), onFinalize: fn(), actions: <Button>Continue reading</Button>,
    tabs: <Tabs.List><Tabs.Tab value="details">Details</Tabs.Tab><Tabs.Tab value="chapters">Chapters</Tabs.Tab><Tabs.Tab value="files">Files</Tabs.Tab></Tabs.List>,
  },
  parameters: { layout: 'fullscreen', ...route('/series/1'), msw: seriesMsw() },
  decorators: [(Story) => <Tabs defaultValue="details" variant="unstyled" classNames={{ list: 'series-tabs', tab: 'series-tab' }}><Story /></Tabs>],
} satisfies Meta<typeof SeriesHero>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const hero = (id: number, patch?: Parameters<typeof seriesDto>[1], extra: Partial<Story> = {}): Story => ({ ...extra, args: { series: seriesDto(id, patch), ...extra.args } })
const quickRate = (run: (dashes: HTMLElement, ctx: PlayCtx) => Promise<void>): Story => ({
  args: { series: seriesDto(3, { rating: 7 }) }, play: async (ctx) => run(await ctx.canvas.findByRole('button', { name: RATE }), ctx),
})
const focusGood7 = async (dashes: HTMLElement, { canvas, userEvent }: PlayCtx) => {
  dashes.focus()
  await userEvent.keyboard('{ArrowRight}')
  await waitFor(() => expect(canvas.getByRole('button', { name: 'Good 7' })).toHaveFocus())
}
export const Ongoing: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: /Lanterns Over Kasumi/ })).toBeVisible()
    await seeRole(canvas, 'tab', 'Chapters')
  },
}
export const ReadingStatus = hero(1, { readingStatus: 'OnHold', readingStatusAuto: true }, {
  args: { onSetReadingStatus: fn() },
  play: async ({ canvas, canvasElement, args, userEvent }) => {
    await userEvent.click(await seeRole(canvas, 'button', 'Reading status: On hold, set automatically'))
    const body = bodyOf(canvasElement)
    await seeText(body, 'Set automatically')
    await clickRole(body, userEvent, 'menuitem', 'Dropped')
    await calledWith(args.onSetReadingStatus, 'Dropped')
  },
})
export const Completed = hero(2)
export const Rated = hero(3, { rating: 8 })
export const RatedSoFar = hero(3, { rating: null, provisionalRating: 7, provisionalAtChapter: 34, readChapterCount: 34 }, {
  play: async ({ canvas, args, userEvent }) => {
    await seeRole(canvas, 'button', 'Your rating: Good 7 so far')
    await clickBtn(canvas, userEvent, 'Make this my rating')
    await calledTimes(args.onFinalize, 1)
  },
})
export const QuickRate = quickRate(async (dashes, { canvas, args, userEvent }) => {
  await userEvent.click(dashes)
  await clickBtn(within(await canvas.findByRole('group', { name: RATE })), userEvent, 'Excellent 9')
  await calledWith(args.onRate, 9)
})
export const QuickRateByKeyboard = quickRate(async (dashes, ctx) => {
  await focusGood7(dashes, ctx)
  await ctx.userEvent.keyboard('{ArrowRight}{Enter}')
  await calledWith(ctx.args.onRate, 8)
  await waitFor(() => expect(ctx.canvas.getByRole('button', { name: RATE })).toHaveFocus())
})
export const QuickRateEscapeAndReopen = quickRate(async (dashes, ctx) => {
  await focusGood7(dashes, ctx)
  await ctx.userEvent.keyboard('{Escape}')
  await waitFor(() => expect(dashes).toHaveFocus())
  await ctx.userEvent.keyboard('{ArrowLeft}')
  const seven = await ctx.canvas.findByRole('button', { name: 'Good 7' })
  await waitFor(() => expect(seven).toHaveFocus())
  await waitFor(() => expect(getComputedStyle(seven).transform).toBe('none'))
})
export const QuickRateKeyboardThenHover = quickRate(async (dashes, ctx) => {
  await focusGood7(dashes, ctx)
  await ctx.userEvent.keyboard('{Enter}')
  await calledWith(ctx.args.onRate, 7)
  await ctx.userEvent.hover(dashes)
  await seeRole(ctx.canvas, 'group', RATE)
})
export const QuickRateTouchOpensPanel = quickRate(async (dashes, { canvas, canvasElement, userEvent }) => {
  await userEvent.pointer({ keys: '[TouchA]', target: dashes })
  await seeRole(bodyOf(canvasElement), 'button', 'Masterpiece')
  await noRole(canvas, 'group', RATE)
})
export const RatingHistory = hero(3, { rating: 9 }, {
  parameters: {
    msw: seriesMsw(getJson('/series/:id/rating-history', [
      { rating: 7, final: false, atChapter: 12, origin: 'Checkpoint', createdAt: '2026-09-01T10:00:00Z' },
      { rating: 9, final: true, atChapter: 120, origin: 'Finish', createdAt: '2026-10-10T10:00:00Z' },
    ])),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Your rating over time')
    await seeText(bodyOf(canvasElement), '7/10 so far, at ch. 12', '9/10, your rating at ch. 120')
  },
})
export const LockedTitle = hero(1, { lockedFields: ['title', 'overview'] })
const longTitle = 'Exiled From the Lantern Guild on My Very First Night: My Childhood Friends Left Me in the Fog, But Thanks to a Cursed Teapot I Brewed a LVL 999 Tea Ceremony and Now the Whole Kingdom Wants a Cup'
export const VeryLongTitle = hero(1, { title: longTitle, displayTitle: longTitle }, {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: /Exiled From the Lantern Guild/ })).toHaveAttribute('data-length', 'long')
  },
})
export const WithAnimeAdaptation = hero(1, { hasAnime: true, animeName: 'Lanterns Over Kasumi (TV)' })
export const TitleLanguagePreferenceApplied = hero(1, { displayTitle: '霞の上の灯籠' })
export const SourcesFallShortOfTotal = hero(2, { totalChapters: 110 })
export const NothingWantedYet = hero(9, { wantedChapterCount: 0, chapterFileCount: 0, readChapterCount: null })
export const NoReadTracking = hero(3, undefined, { parameters: { msw: seriesMsw(getJson('/reader/used', { used: false })) } })
export const ChapterCountsExplained = hero(
  1, { knownChapterCount: 42, wantedChapterCount: 41, chapterFileCount: 41, readChapterCount: 25, totalChapters: 45 },
  {
    args: { readUpTo: 24, nextChapter: 'Vol.3 Ch.25' },
    parameters: chapterMsw({ limit: 40, specials: [10.5, 20.5], unwanted: [40], trailingMissing: 0 }),
    play: async ({ canvas, canvasElement, userEvent }) => {
      const button = await canvas.findByRole('button', { name: COUNTS })
      await waitFor(() => expect(within(canvasElement).getByText('1 more listed, not wanted')).toBeVisible())
      await waitFor(() => expect(button).toHaveAttribute('aria-expanded', 'false'))
      button.focus()
      await userEvent.keyboard('{Enter}')
      const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: COUNTS })
      await waitFor(() => expect(Array.from(dialog.querySelectorAll('p') as NodeListOf<HTMLParagraphElement>).map((p) => p.textContent)).toEqual([
        '42 chapters are listed, the count on the Chapters tab and under Listed.', '2 of them have a decimal number or none, like extras or specials.',
        'Downloads counts the 41 chapters you want or already have. 1 more is listed but not wanted.', 'Your sources go up to ch. 40.',
        'MangaBaka lists 45 chapters.', 'You have finished 25 chapters, up to ch. 24. Next up is Vol.3 Ch.25.',
      ]))
      await userEvent.keyboard('{Escape}')
      await waitFor(() => expect(button).toHaveAttribute('aria-expanded', 'false'))
    },
  },
)
export const ProgressAgainstWantedChapters = hero(
  1, { knownChapterCount: 45, wantedChapterCount: 43, chapterFileCount: 43, readChapterCount: 43, totalChapters: 56, progressTotal: 43, progressHave: 43, progressRead: 43, progressSkipped: 2, listedSpecials: 2 },
  {
    args: { readUpTo: 43 },
    parameters: chapterMsw({ limit: 40, specials: [10.5, 20.5], trailingMissing: 0 }),
    play: async ({ canvas, canvasElement, userEvent }) => {
      await waitFor(() => expect(canvas.getAllByText('43 / 43 chapters')).toHaveLength(2))
      await noText(canvas, '43 / 56 chapters')
      const dialog = await openDialog(canvas, userEvent, COUNTS, COUNTS, canvasElement)
      await seeText(dialog, 'Downloads counts the 43 chapters you want or already have. 2 more are listed but not wanted.', 'MangaBaka lists 56 chapters.')
    },
  },
)
export const SmartModeReadsWhatIsDownloaded = hero(
  1, { knownChapterCount: 207, wantedChapterCount: 207, chapterFileCount: 10, readChapterCount: 10, progressTotal: 207, progressHave: 10, progressRead: 10 },
  { parameters: chapterMsw({ limit: 40, trailingMissing: 0 }), play: async ({ canvas }) => { await canvas.findByText('10 / 10 chapters'); await canvas.findByText('10 / 207 chapters') } },
)
export const DeletedFilesAreNotOnDisk = hero(
  1, { knownChapterCount: 126, wantedChapterCount: 126, chapterFileCount: 0, removedChapterCount: 10, readChapterCount: 0, progressTotal: 126, progressHave: 10, progressRead: 0 },
  {
    parameters: chapterMsw({ limit: 40, trailingMissing: 0 }),
    play: async ({ canvas }) => { await canvas.findByText(/^0 \/ 126/); await canvas.findByText('10 files deleted, not downloaded again'); await noText(canvas, /^10 \/ 126/) },
  },
)
export const NoCover = hero(4, { coverUrl: null })
export const Skeleton: StoryObj<typeof SeriesHeroSkeleton> = { render: () => <SeriesHeroSkeleton />, parameters: { msw: seriesMsw(getHang('/chapter')) } }
export const ChapterMap: Story = {
  args: { map: { continueAt: { chapterId: chaptersFor(1)[11].id, page: 4 }, onShowChapter: fn() } },
  play: async ({ canvas, userEvent }) => {
    const chip = await canvas.findByRole('button', { name: 'Chapter map' })
    if (chip.getAttribute('aria-expanded') !== 'true') await userEvent.click(chip)
    await expect(chip).toHaveAttribute('aria-expanded', 'true')
    await seeRole(canvas, 'group', /^Chapters 1 to /)
    await expect(canvas.getByRole('button', { name: /You are at Ch\. 12/ })).toBeVisible()
    await userEvent.click(chip)
    await expect(chip).toHaveAttribute('aria-expanded', 'false')
  },
}
