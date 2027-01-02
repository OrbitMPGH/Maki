import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { similarItems, storyFor } from '../../.storybook/mocks/series/fixtures'
import { seriesMsw } from '../../.storybook/mocks/series'
import { uiSettings } from '../../.storybook/mocks/shared'
import type { SeriesStory } from '../api/seriesStory'
import { SimilarSeriesSection } from './SimilarSeriesSection'

const meta = {
  component: SimilarSeriesSection,
  tags: ['ai-generated'],
  args: { seriesId: 1 },
  parameters: { layout: 'padded', msw: seriesMsw() },
} satisfies Meta<typeof SimilarSeriesSection>

export default meta
type Story = StoryObj<typeof meta>

/** The row above showing the first of the similar titles. */
const storyWithFirstSimilar = (id: number): SeriesStory => {
  const { items } = storyFor(id)
  return { whole: true, items: [...items.slice(0, 2), { ...items[2], item: similarItems(id)[0] }] }
}

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'More like this' })).toBeVisible()
  },
}

/** A title the story row above already shows is not repeated here. */
export const SkipsWhatRelatedShows: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/series/:id/story'), ({ params }) => HttpResponse.json(storyWithFirstSimilar(Number(params.id))))),
  },
  play: async ({ canvas }) => {
    const [first, second] = similarItems(1)
    await expect(await canvas.findByRole('heading', { name: 'More like this' })).toBeVisible()
    await expect(await canvas.findAllByText(second.title)).not.toHaveLength(0)
    await expect(canvas.queryByText(first.title)).toBeNull()
  },
}

/** While that row loads, the rail waits, so a duplicate never shows and then vanishes. */
export const WaitsForRelated: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id/story'), async ({ params }) => {
        await delay(800)
        return HttpResponse.json(storyWithFirstSimilar(Number(params.id)))
      }),
    ),
  },
  play: async ({ canvas }) => {
    await new Promise((r) => setTimeout(r, 400))
    await expect(canvas.queryByRole('heading', { name: 'More like this' })).toBeNull()
    await expect(await canvas.findByRole('heading', { name: 'More like this' }, { timeout: 3000 })).toBeVisible()
    await expect(canvas.queryByText(similarItems(1)[0].title)).toBeNull()
  },
}

export const NothingSimilar: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/similar'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('heading', { name: 'More like this' })).toBeNull()
  },
}

export const HiddenInSettings: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/settings/ui'), () => HttpResponse.json({ ...uiSettings, seriesSections: { related: true, similar: false } })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('heading', { name: 'More like this' })).toBeNull()
  },
}

export const RequestFails: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/similar'), () => failWith(500))) },
}
