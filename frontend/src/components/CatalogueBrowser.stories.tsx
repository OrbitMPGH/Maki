import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, spyOn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { Text } from '@mantine/core'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { catalogueItem, discoverPage, resetTabState, searchDefaults } from '../../.storybook/mocks/discover'
import type { CatalogueLink } from '../api/hooks'
import { CatalogueBrowser, Results } from './CatalogueBrowser'
import { PosterSkeletons } from './PosterSkeletons'
import { POSTER_COLS_BY_DENSITY, type ViewPrefs } from './ui/viewPrefs'

const meta = {
  component: CatalogueBrowser,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: { scope: 'discover-catalogue' },
  parameters: { layout: 'padded', router: { initialEntries: ['/add'] }, msw: discoverPage() },
} satisfies Meta<typeof CatalogueBrowser>

export default meta
type Story = StoryObj<typeof meta>

const searchWith = (body: object) =>
  discoverPage(http.post(api('/recommendations/discover/search'), () => HttpResponse.json(body)))

export const Browsing: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByRole('button', { name: /^View and add / })).length).toBeGreaterThan(5))
  },
}

export const SearchResults: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt')
    await expect(await canvas.findByText('1 match', {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'View and add The Salt Cartographer' })).toBeVisible()
  },
}

export const EnterSearchesAtOnce: Story = {
  play: async ({ canvas, userEvent }) => {
    const real = window.setTimeout
    // The pause after typing never ends, so only Enter can start the search.
    const timers = spyOn(window, 'setTimeout').mockImplementation(((run: TimerHandler, ms?: number, ...args: unknown[]) =>
      ms === 400 ? -1 : real(run, ms, ...args)) as typeof window.setTimeout)
    try {
      await userEvent.type(await canvas.findByRole('textbox'), 'salt{Enter}')
      await expect(await canvas.findByText('1 match', {}, { timeout: 4000 })).toBeVisible()
    } finally {
      timers.mockRestore()
    }
  },
}

/** Words that come with the address were not typed, so nothing waits for more of them. */
export const SeededWordsSearchAtOnce: Story = {
  render: function Seeded(args) {
    const [words, setWords] = useState<string | null>(null)
    return (
      <>
        <button type="button" onClick={() => setWords('salt')}>
          See all results
        </button>
        <CatalogueBrowser {...args} seededQuery={words} />
      </>
    )
  },
  beforeEach: () => {
    const real = window.setTimeout
    const timers = spyOn(window, 'setTimeout').mockImplementation(((run: TimerHandler, ms?: number, ...args: unknown[]) =>
      ms === 400 ? -1 : real(run, ms, ...args)) as typeof window.setTimeout)
    return () => timers.mockRestore()
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'See all results' }))
    await expect(await canvas.findByText('1 match', {}, { timeout: 4000 })).toBeVisible()
  },
}

export const SearchByCreator: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'Mio Tachibana')
    await expect(await canvas.findByRole('link', { name: /Mio Tachibana \(\d+\)/ }, { timeout: 4000 })).toBeVisible()
  },
}

export const NothingFound: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'zzzqqq')
    await expect(await canvas.findByText('No matches', {}, { timeout: 4000 })).toBeVisible()
  },
}

export const SpellingCorrected: Story = {
  parameters: { msw: searchWith({ mode: 'title', items: [catalogueItem(0)], correctedQuery: 'The Salt Cartographer' }) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt cartogrpher')
    await expect(await canvas.findByText(/Showing results for/, {}, { timeout: 4000 })).toBeVisible()
  },
}

export const SmartSearchUnavailableForAdmin: Story = {
  parameters: { msw: searchWith({ mode: 'title', items: [catalogueItem(0)], fallback: 'unavailable' }) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt')
    await expect(await canvas.findByText(/search by meaning needs its index/, {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Download index' })).toBeVisible()
  },
}

export const SmartSearchUnavailableForReader: Story = {
  parameters: { auth: 'reader', msw: searchWith({ mode: 'title', items: [catalogueItem(0)], fallback: 'unavailable' }) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt')
    await expect(await canvas.findByText(/an admin can set up search by meaning/, {}, { timeout: 4000 })).toBeVisible()
  },
}

export const SmartSearchWarming: Story = {
  parameters: { msw: searchWith({ mode: 'title', items: [catalogueItem(0)], fallback: 'warming' }) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt')
    await expect(await canvas.findByText(/Loading search by meaning/, {}, { timeout: 4000 })).toBeVisible()
  },
}

export const SmartSearchPreparing: Story = {
  parameters: { msw: searchWith({ mode: 'title', items: [catalogueItem(0)], fallback: 'preparing' }) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt')
    await expect(await canvas.findByText(/Search by meaning is being set up/, {}, { timeout: 4000 })).toBeVisible()
  },
}

export const SmartSearchOff: Story = {
  parameters: { msw: searchWith({ mode: 'title', items: [catalogueItem(0)], fallback: 'off' }) },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'salt')
    await expect(await canvas.findByText(/search by meaning is off/, {}, { timeout: 4000 })).toBeVisible()
  },
}

const LINK = 'https://scans.example/series/the-salt-map/'
const linkAnswer = (link: CatalogueLink, body: object = {}) => ({
  parameters: { msw: searchWith({ mode: 'link', items: [], link, ...body }) },
})

export const LinkFound: Story = {
  ...linkAnswer({ status: 'found', site: 'Harbour Scans', title: 'The Salt Cartographer' }, { items: [catalogueItem(0)] }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText(/on Harbour Scans/, {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'View and add The Salt Cartographer' })).toBeVisible()
  },
}

