import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import {
  catalogueItem,
  discoverPage,
  resetTabState,
} from '../../../.storybook/mocks/discover'
import { detailFor, standingFor } from '../../../.storybook/mocks/discover/fixtures'
import { upgradeProfiles } from '../../../.storybook/mocks/series/fixtures'
import { DiscoverDetailModal } from './DiscoverDetailModal'

const meta = {
  component: DiscoverDetailModal,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: {
    item: catalogueItem(0),
    inLibrarySeriesId: null,
    rootFolders: [
      { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
      { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
    ],
    onClose: fn(),
    feedbackContext: { surface: 'browse' },
  },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof DiscoverDetailModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (el: HTMLElement) => within(el.ownerDocument.body).findByRole('dialog')

export const Default: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('heading', { name: 'The Salt Cartographer' })).toBeVisible()
    await expect(await within(dialog).findByText('Synopsis')).toBeVisible()
    await expect(await within(dialog).findByText('At a glance')).toBeVisible()
    await expect(await within(dialog).findByText('quietpageturner')).toBeVisible()
  },
}

const LONG_TITLE =
  "I Was Reborn as the Lighthouse Keeper's Overly Honest Cartographer, and Now the Whole Salt Coast Wants Me to Redraw Every Border Before the Tide Comes In"

/** A light-novel length title: capped at three lines so the band leaves the body its room. */
export const LongTitle: Story = {
  args: { item: { ...catalogueItem(0), title: LONG_TITLE } },
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/detail/:id'), ({ params }) =>
        HttpResponse.json({ ...detailFor(String(params.id)), title: LONG_TITLE }),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    const heading = await within(dialog).findByRole('heading', { name: LONG_TITLE })
    await expect(heading).toHaveAttribute('data-length', 'long')
    await expect(await within(dialog).findByText(/^(Top|Bottom) .+ of popular /)).toBeVisible()
    await expect(await within(dialog).findByRole('button', { name: 'Add to library' })).toBeVisible()
  },
}

/** A long title with every site rated, the band at its tallest. */
/** A finished single chapter reads as a one-shot, not as a big "1". */
export const OneShot: Story = {
  args: { item: { ...catalogueItem(0), status: 'Completed', totalChapters: 1 } },
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/detail/:id'), ({ params }) =>
        HttpResponse.json({ ...detailFor(String(params.id)), status: 'Completed', totalChapters: 1, finalVolume: null }),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('One-shot')).toBeVisible()
  },
}

export const AllSites: Story = {
  args: { item: { ...catalogueItem(0), title: LONG_TITLE } },
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/detail/:id'), ({ params }) =>
        HttpResponse.json({
          ...detailFor(String(params.id)),
          title: LONG_TITLE,
          romanizedTitle: 'Toudai Mori no Bakashoujiki na Chizushi ni Tensei Shita no de, Shio no Kaigan Zenbu ga Kokkyou wo Hikinaose to Iu',
          links: [
            { site: 'mangabaka', url: 'https://mangabaka.example/series/1' },
            { site: 'anilist', url: 'https://anilist.example/manga/1' },
            { site: 'myanimelist', url: 'https://myanimelist.example/manga/1' },
            { site: 'kitsu', url: 'https://kitsu.example/manga/1' },
            { site: 'mangaupdates', url: 'https://mangaupdates.example/series/1' },
          ],
          sourceRatings: [
            { source: 'AniList', rating: 67 },
            { source: 'MyAnimeList', rating: 67 },
            { source: 'MangaUpdates', rating: 68 },
          ],
        }),
      ),
    ),
  },
}

/** Scrolled past the add card: the band collapses to a bar that keeps the title and the add button. */
export const CollapsedBar: Story = {
  args: LongTitle.args,
  parameters: LongTitle.parameters,
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await within(dialog).findByRole('heading', { name: LONG_TITLE })
    const bar = dialog.querySelector('.discover-bar')
    await expect(bar).not.toHaveAttribute('data-shown')
    const scroller = dialog.querySelector('.discover-scroll')
    await waitFor(() => {
      scroller?.scrollTo({ top: scroller.scrollHeight })
      expect(bar).toHaveAttribute('data-shown')
    })
    await expect(within(bar as HTMLElement).getByRole('button', { name: 'Add to library' })).toBeVisible()
  },
}

