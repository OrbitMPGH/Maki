import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { releases, seriesMsw } from '../../.storybook/mocks/series'
import { clickBtn, dialogOf, noRole, seeText, type Scope } from '../../.storybook/storyHelpers'
import { ReleaseSearchModal } from './ReleaseSearchModal'

const meta = {
  component: ReleaseSearchModal, tags: ['ai-generated'], args: { seriesId: 1, opened: true, onClose: fn() }, parameters: { msw: seriesMsw() },
} satisfies Meta<typeof ReleaseSearchModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const rel = (body: Parameters<typeof getJson>[1]) => seriesMsw(getJson('/release', body))
const search = (run: (d: Scope, u: PlayCtx['userEvent']) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra,
  play: async ({ canvasElement, userEvent }) => { await run(await dialogOf('Search releases', canvasElement), userEvent) },
})

export const Results = search(async (d) => {
  await seeText(d, /Northwind\] Lanterns Over Kasumi v01-v05/, /results? from \d+ indexers?/)
  await waitFor(() => expect(d.getAllByRole('button', { name: 'Grab' }).length).toBe(releases.length))
})
export const UnderMinimumSeeders = search(async (d) => {
  await seeText(d, 'Under minimum')
  await expect(d.getAllByText('Under minimum')).toHaveLength(1)
  await waitFor(() => expect(d.getAllByRole('button', { name: 'Grab' }).length).toBe(releases.length))
  for (const grab of d.getAllByRole('button', { name: 'Grab' })) await expect(grab).toBeEnabled()
}, { parameters: { msw: rel({ query: 'Lanterns Over Kasumi', releases, minSeeders: 10 }) } })
export const GrabOne = search(async (d, u) => { await u.click((await d.findAllByRole('button', { name: 'Grab' }))[0]) })
export const EditedQueryRunsAgain = search(async (d, u) => {
  const box = await d.findByRole('textbox', { name: 'Search query' })
  await waitFor(() => expect(box).toHaveValue('Lanterns Over Kasumi'))
  await u.clear(box); await u.type(box, 'Kasumi digital{Enter}')
  await expect(await d.findByDisplayValue('Kasumi digital')).toBeVisible()
})
export const NoReleases = search((d) => seeText(d, /No releases found/), { parameters: { msw: rel({ query: 'Lanterns Over Kasumi', releases: [] }) } })
export const NoReleasesAfterFallbacks = search(async (d) => {
  await seeText(d, /Searched for Lanterns Over Kasumi, Kasumi no Tomoshibi/)
  await expect(d.getByRole('textbox', { name: 'Search query' })).toHaveValue('Lanterns Over Kasumi')
}, {
  args: { titles: ['Lanterns Over Kasumi', 'Kasumi no Tomoshibi', '霞の灯'] },
  parameters: { msw: rel({ query: 'Lanterns Over Kasumi', tried: ['Lanterns Over Kasumi', 'Kasumi no Tomoshibi', '霞の灯'], releases: [] }) },
})
export const TitleButtonFillsTheBox = search(async (d, u) => {
  const box = await d.findByRole('textbox', { name: 'Search query' })
  await waitFor(() => expect(box).toHaveValue('Lanterns Over Kasumi'))
  await clickBtn(d, u, 'Kasumi no Tomoshibi')
  await expect(box).toHaveValue('Kasumi no Tomoshibi'); await expect(box).toHaveFocus()
}, { args: { titles: ['Lanterns Over Kasumi', 'Kasumi no Tomoshibi'] } })
export const WithoutUpgradeProfile: Story = { parameters: { msw: rel({ query: 'Lanterns Over Kasumi', releases: releases.map((r) => ({ ...r, parsed: null })) }) } }
export const Searching = search((d) => seeText(d, /Searching indexers/), { parameters: { msw: seriesMsw(getHang('/release')) } })
export const NoIndexer = search(async (d) => {
  await seeText(d, 'No indexer set up')
  await expect(await d.findByRole('link', { name: 'Set up an indexer' })).toHaveAttribute('href', '/settings?tab=downloads&s=indexer')
  await noRole(d, 'textbox', 'Search query')
}, { parameters: { msw: seriesMsw(getFail('/release', 400, 'No indexer is configured (Settings → Downloads → Indexer)', 'error.release.indexerNotConfigured')) } })
export const IndexerFails = search((d) => seeText(d, /No indexer answered/), { parameters: { msw: seriesMsw(getFail('/release', 502, 'No indexer answered')) } })
