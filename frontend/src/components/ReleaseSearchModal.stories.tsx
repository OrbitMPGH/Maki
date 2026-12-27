import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { releases, seriesMsw } from '../../.storybook/mocks/series'
import { ReleaseSearchModal } from './ReleaseSearchModal'

const meta = {
  component: ReleaseSearchModal,
  tags: ['ai-generated'],
  args: { seriesId: 1, opened: true, onClose: fn() },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof ReleaseSearchModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Search releases' })

export const Results: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/Northwind\] Lanterns Over Kasumi v01-v05/)).toBeVisible()
    await waitFor(() => expect(within(dialog).getAllByRole('button', { name: 'Grab' }).length).toBe(releases.length))
    await expect(await within(dialog).findByText(/results? from \d+ sources?/)).toBeVisible()
  },
}

/** A linked source's own volume has no seeders, and a failed indexer does not hide it. */
export const DirectWithoutIndexer: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), () =>
        HttpResponse.json({
          query: 'Lanterns Over Kasumi',
          indexerFailed: true,
          releases: [{ ...releases[0], guid: 'direct:madokami:v01', indexer: 'Madokami', protocol: 'direct', seeders: null, infoUrl: null }],
        }),
      ),
    ),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Direct')).toBeVisible()
    await expect(within(dialog).getByText(/The indexer did not answer/)).toBeVisible()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Grab' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText(/^Added to the queue: /)).toBeVisible()
  },
}

export const UnderMinimumSeeders: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), () => HttpResponse.json({ query: 'Lanterns Over Kasumi', releases, minSeeders: 10 })),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Under minimum')).toBeVisible()
    // Only the four-seeder release is under ten; an unknown count is not marked.
    await expect(within(dialog).getAllByText('Under minimum')).toHaveLength(1)
    await waitFor(() => expect(within(dialog).getAllByRole('button', { name: 'Grab' }).length).toBe(releases.length))
    for (const grab of within(dialog).getAllByRole('button', { name: 'Grab' })) {
      await expect(grab).toBeEnabled()
    }
  },
}

export const GrabOne: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click((await within(dialog).findAllByRole('button', { name: 'Grab' }))[0])
  },
}

export const EditedQueryRunsAgain: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const box = await within(dialog).findByRole('textbox', { name: 'Search query' })
    await waitFor(() => expect(box).toHaveValue('Lanterns Over Kasumi'))
    await userEvent.clear(box)
    await userEvent.type(box, 'Kasumi digital{Enter}')
    await expect(await within(dialog).findByDisplayValue('Kasumi digital')).toBeVisible()
  },
}

export const NoReleases: Story = {
  parameters: {
    msw: seriesMsw(http.get(api('/release'), () => HttpResponse.json({ query: 'Lanterns Over Kasumi', releases: [] }))),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/No releases found/)).toBeVisible()
  },
}

export const NoReleasesAfterFallbacks: Story = {
  args: { titles: ['Lanterns Over Kasumi', 'Kasumi no Tomoshibi', '霞の灯'] },
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), () =>
        HttpResponse.json({
          query: 'Lanterns Over Kasumi',
          tried: ['Lanterns Over Kasumi', 'Kasumi no Tomoshibi', '霞の灯'],
          releases: [],
        }),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/Searched for Lanterns Over Kasumi, Kasumi no Tomoshibi/)).toBeVisible()
    await expect(within(dialog).getByRole('textbox', { name: 'Search query' })).toHaveValue('Lanterns Over Kasumi')
  },
}

/** Pressing another title searches for it at once. */
export const TitleButtonSearches: Story = {
  args: { titles: ['Lanterns Over Kasumi', 'Kasumi no Tomoshibi'] },
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), ({ request }) => {
        const query = new URL(request.url).searchParams.get('query')
        return HttpResponse.json({ query: query ?? 'Lanterns Over Kasumi', releases: query === 'Kasumi no Tomoshibi' ? releases : [] })
      }),
    ),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const box = await within(dialog).findByRole('textbox', { name: 'Search query' })
    await waitFor(() => expect(box).toHaveValue('Lanterns Over Kasumi'))
    await expect(within(dialog).queryByRole('button', { name: 'Grab' })).toBeNull()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Kasumi no Tomoshibi' }))
    await expect(box).toHaveValue('Kasumi no Tomoshibi')
    await waitFor(() => expect(within(dialog).getAllByRole('button', { name: 'Grab' })).toHaveLength(releases.length))
  },
}

export const WithoutUpgradeProfile: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), () =>
        HttpResponse.json({ query: 'Lanterns Over Kasumi', releases: releases.map((r) => ({ ...r, parsed: null })) }),
      ),
    ),
  },
}

export const Searching: Story = {
  parameters: { msw: seriesMsw(http.get(api('/release'), () => neverResolve())) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/Searching/)).toBeVisible()
  },
}

export const NoIndexer: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), () =>
        failWith(400, 'No indexer is configured (Settings → Downloads → Indexer)', 'error.release.indexerNotConfigured'),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('No indexer set up')).toBeVisible()
    await expect(await within(dialog).findByRole('link', { name: 'Set up an indexer' })).toHaveAttribute(
      'href',
      '/settings?tab=downloads&s=indexer',
    )
    await expect(within(dialog).queryByRole('textbox', { name: 'Search query' })).toBeNull()
  },
}

export const IndexerFails: Story = {
  parameters: { msw: seriesMsw(http.get(api('/release'), () => failWith(502, 'No indexer answered'))) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/No indexer answered/)).toBeVisible()
  },
}

const parsed = releases[0].parsed!
const longReleases = [
  {
    ...releases[0],
    guid: 'long-1',
    title: '[Northwind] Lanterns Over Kasumi - The Collected Lighthouse Edition v01-v14 (2019-2026) (Digital) (1600px) (PNG)',
    parsed: { ...parsed, span: { volumeStart: 1, volumeEnd: 14, chapters: [], wholeSeries: false }, tier: 'official' as const },
  },
  {
    ...releases[1],
    guid: 'long-2',
    title: 'Lanterns.Over.Kasumi.Complete.Series.Including.Side.Stories.And.Colour.Walks.MULTi.Scans',
    parsed: { ...parsed, tier: 'aggregator' as const, verdict: 'ignore' as const },
  },
  { ...releases[2], guid: 'long-3', seeders: 2, protocol: 'torrent' as const },
]

/** Long names give way to the badges: every one keeps its whole word. */
export const LongNamesKeepTheBadges: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/release'), () =>
        HttpResponse.json({ query: 'Lanterns Over Kasumi', releases: longReleases, minSeeders: 10 }),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Title uncertain')).toBeVisible()
    for (const text of ['Proposal', 'Not an upgrade']) await expect(within(dialog).getByText(text)).toBeVisible()
    await expect(within(dialog).getAllByText('Under minimum')).toHaveLength(2)
    for (const label of dialog.querySelectorAll('.release-search-pills .mantine-Badge-label')) {
      await expect(label.scrollWidth).toBeLessThanOrEqual(label.clientWidth)
    }
  },
}
