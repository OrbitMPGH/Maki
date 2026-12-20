import type { SeriesReviews } from '@/api/hooks'
import { getFail, getHang, getJson } from '@sb/mocks/api'
import { discoverPage, quickTakes, reviews, seriesReviews } from '@sb/mocks/discover'
import { mswStory, goneText, roleCount, seeRole, seeRoles, seeText, textPlay, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { DiscoverReviews, ReviewList } from './DiscoverReviews'

const meta = {
  component: DiscoverReviews, tags: ['ai-generated'], args: { providerId: '4101', ids: { malId: 5001, aniListId: 7001, kitsuId: 9001 } },
  decorators: [withMaxWidth(360)], parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof DiscoverReviews>
export default meta
type Story = StoryObj<typeof meta>
const serve = (body: SeriesReviews) => discoverPage(getJson('/recommendations/reviews/:id', body))
export const Default: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'quietpageturner', 'A slow burn that earns its ending', 'Quick takes')
    for (const src of ['From AniList', 'From MyAnimeList', 'From Kitsu']) await roleCount(canvas, 'img', src, 2)
    await seeRoles(canvas, 'img', '214 readers found this helpful', '1 reader found this helpful')
  },
}
export const Loading = mswStory(discoverPage(getHang('/recommendations/reviews/:id')))
export const OneSiteDidNotAnswer: Story = {
  parameters: { msw: serve({ reviews: reviews.filter((r) => r.source === 'anilist'), quickTakes, unavailable: ['myanimelist'] }) }, play: textPlay(/MyAnimeList didn't respond/, 'lanternlit'),
}
export const NoSiteAnswered: Story = {
  parameters: { msw: serve({ reviews: [], quickTakes: [], unavailable: ['myanimelist', 'anilist', 'kitsu'] }) }, play: textPlay(/Kitsu didn't respond/),
}
export const RequestFailed: Story = {
  parameters: { msw: discoverPage(getFail('/recommendations/reviews/:id', 502, 'Bad gateway')) },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load reviews"); await seeRole(canvas, 'button', 'Retry') },
}
export const NoReviews: Story = {
  parameters: { msw: serve({ reviews: [], quickTakes: [], unavailable: [] }) }, play: async ({ canvas }) => { await goneText(canvas, 'Reviews') },
}
export const OnlyQuickTakes: Story = { parameters: { msw: serve({ reviews: [], quickTakes, unavailable: [] }) }, play: textPlay('Comfort reading with teeth.') }
export const NoIds: Story = { args: { ids: { malId: null, aniListId: null, kitsuId: null } } }
export const List: StoryObj = { render: () => <ReviewList data={seriesReviews} isLoading={false} />, parameters: { layout: 'padded' }, play: textPlay('mapmaker99') }
