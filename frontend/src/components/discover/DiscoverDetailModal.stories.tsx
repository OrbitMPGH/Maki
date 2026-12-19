import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, getJson } from '../../../.storybook/mocks/api'
import { catalogueItem, discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { detailFor, standingFor } from '../../../.storybook/mocks/discover/fixtures'
import { upgradeProfiles } from '../../../.storybook/mocks/series/fixtures'
import { bodyOf, clickBtn, dialogOf, noText, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { DiscoverDetailModal } from './DiscoverDetailModal'

const meta = {
  component: DiscoverDetailModal, tags: ['ai-generated'], beforeEach: resetTabState,
  args: {
    item: catalogueItem(0), inLibrarySeriesId: null, onClose: fn(), feedbackContext: { surface: 'browse' },
    rootFolders: [
      { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
      { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
    ],
  },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof DiscoverDetailModal>
export default meta
type Story = StoryObj<typeof meta>

const detailMsw = (patch: Record<string, unknown>) =>
  discoverPage(http.get(api('/recommendations/detail/:id'), ({ params }) => HttpResponse.json({ ...detailFor(String(params.id)), ...patch })))
const LONG_TITLE =
  "I Was Reborn as the Lighthouse Keeper's Overly Honest Cartographer, and Now the Whole Salt Coast Wants Me to Redraw Every Border Before the Tide Comes In"

export const Default: Story = {
  play: async ({ canvasElement }) => {
    const d = await dialogOf(undefined, canvasElement)
    await seeRole(d, 'heading', 'The Salt Cartographer')
    await seeText(d, 'Synopsis', 'At a glance', 'quietpageturner')
  },
}
export const LongTitle: Story = {
  args: { item: { ...catalogueItem(0), title: LONG_TITLE } },
  parameters: { msw: detailMsw({ title: LONG_TITLE }) },
  play: async ({ canvasElement }) => {
    const d = await dialogOf(undefined, canvasElement)
    await expect(await d.findByRole('heading', { name: LONG_TITLE })).toHaveAttribute('data-length', 'long')
    await seeText(d, /^(Top|Bottom) .+ of popular /)
    await seeRole(d, 'button', 'Add to library')
  },
}
export const OneShot: Story = {
  args: { item: { ...catalogueItem(0), status: 'Completed', totalChapters: 1 } },
  parameters: { msw: detailMsw({ status: 'Completed', totalChapters: 1, finalVolume: null }) },
  play: async ({ canvasElement }) => { await seeText(await dialogOf(undefined, canvasElement), 'One-shot') },
}
export const AllSites: Story = {
  args: { item: { ...catalogueItem(0), title: LONG_TITLE } },
  parameters: {
    msw: detailMsw({
      title: LONG_TITLE,
      romanizedTitle: 'Toudai Mori no Bakashoujiki na Chizushi ni Tensei Shita no de, Shio no Kaigan Zenbu ga Kokkyou wo Hikinaose to Iu',
      links: ['mangabaka', 'anilist', 'myanimelist', 'kitsu', 'mangaupdates'].map((site) => ({ site, url: `https://${site}.example/1` })),
      sourceRatings: [{ source: 'AniList', rating: 67 }, { source: 'MyAnimeList', rating: 67 }, { source: 'MangaUpdates', rating: 68 }],
    }),
  },
}
export const CollapsedBar: Story = {
  args: LongTitle.args, parameters: LongTitle.parameters,
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog')
    await within(dialog).findByRole('heading', { name: LONG_TITLE })
    const bar = dialog.querySelector('.discover-bar')
    await expect(bar).not.toHaveAttribute('data-shown')
    const scroller = dialog.querySelector('.discover-scroll')
    await waitFor(() => { scroller?.scrollTo({ top: scroller.scrollHeight }); expect(bar).toHaveAttribute('data-shown') })
    await seeRole(within(bar as HTMLElement), 'button', 'Add to library')
  },
}

const starterProfiles = [
  ['Best copy from any source', 'Takes the sharpest copy from any site and keeps looking.'],
  ['Never upgrade', 'Keeps the first copy. Pin a series here to skip upgrades.'],
  ['Replace aggregator copies', 'Takes a scanlator or official copy, then stops.'],
  ['Upgrade to digital volumes', 'Needs an indexer and a torrent client. Volumes lag by months.'],
  ['Upgrade to official releases', 'Replaces scanlations once MANGA Plus or Webtoons has it.'],
].map(([name, description], i) => ({ ...upgradeProfiles[0], id: 10 + i, name, description }))

export const QualityProfilePage: Story = {
  parameters: { msw: discoverPage(getJson('/upgrade-profiles', starterProfiles)) },
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog')
    const d = within(dialog)
    await d.findByRole('heading', { name: 'The Salt Cartographer' })
    const root = dialog.querySelector<HTMLElement>('.discover-modal-root')!
    const band = dialog.querySelector<HTMLElement>('.series-hero')!
    await d.findByText('quietpageturner')
    await waitFor(() => expect(root).toHaveAttribute('data-card-rest'))
    let bandHeight = 0
    await waitFor(async () => { const b = band.offsetHeight; await new Promise((r) => setTimeout(r, 150)); expect(band.offsetHeight).toBe(b); bandHeight = b })
    await clickBtn(d, userEvent, /^Automation/)
    await clickBtn(d, userEvent, /^Quality profile/)
    await seeRole(d, 'radio', /Upgrade to digital volumes/)
    await expect(root).toHaveAttribute('data-card-deep')
    if (window.matchMedia('(min-width: 56.3125em)').matches) await waitFor(() => expect(Math.abs(band.offsetHeight - bandHeight)).toBeLessThan(2))
    await userEvent.keyboard('{Escape}')
    await seeText(d, 'Monitor')
    await expect(dialog).toBeInTheDocument()
    await userEvent.click(d.getByText('Synopsis'))
    await seeRole(d, 'button', /^Folder/)
    await waitFor(() => expect(root).not.toHaveAttribute('data-card-deep'))
  },
}

const scoreStory = (rating: number, type: string, scoreStanding: ReturnType<typeof standingFor>, check: (dialog: HTMLElement) => Promise<unknown>): Story => ({
  parameters: { msw: detailMsw({ rating, type, scoreStanding }) },
  play: async ({ canvasElement }) => { await check(await bodyOf(canvasElement).findByRole('dialog')) },
})
export const ScoreWithStanding = scoreStory(86, 'manhwa', { group: 'manhwa', groupSize: 3227, percentile: 99.7, histogram: [8, 34, 199, 839, 1228, 693, 209, 15, 2, 0] }, async (dialog) => {
  await seeText(within(dialog), 'Top 1% of popular manhwa')
  await expect(dialog.querySelector('.score-figure-word')).toHaveTextContent('Exceptional')
})
export const ScoreBelowTheWords = scoreStory(65, 'manga', { ...standingFor('manga', 65)!, percentile: 21.3 }, async (dialog) => {
  await seeText(within(dialog), 'Bottom 21% of popular manga')
  await expect(dialog.querySelector('.score-figure-word')).toBeNull()
})
export const ScoreWithoutStanding = scoreStory(81, 'manga', null, async (dialog) => {
  await seeText(within(dialog), 'Synopsis')
  await expect(dialog.querySelector('.score-figure-word')).toHaveTextContent('Great')
  await noText(within(dialog), /of popular/)
})
export const Closed: Story = { args: { item: null } }
