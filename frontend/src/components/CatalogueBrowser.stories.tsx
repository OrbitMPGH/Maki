import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http } from 'msw'
import { Text } from '@mantine/core'
import { api, failApi, getJson, neverResolve, postJson } from '../../.storybook/mocks/api'
import { catalogueItem, discoverPage, resetTabState, searchDefaults } from '../../.storybook/mocks/discover'
import { bodyOf, clickBtn, clickRole, noRole, route, seeRole, seeRoles, seeText, textPlay, type Scope } from '../../.storybook/storyHelpers'
import { CatalogueBrowser, Results } from './CatalogueBrowser'
import { PosterSkeletons } from './PosterSkeletons'
import { POSTER_COLS_BY_DENSITY, type ViewPrefs } from './ui/viewPrefs'

const meta = {
  component: CatalogueBrowser, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { scope: 'discover-catalogue' }, parameters: { layout: 'padded', ...route('/add'), msw: discoverPage() },
} satisfies Meta<typeof CatalogueBrowser>
export default meta
type Story = StoryObj<typeof meta>

const searchStory = (query: string, check: (c: Scope) => Promise<unknown>, body?: object, auth?: 'reader'): Story => ({
  ...(body || auth ? { parameters: { ...(auth ? { auth } : {}), ...(body ? { msw: discoverPage(postJson('/recommendations/discover/search', body)) } : {}) } } : {}),
  play: async ({ canvas, userEvent }) => { await userEvent.type(await canvas.findByRole('textbox'), query); await check(canvas) },
})
const find4s = async (c: Scope, text: string | RegExp) => expect(await c.findByText(text, {}, { timeout: 4000 })).toBeVisible()
const fbStory = (fallback: string, text: RegExp, extra?: { auth?: 'reader'; button?: string }) =>
  searchStory('salt', async (c) => { await find4s(c, text); if (extra?.button) await seeRole(c, 'button', extra.button) }, { mode: 'title', items: [catalogueItem(0)], fallback }, extra?.auth)

export const Browsing: Story = {
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByRole('button', { name: /^View and add / }).length).toBeGreaterThan(5)) },
}
export const SearchResults = searchStory('salt', async (c) => { await find4s(c, '1 match'); await seeRole(c, 'button', 'View and add The Salt Cartographer') })
export const SearchByCreator = searchStory('Mio Tachibana', async (c) => { await expect(await c.findByRole('link', { name: /Mio Tachibana \(\d+\)/ }, { timeout: 4000 })).toBeVisible() })
export const NothingFound = searchStory('zzzqqq', (c) => find4s(c, 'No matches'))
export const SpellingCorrected = searchStory('salt cartogrpher', (c) => find4s(c, /Showing results for/), { mode: 'title', items: [catalogueItem(0)], correctedQuery: 'The Salt Cartographer' })
export const SmartSearchUnavailableForAdmin = fbStory('unavailable', /search by meaning needs its index/, { button: 'Download index' })
export const SmartSearchUnavailableForReader = fbStory('unavailable', /an admin can set up search by meaning/, { auth: 'reader' })
export const SmartSearchWarming = fbStory('warming', /Loading search by meaning/)
export const SmartSearchPreparing = fbStory('preparing', /Search by meaning is being set up/)
export const SmartSearchOff = fbStory('off', /search by meaning is off/)
export const FiltersPanel: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'Genres')
    await seeText(b, 'Genres and tags')
    await userEvent.keyboard('{Escape}')
    await clickBtn(canvas, userEvent, 'More filter actions')
    await seeRole(b, 'menuitem', 'Clear default')
  },
}
export const SaveFiltersAsDefault: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, 'More filter actions')
    await clickRole(b, userEvent, 'menuitem', 'Clear default')
    await seeText(b, 'Default cleared')
  },
}
export const SavedDefaultApplied: Story = {
  parameters: { msw: discoverPage(getJson('/recommendations/discover/searchdefaults', { ...searchDefaults, types: ['manhwa'], minRating: 70 })) },
  play: async ({ canvas }) => { await seeRoles(canvas, 'button', 'Type: Manhwa', 'Rating: 7.0+') },
}
export const Loading: Story = { parameters: { msw: discoverPage(http.post(api('/recommendations/discover/feed'), neverResolve)) } }
export const BrowseFailed: Story = {
  parameters: { msw: discoverPage(failApi('post', '/recommendations/discover/feed', 500, 'The catalogue is unavailable')) },
  play: textPlay('The catalogue is unavailable'),
}
export const NoLocalCatalogue: Story = {
  parameters: { msw: discoverPage(postJson('/recommendations/discover/feed', [])) },
  play: textPlay('Nothing here'),
}
export const WithIdleContent: Story = {
  args: { idle: <Text>Curated rails would sit here until somebody starts typing.</Text> },
  play: textPlay(/Curated rails would sit here/),
}
export const SearchHidden: Story = {
  args: { hideSearch: true, idle: <Text>Only the idle content, no search box.</Text> },
  play: async ({ canvas }) => { await noRole(canvas, 'textbox') },
}

const gridPrefs: ViewPrefs = { viewMode: 'grid', setViewMode: () => {}, density: 'default', setDensity: () => {}, cols: POSTER_COLS_BY_DENSITY.default }
export const ResultsGrid: StoryObj = { render: () => <Results items={Array.from({ length: 12 }, (_, i) => catalogueItem(i))} prefs={gridPrefs} seriesIdFor={() => null} onOpen={() => {}} /> }
export const ResultsList: StoryObj = { render: () => <Results items={Array.from({ length: 6 }, (_, i) => catalogueItem(i))} prefs={{ ...gridPrefs, viewMode: 'list' }} seriesIdFor={(item) => (item.providerId === '30001' ? 4 : null)} onOpen={() => {}} /> }
export const SkeletonGrid: StoryObj = { render: () => <PosterSkeletons density="default" /> }
export const SkeletonList: StoryObj = { render: () => <PosterSkeletons density="comfortable" viewMode="list" /> }
