import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { SeriesReviews as SeriesReviewsData } from '../../api/hooks'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { quickTakes, reviews } from '../../../.storybook/mocks/discover'
import { clickBtn, noRole, openDialog, type Scope, type TextMatch } from '../../../.storybook/storyHelpers'
import { SeriesReviews } from './SeriesReviews'

const PATH = '/recommendations/reviews'
const data: SeriesReviewsData = { reviews, quickTakes, unavailable: [] }
const meta = {
  component: SeriesReviews, tags: ['ai-generated'],
  args: { ids: { malId: 10201, aniListId: 20201, kitsuId: 30201 } },
  parameters: { msw: [getJson(PATH, data)] },
} satisfies Meta<typeof SeriesReviews>
export default meta

type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const open = (ctx: PlayCtx) => openDialog(ctx.canvas, ctx.userEvent, 'Reviews', undefined, ctx.canvasElement)
const seeVisible = async (d: Scope, text: TextMatch) => { const el = await d.findByText(text); await waitFor(() => expect(el).toBeVisible()) }
const shows = (text: TextMatch, msw: ReturnType<typeof getJson>): Story => ({
  parameters: { msw: [msw] }, play: async (ctx) => { await seeVisible(await open(ctx), text) },
})

export const OpensDialogWithReviews: Story = {
  play: async (ctx) => {
    const d = await open(ctx)
    await seeVisible(d, 'quietpageturner')
    await waitFor(() => expect(d.getAllByRole('img', { name: 'From AniList' })).toHaveLength(2))
    await waitFor(() => expect(d.getByText('Quick takes')).toBeVisible())
    await waitFor(() => expect(d.getByRole('link', { name: /read more on myanimelist/i })).toHaveAttribute('href', 'https://myanimelist.net/manga/10201/_/reviews'))
    await waitFor(() => expect(d.getByRole('link', { name: /read more on anilist/i })).toHaveAttribute('href', 'https://anilist.co/manga/20201'))
  },
}
export const OnlyAniList: Story = {
  args: { ids: { malId: null, aniListId: 20201, kitsuId: null } },
  play: async (ctx) => {
    const d = await open(ctx)
    await waitFor(() => expect(d.getByRole('link', { name: /read more on anilist/i })).toBeVisible())
    await noRole(d, 'link', /read more on myanimelist/i)
  },
}
export const NoReviews = shows('Nobody has reviewed this yet', getJson(PATH, { reviews: [], quickTakes: [], unavailable: [] }))
export const Loading: Story = { parameters: { msw: [getHang(PATH)] }, play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Reviews') } }
export const OneSiteDidNotAnswer = shows(/AniList didn't respond/, getJson(PATH, { reviews: reviews.filter((r) => r.source === 'myanimelist'), quickTakes: [], unavailable: ['anilist', 'kitsu'] }))
export const ServerError = shows("Couldn't load reviews", getFail(PATH, 502, 'Bad gateway'))