export const LinkSuggestions: Story = {
  ...linkAnswer(
    { status: 'suggested', site: 'Harbour Scans', title: 'The Map That Was Salt', names: ['Ines Varga'] },
    { items: [catalogueItem(0), catalogueItem(1)], credits: [{ name: 'Ines Varga', roles: ['author'], workCount: 2 }] },
  ),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText(/No sure match for/, {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByText(/Ines Varga/)).toBeVisible()
  },
}

export const LinkUnknownSite: Story = {
  ...linkAnswer({ status: 'unknownSite', site: 'scans.example' }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText('No source reads scans.example', {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Set up this site as a source' })).toBeVisible()
  },
}

export const LinkUnknownSiteForReader: Story = {
  parameters: { ...linkAnswer({ status: 'unknownSite', site: 'scans.example' }).parameters, auth: 'reader' },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText('No source reads scans.example', {}, { timeout: 4000 })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Set up this site as a source' })).toBeNull()
  },
}

export const LinkUnreadable: Story = {
  ...linkAnswer({ status: 'failed', site: 'Harbour Scans' }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText('Could not read this page on Harbour Scans.', {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const LinkNotASeries: Story = {
  ...linkAnswer({ status: 'notSeries', site: 'Harbour Scans' }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText('No series in this link', {}, { timeout: 4000 })).toBeVisible()
  },
}

export const LinkSourceOff: Story = {
  ...linkAnswer({ status: 'sourceOff', site: 'Harbour Scans' }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), LINK)
    await expect(await canvas.findByText('Harbour Scans is switched off', {}, { timeout: 4000 })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Manage sources' })).toBeVisible()
  },
}

export const LinkAboveRating: Story = {
  ...linkAnswer({ status: 'restricted', site: 'AniList' }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'https://anilist.co/manga/5')
    await expect(await canvas.findByText('Above your content rating', {}, { timeout: 4000 })).toBeVisible()
  },
}

export const LinkNotInCatalogue: Story = {
  ...linkAnswer({ status: 'none', site: 'AniList' }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'https://anilist.co/manga/1')
    await expect(await canvas.findByText('Not in the catalogue', {}, { timeout: 4000 })).toBeVisible()
  },
}

export const TropeChipCycles: Story = {
  parameters: {
    msw: searchWith({ mode: 'describe', items: [catalogueItem(0)], tropes: [{ tagId: 7, name: 'Time Loop', seriesCount: 120 }] }),
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox'), 'he lives the same day again')
    await userEvent.click(await canvas.findByRole('button', { name: 'Time Loop: press to require' }, { timeout: 4000 }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Time Loop: required, press to exclude' }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Time Loop: excluded, press to clear' }))
    await expect(await canvas.findByRole('button', { name: 'Time Loop: press to require' })).toBeVisible()
  },
}

export const FiltersPanel: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'Genres' }))
    await expect(await body.findByText('Genres and tags')).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await userEvent.click(await canvas.findByRole('button', { name: 'More filter actions' }))
    await expect(await body.findByRole('menuitem', { name: 'Clear default' })).toBeVisible()
  },
}

export const SaveFiltersAsDefault: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await canvas.findByRole('button', { name: 'More filter actions' }))
    await userEvent.click(await body.findByRole('menuitem', { name: 'Clear default' }))
    await expect(await body.findByText('Default cleared')).toBeVisible()
  },
}

export const SavedDefaultApplied: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/discover/searchdefaults'), () =>
        HttpResponse.json({ ...searchDefaults, types: ['manhwa'], minRating: 70 }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Type: Manhwa' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Rating: 7.0+' })).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: discoverPage(http.post(api('/recommendations/discover/feed'), () => neverResolve())) },
}

export const BrowseFailed: Story = {
  parameters: {
    msw: discoverPage(http.post(api('/recommendations/discover/feed'), () => failWith(500, 'The catalogue is unavailable'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The catalogue is unavailable')).toBeVisible()
  },
}

export const NoLocalCatalogue: Story = {
  parameters: { msw: discoverPage(http.post(api('/recommendations/discover/feed'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing here')).toBeVisible()
  },
}

export const WithIdleContent: Story = {
  args: { idle: <Text>Curated rails would sit here until somebody starts typing.</Text> },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Curated rails would sit here/)).toBeVisible()
  },
}

export const SearchHidden: Story = {
  args: { hideSearch: true, idle: <Text>Only the idle content, no search box.</Text> },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('textbox')).toBeNull()
  },
}

const gridPrefs: ViewPrefs = {
  viewMode: 'grid',
  setViewMode: () => {},
  density: 'default',
  setDensity: () => {},
  cols: POSTER_COLS_BY_DENSITY.default,
}

export const ResultsGrid: StoryObj = {
  render: () => (
    <Results
      items={Array.from({ length: 12 }, (_, i) => catalogueItem(i))}
      prefs={gridPrefs}
      seriesIdFor={() => null}
      onOpen={() => {}}
    />
  ),
}

export const ResultsList: StoryObj = {
  render: () => (
    <Results
      items={Array.from({ length: 6 }, (_, i) => catalogueItem(i))}
      prefs={{ ...gridPrefs, viewMode: 'list' }}
      seriesIdFor={(item) => (item.providerId === '30001' ? 4 : null)}
      onOpen={() => {}}
    />
  ),
}

export const SkeletonGrid: StoryObj = {
  render: () => <PosterSkeletons density="default" />,
}

export const SkeletonList: StoryObj = {
  render: () => <PosterSkeletons density="comfortable" viewMode="list" />,
}