const starterProfiles = [
  ['Best copy from any source', 'Takes the sharpest copy from any site and keeps looking.'],
  ['Never upgrade', 'Keeps the first copy. Pin a series here to skip upgrades.'],
  ['Replace aggregator copies', 'Takes a scanlator or official copy, then stops.'],
  ['Upgrade to digital volumes', 'Needs an indexer and a torrent client. Volumes lag by months.'],
  ['Upgrade to official releases', 'Replaces scanlations once MANGA Plus or Webtoons has it.'],
].map(([name, description], i) => ({ ...upgradeProfiles[0], id: 10 + i, name, description }))

/** A deeper page of the add card hangs over the body rather than stretching the band. */
export const QualityProfilePage: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/upgrade-profiles'), () => HttpResponse.json(starterProfiles))),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await within(dialog).findByRole('heading', { name: 'The Salt Cartographer' })
    const root = dialog.querySelector<HTMLElement>('.discover-modal-root')!
    const band = dialog.querySelector<HTMLElement>('.series-hero')!
    await within(dialog).findByText('quietpageturner')
    await waitFor(() => expect(root).toHaveAttribute('data-card-rest'))
    // The band settles a moment after the card does; measure once it holds still.
    let bandHeight = 0
    await waitFor(async () => {
      const before = band.offsetHeight
      await new Promise((resolve) => setTimeout(resolve, 150))
      expect(band.offsetHeight).toBe(before)
      bandHeight = before
    })

    await userEvent.click(await within(dialog).findByRole('button', { name: /^Automation/ }))
    await userEvent.click(await within(dialog).findByRole('button', { name: /^Quality profile/ }))
    await expect(await within(dialog).findByRole('radio', { name: /Upgrade to digital volumes/ })).toBeVisible()
    await expect(root).toHaveAttribute('data-card-deep')
    if (window.matchMedia('(min-width: 56.3125em)').matches) {
      await waitFor(() => expect(Math.abs(band.offsetHeight - bandHeight)).toBeLessThan(2))
    }

    // Escape steps back a page instead of closing the modal.
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(within(dialog).getByText('Monitor')).toBeVisible())
    await expect(dialog).toBeInTheDocument()

    // A press outside the card folds it back to its first page.
    await userEvent.click(within(dialog).getByText('Synopsis'))
    await waitFor(() => expect(within(dialog).getByRole('button', { name: /^Folder/ })).toBeVisible())
    await waitFor(() => expect(root).not.toHaveAttribute('data-card-deep'))
  },
}

const withScore = (rating: number, type: string, scoreStanding: ReturnType<typeof standingFor>) =>
  discoverPage(
    http.get(api('/recommendations/detail/:id'), ({ params }) =>
      HttpResponse.json({ ...detailFor(String(params.id)), rating, type, scoreStanding }),
    ),
  )

/** A score in the top band: its word, where it stands among popular series of its type, the spread. */
export const ScoreWithStanding: Story = {
  parameters: {
    msw: withScore(86, 'manhwa', {
      group: 'manhwa',
      groupSize: 3227,
      percentile: 99.7,
      histogram: [8, 34, 199, 839, 1228, 693, 209, 15, 2, 0],
    }),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Top 1% of popular manhwa')).toBeVisible()
    await expect(dialog.querySelector('.score-figure-word')).toHaveTextContent('Exceptional')
  },
}

/** Under 7 the word stays out and the standing line says where it is. */
export const ScoreBelowTheWords: Story = {
  parameters: { msw: withScore(65, 'manga', { ...standingFor('manga', 65)!, percentile: 21.3 }) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Bottom 21% of popular manga')).toBeVisible()
    await expect(dialog.querySelector('.score-figure-word')).toBeNull()
  },
}

/** No standing (an unrated group, an old server): the score and its word, no standing line. */
export const ScoreWithoutStanding: Story = {
  parameters: { msw: withScore(81, 'manga', null) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Synopsis')).toBeVisible()
    await expect(dialog.querySelector('.score-figure-word')).toHaveTextContent('Great')
    await expect(within(dialog).queryByText(/of popular/)).toBeNull()
  },
}

export const Closed: Story = {
  args: { item: null },
}
