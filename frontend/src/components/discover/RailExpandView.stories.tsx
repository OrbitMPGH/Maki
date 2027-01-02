import { Activity, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { catalogueItem, discoverPage, recentRail, resetTabState } from '../../../.storybook/mocks/discover'
import { catalogue } from '../../../.storybook/mocks/shared'
import type { RecommendationsResult } from '../../api/hooks'
import { RailExpandView } from './RailExpandView'

const seedIds = [catalogue[0], catalogue[1], catalogue[5]].map((s) => s.mangaBakaId!)
const asked = fn()

/** Each series leads to titles of its own. */
const perSeed = http.post(api('/recommendations'), async ({ request }) => {
  const body = (await request.json()) as { seedIds: number[]; filters?: Record<string, unknown> }
  asked(body.seedIds)
  const from = body.seedIds.length > 1 ? 0 : seedIds.indexOf(body.seedIds[0]) * 6
  const count = from === 12 ? 1 : 6
  return HttpResponse.json({
    related: [],
    similar: Array.from({ length: count }, (_, i) => catalogueItem(from + i)),
    generatedAt: '2026-01-01T00:00:00Z',
    page: 0,
    hasMore: false,
    totalSimilar: count,
  } satisfies RecommendationsResult)
})

const lookup = http.get(api('/series/lookup'), () =>
  HttpResponse.json(
    catalogue.map((s) => ({ id: s.id, mangaBakaId: s.mangaBakaId, coverUrl: null, archived: false, displayTitle: s.title })),
  ),
)

const meta = {
  component: RailExpandView,
  tags: ['ai-generated'],
  beforeEach: () => {
    asked.mockClear()
    localStorage.removeItem('discover-expand-view')
    return resetTabState()
  },
  args: {
    rail: { ...recentRail, seedIds },
    seriesIdFor: () => null,
    onOpenItem: fn(),
    onClose: fn(),
  },
  parameters: { layout: 'padded', msw: discoverPage(lookup, perSeed) },
} satisfies Meta<typeof RailExpandView>

export default meta
type Story = StoryObj<typeof meta>

const seedButton = (canvas: ReturnType<typeof within>, title: string) =>
  canvas.findByRole('button', { name: new RegExp(title) })

/** One grid of everything, with the series it goes by on top. */
export const MixedWithSeriesOnTop: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'All' })).toHaveAttribute('aria-pressed', 'true')
    for (const id of [0, 1, 5]) await expect(await seedButton(canvas, catalogue[id].title)).toHaveAttribute('aria-pressed', 'false')
    await waitFor(() => expect(asked).toHaveBeenCalledWith(seedIds))
    await expect(asked).toHaveBeenCalledTimes(1)
  },
}

/** Pressing a series leaves its picks, and Back leads to all of them, not out of the view. */
export const BackFromASeries: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await seedButton(canvas, catalogue[1].title))
    await waitFor(() => expect(asked).toHaveBeenLastCalledWith([seedIds[1]]))
    await waitFor(() => expect((history.state as { modals?: string[] }).modals).toHaveLength(2))
    history.back()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'All' })).toHaveAttribute('aria-pressed', 'true'))
    await expect(args.onClose).not.toHaveBeenCalled()
  },
}

/** A series pressed on the rail is the one the view opens on. */
export const OpensOnAPressedSeries: Story = {
  args: { rail: { ...recentRail, seedIds, openSeed: seedIds[1] } },
  play: async ({ canvas }) => {
    const seed = await canvas.findByRole('button', { name: new RegExp(catalogue[1].title) })
    await expect(seed).toHaveAttribute('aria-pressed', 'true')
    await waitFor(() => expect(asked).toHaveBeenCalledWith([seedIds[1]]))
  },
}

/** Discover is kept behind the other pages: on the way back to it the filters are as they were left. */
export const KeepsItsFiltersWhileAway: Story = {
  render: function Kept(args) {
    const [away, setAway] = useState(false)
    return (
      <>
        <button type="button" onClick={() => setAway(!away)}>
          {away ? 'Come back' : 'Go away'}
        </button>
        <Activity mode={away ? 'hidden' : 'visible'}>
          <RailExpandView {...args} />
        </Activity>
      </>
    )
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Type' }))
    await userEvent.click(await body.findByRole('button', { name: 'Manhwa' }))
    const set = () => canvas.findByRole('button', { name: /^Type.*Manhwa/ })
    await expect(await set()).toBeVisible()
    await userEvent.keyboard('{Escape}')
    const asks = asked.mock.calls.length
    await userEvent.click(canvas.getByRole('button', { name: 'Go away' }))
    await userEvent.click(canvas.getByRole('button', { name: 'Come back' }))
    await expect(await set()).toBeVisible()
    await expect(asked.mock.calls.length).toBeLessThanOrEqual(asks + 1)
  },
}
