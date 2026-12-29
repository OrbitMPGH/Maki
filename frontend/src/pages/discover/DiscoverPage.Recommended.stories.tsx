import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import {
  discoverPage,
  recommendationsPage,
  resetTabState,
  savedRecommendationDefaults,
  tasteInsightsUnavailable,
  tasteProfileEmpty,
  readingBehaviourEmpty,
} from '../../../.storybook/mocks/discover'
import DiscoverPage from './DiscoverPage'

const route = (initial: string) => ({ path: '/discover/:tab?', initialEntries: [initial] })

const meta = {
  title: 'Pages/DiscoverPage/Recommended',
  component: DiscoverPage,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  parameters: { layout: 'fullscreen', router: route('/discover'), msw: discoverPage() },
} satisfies Meta<typeof DiscoverPage>

export default meta
type Story = StoryObj<typeof meta>

export const RecommendedRelatedTab: Story = {
  parameters: { router: route('/discover/recommended') },
  play: async ({ canvas, userEvent }) => {
    const similarTab = await canvas.findByRole('tab', { name: /Because of what you collect/ })
    similarTab.focus()
    await userEvent.keyboard('{ArrowRight}')
    const relatedTab = await canvas.findByRole('tab', { name: /Related to your library/ })
    await expect(relatedTab).toHaveAttribute('aria-selected', 'true')
    await expect(await canvas.findByRole('tabpanel', { name: /Related to your library/ })).toBeVisible()
    await expect(canvas.queryByRole('toolbar', { name: 'Filters' })).toBeNull()
    const sequelsChip = await canvas.findByRole('button', { name: /Sequels/ })
    await userEvent.click(sequelsChip)
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^View and add / })).toHaveLength(1))
  },
}

export const RecommendedRelationsOnly: Story = {
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(
      http.post(api('/recommendations'), () =>
        HttpResponse.json({
          ...recommendationsPage(0),
          similar: [],
          hasMore: false,
          totalSimilar: 0,
        }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const relatedTab = await canvas.findByRole('tab', { name: /Related to your library/ })
    await expect(relatedTab).toHaveAttribute('aria-selected', 'true')
    const similarTab = await canvas.findByRole('tab', { name: /Because of what you collect/ })
    await userEvent.click(similarTab)
    await expect(similarTab).toHaveAttribute('aria-selected', 'true')
    await expect(await canvas.findByRole('toolbar', { name: 'Filters' })).toBeVisible()
    await expect(await canvas.findByText('No matches')).toBeVisible()
  },
}

let nextPageFailedOnce = false

export const RecommendedNextPageRetry: Story = {
  beforeEach: () => {
    nextPageFailedOnce = false
  },
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(
      http.post(api('/recommendations'), async ({ request }) => {
        const body = (await request.json()) as { page?: number }
        if ((body.page ?? 0) === 1 && !nextPageFailedOnce) {
          nextPageFailedOnce = true
          return failWith(500, 'Pool slice timed out')
        }
        return HttpResponse.json(recommendationsPage(body.page ?? 0))
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Could not load more recommendations.')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Try again' }))
    await expect(await canvas.findByText('All 9 picks shown')).toBeVisible()
  },
}

export const RecommendedNoRelated: Story = {
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(
      http.post(api('/recommendations'), async ({ request }) => {
        const body = (await request.json()) as { page?: number }
        return HttpResponse.json({ ...recommendationsPage(body.page ?? 0), related: [] })
      }),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('All 9 picks shown')).toBeVisible()
    await expect(canvas.queryByRole('tablist', { name: 'Recommendation views' })).toBeNull()
  },
}

export const RecommendedSeedsOpen: Story = {
  parameters: { router: route('/discover/recommended') },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Seeds' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('textbox', { name: 'Search series' })).toBeVisible()
    await expect(await body.findByText('With no series picked, your whole library is used.')).toBeVisible()
  },
}

export const RecommendedWithSavedDefault: Story = {
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(http.get(api('/recommendations/defaults'), () => HttpResponse.json(savedRecommendationDefaults))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Type: Manga' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Rating: 7.0+' })).toBeVisible()
    await expect(await canvas.findByRole('tab', { name: /Feels like your seeds/ })).toHaveAttribute(
      'aria-selected',
      'true',
    )
  },
}

export const RecommendedLoading: Story = {
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(http.post(api('/recommendations'), () => neverResolve())),
  },
}

export const RecommendedEmpty: Story = {
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(
      http.post(api('/recommendations'), () =>
        HttpResponse.json({ ...recommendationsPage(0), related: [], similar: [], hasMore: false }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing to recommend yet')).toBeVisible()
  },
}

export const RecommendedError: Story = {
  parameters: {
    router: route('/discover/recommended'),
    msw: discoverPage(http.post(api('/recommendations'), () => failWith(500, 'The recommender is not available'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The recommender is not available')).toBeVisible()
  },
}

export const YourTasteEmpty: Story = {
  parameters: {
    router: route('/discover/taste'),
    msw: discoverPage(
      http.get(api('/recommendations/taste-profile'), () => HttpResponse.json(tasteProfileEmpty)),
      http.get(api('/recommendations/taste-insights'), () => HttpResponse.json(tasteInsightsUnavailable)),
      http.get(api('/recommendations/reading-behaviour'), () => HttpResponse.json(readingBehaviourEmpty)),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing to profile yet', {}, { timeout: 8000 })).toBeVisible()
  },
}

export const RecommendedDensityMenu: Story = {
  parameters: { router: route('/discover/recommended') },
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Nothing to edit off Browse, so Density has its own button and there is no "..." menu.
    await userEvent.click(await canvas.findByRole('button', { name: 'Density' }))
    await expect(canvas.queryByRole('button', { name: 'More options' })).toBeNull()
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Compact' })).toBeVisible()
    await expect(body.queryByRole('menuitem', { name: 'Edit layout' })).toBeNull()
  },
}
