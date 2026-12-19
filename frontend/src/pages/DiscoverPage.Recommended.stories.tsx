import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failApi, failWith, getJson, getRoutes, neverResolve, postJson } from '../../.storybook/mocks/api'
import {
  discoverPage, readingBehaviourEmpty, recommendationsPage, resetTabState,
  savedRecommendationDefaults, tasteInsightsUnavailable, tasteProfileEmpty,
} from '../../.storybook/mocks/discover'
import { bodyOf, clickBtn, noRole, route, seeRole, seeRoles, seeText, textPlay } from '../../.storybook/storyHelpers'
import DiscoverPage from './DiscoverPage'

const at = (url: string) => route('/discover/:tab?', [url])
const rec = (play?: Story['play'], handlers?: Parameters<typeof discoverPage>, extra?: Partial<Story>): Story => ({
  ...extra,
  parameters: { ...at('/discover/recommended'), ...(handlers?.length ? { msw: discoverPage(...handlers) } : {}) },
  ...(play ? { play } : {}),
})

const meta = {
  title: 'Pages/DiscoverPage/Recommended', component: DiscoverPage, tags: ['ai-generated'], beforeEach: resetTabState,
  parameters: { layout: 'fullscreen', ...at('/discover'), msw: discoverPage() },
} satisfies Meta<typeof DiscoverPage>
export default meta
type Story = StoryObj<typeof meta>

export const RecommendedRelatedTab = rec(async ({ canvas, userEvent }) => {
  ;(await canvas.findByRole('tab', { name: /Because of what you collect/ })).focus()
  await userEvent.keyboard('{ArrowRight}')
  await expect(await canvas.findByRole('tab', { name: /Related to your library/ })).toHaveAttribute('aria-selected', 'true')
  await seeRole(canvas, 'tabpanel', /Related to your library/)
  await noRole(canvas, 'toolbar', 'Filters')
  await clickBtn(canvas, userEvent, /Sequels/)
  await waitFor(() => expect(canvas.getAllByRole('button', { name: /^View and add / })).toHaveLength(1))
})
export const RecommendedRelationsOnly = rec(
  async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('tab', { name: /Related to your library/ })).toHaveAttribute('aria-selected', 'true')
    const similarTab = await canvas.findByRole('tab', { name: /Because of what you collect/ })
    await userEvent.click(similarTab)
    await expect(similarTab).toHaveAttribute('aria-selected', 'true')
    await seeRole(canvas, 'toolbar', 'Filters')
    await seeText(canvas, 'No matches')
  },
  [postJson('/recommendations', { ...recommendationsPage(0), similar: [], hasMore: false, totalSimilar: 0 })],
)
let nextPageFailedOnce = false
export const RecommendedNextPageRetry = rec(
  async ({ canvas, userEvent }) => {
    await seeText(canvas, 'Could not load more recommendations.')
    await clickBtn(canvas, userEvent, 'Try again')
    await seeText(canvas, 'All 9 picks shown')
  },
  [http.post(api('/recommendations'), async ({ request }) => {
    const page = ((await request.json()) as { page?: number }).page ?? 0
    if (page === 1 && !nextPageFailedOnce) { nextPageFailedOnce = true; return failWith(500, 'Pool slice timed out') }
    return HttpResponse.json(recommendationsPage(page))
  })],
  { beforeEach: () => { nextPageFailedOnce = false } },
)
export const RecommendedNoRelated = rec(
  async ({ canvas }) => { await seeText(canvas, 'All 9 picks shown'); await noRole(canvas, 'tablist', 'Recommendation views') },
  [http.post(api('/recommendations'), async ({ request }) => HttpResponse.json({ ...recommendationsPage(((await request.json()) as { page?: number }).page ?? 0), related: [] }))],
)
export const RecommendedSeedsOpen = rec(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Seeds')
  const body = bodyOf(canvasElement)
  await seeRole(body, 'textbox', 'Search series')
  await seeText(body, 'With no series picked, your whole library is used.')
})
export const RecommendedWithSavedDefault = rec(
  async ({ canvas }) => {
    await seeRoles(canvas, 'button', 'Type: Manga', 'Rating: 7.0+')
    await expect(await canvas.findByRole('tab', { name: /Feels like your seeds/ })).toHaveAttribute('aria-selected', 'true')
  },
  [getJson('/recommendations/defaults', savedRecommendationDefaults)],
)
export const RecommendedLoading = rec(undefined, [http.post(api('/recommendations'), neverResolve)])
export const RecommendedEmpty = rec(
  textPlay('Nothing to recommend yet'),
  [postJson('/recommendations', { ...recommendationsPage(0), related: [], similar: [], hasMore: false })],
)
export const RecommendedError = rec(
  textPlay('The recommender is not available'),
  [failApi('post', '/recommendations', 500, 'The recommender is not available')],
)
export const YourTasteEmpty: Story = {
  parameters: {
    ...at('/discover/taste'),
    msw: discoverPage(...getRoutes({
      '/recommendations/taste-profile': tasteProfileEmpty,
      '/recommendations/taste-insights': tasteInsightsUnavailable,
      '/recommendations/reading-behaviour': readingBehaviourEmpty,
    })),
  },
  play: async ({ canvas }) => { await expect(await canvas.findByText('Nothing to profile yet', {}, { timeout: 8000 })).toBeVisible() },
}
export const RecommendedDensityMenu = rec(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Density')
  await noRole(canvas, 'button', 'More options')
  const body = bodyOf(canvasElement)
  await seeRole(body, 'menuitem', 'Compact')
  await noRole(body, 'menuitem', 'Edit layout')
})
