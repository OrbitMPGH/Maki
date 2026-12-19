import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http } from 'msw'
import { api, failApi, getJson, neverResolve, postJson, readerMe, signedInAs } from '../../.storybook/mocks/api'
import { addSeriesHandlers, requestOnlyHandlers } from '../../.storybook/mocks/entry'
import { catalogue } from '../../.storybook/mocks/shared'
import { catalogueDetail, catalogueItem } from '../../.storybook/mocks/entry/fixtures'
import { bodyOf, clickBtn, isEnabled, noRole, phoneViewport, rolePlay, route, seeRole, seeRoles, seeText, textPlay, type Scope } from '../../.storybook/storyHelpers'
import { notifications } from '../lib/toast'
import { clearTabState } from '../lib/pageState'
import type { RecommendationIndexStatus } from '../api/hooks'
import AddSeriesPage from './AddSeriesPage'

const meta = {
  component: AddSeriesPage,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', ...route('/add', ['/add']), msw: addSeriesHandlers },
  beforeEach: () => {
    clearTabState()
    notifications.clean()
    for (const key of Object.keys(localStorage)) if (key.startsWith('discover-')) localStorage.removeItem(key)
  },
} satisfies Meta<typeof AddSeriesPage>

export default meta
type Story = StoryObj<typeof meta>
type Ctx = Parameters<NonNullable<Story['play']>>[0]

const at = (url: string) => route('/add', [url])
const withMsw = (...h: typeof addSeriesHandlers) => ({ msw: [...h, ...addSeriesHandlers] })
const readerMsw = (...h: typeof addSeriesHandlers) => ({ auth: 'reader', ...withMsw(...h) })
const catalogueItemFor = (id: number) => catalogueItem(catalogue[id - 1])
const detailFor = (id: number) => catalogueDetail(catalogue[id - 1])
const IRON_PETAL = 'View and add Iron Petal Academy'
const unavailableSearch = postJson('/recommendations/discover/search', { mode: 'title', items: [catalogueItemFor(9)], fallback: 'unavailable' })

const cardStory = (
  playFn: (body: Scope, ctx: Ctx) => Promise<void>,
  opts?: { btn?: string; parameters?: Story['parameters']; beforeEach?: Story['beforeEach'] },
): Story => ({
  ...(opts?.parameters ? { parameters: opts.parameters } : {}),
  ...(opts?.beforeEach ? { beforeEach: opts.beforeEach } : {}),
  play: async (ctx) => {
    await clickBtn(ctx.canvas, ctx.userEvent, opts?.btn ?? IRON_PETAL)
    await playFn(bodyOf(ctx.canvasElement), ctx)
  },
})

export const BrowsingTheCatalogue: Story = {
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Add series'); await seeRoles(canvas, 'button', IRON_PETAL, 'View Lanterns Over Kasumi') },
}

export const FromDiscoverFeed: Story = {
  parameters: { router: { path: '/add', initialEntries: [{ pathname: '/add', state: { catalogueSeed: { sort: 'popular', filters: { types: ['manhwa'] } } } }] } },
  play: rolePlay('button', 'Type: Manhwa'),
}

export const SearchResults: Story = {
  parameters: at('/add?q=Lanterns'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1 match', {}, { timeout: 5000 })).toBeVisible()
    await seeRole(canvas, 'button', 'View Lanterns Over Kasumi')
  },
}

export const SearchByTyping: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByPlaceholderText('Search by title, description, or by feel'), 'tea')
    await expect(await canvas.findByRole('button', { name: 'View and add Clockwork Tea House' }, { timeout: 5000 })).toBeVisible()
    await clickBtn(canvas, userEvent, 'Clear search')
    await expect((await canvas.findAllByRole('button', { name: /^View and add / }))[0]).toBeVisible()
  },
}

export const NoResults: Story = {
  parameters: at('/add?q=zzzzzz'),
  play: async ({ canvas }) => { await expect(await canvas.findByText('No matches', {}, { timeout: 5000 })).toBeVisible() },
}

export const CorrectedSpelling: Story = {
  parameters: { ...at('/add?q=lantrens'), ...withMsw(postJson('/recommendations/discover/search', { mode: 'title', correctedQuery: 'lanterns', items: [], fallback: null })) },
  play: async ({ canvas }) => { await expect(await canvas.findByText('lanterns', { selector: 'strong' }, { timeout: 5000 })).toBeVisible() },
}

export const CreatorMatched: Story = {
  parameters: {
    ...at('/add?q=Aoi Mizuhara'),
    ...withMsw(postJson('/recommendations/discover/search', {
      mode: 'title', items: [catalogueItemFor(1), catalogueItemFor(10)],
      credits: [{ name: 'Aoi Mizuhara', roles: ['author', 'artist'], workCount: 2 }], fallback: null,
    })),
  },
  play: async ({ canvas }) => { await expect(await canvas.findByRole('link', { name: /Aoi Mizuhara \(2\)/ }, { timeout: 5000 })).toBeVisible() },
}

export const MeaningSearchUnavailable: Story = {
  parameters: {
    ...at('/add?q=lonely lighthouse keeper'),
    ...withMsw(unavailableSearch, getJson('/settings/recommendations', {
      modelPresent: false, dumpPresent: true, vectorCount: 0, recommendableTotal: null, running: false, phase: 'idle',
      embedded: 0, scanned: 0, startedAt: null, finishedAt: null, lastEmbedded: 0, lastError: null,
      estimatedSecondsRemaining: null, prebuiltEnabled: true, prebuiltInstalledAt: null, embeddingModel: 'base',
      useFullDump: false, modelSwitching: false, modelSwitchError: null,
    } satisfies RecommendationIndexStatus)),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Title match only/, {}, { timeout: 5000 })).toBeVisible()
    await seeRole(canvas, 'button', 'Download index')
  },
}

export const MeaningSearchUnavailableForReader: Story = {
  parameters: { ...at('/add?q=lonely lighthouse keeper'), ...readerMsw(unavailableSearch, ...requestOnlyHandlers) },
  play: async ({ canvas }) => { await expect(await canvas.findByText(/an admin can set up search by meaning/, {}, { timeout: 5000 })).toBeVisible() },
}

export const FiltersOpen: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByPlaceholderText('Search by title, description, or by feel')
    await clickBtn(canvas, userEvent, 'Status')
    await clickBtn(bodyOf(canvasElement), userEvent, 'Completed')
    await seeRole(canvas, 'button', 'Reset')
  },
}

export const Loading: Story = {
  parameters: withMsw(http.post(api('/recommendations/discover/feed'), neverResolve)),
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Add series'); await expect(canvas.queryByText('Nothing here')).not.toBeInTheDocument() },
}

export const EmptyCatalogue: Story = { parameters: withMsw(postJson('/recommendations/discover/feed', [])), play: textPlay('Nothing here') }
export const BrowseFails: Story = { parameters: withMsw(failApi('post', '/recommendations/discover/feed', 500, 'The catalogue index is unavailable')), play: textPlay('The catalogue index is unavailable') }
export const RequestInsteadOfAdd: Story = { parameters: readerMsw(...requestOnlyHandlers), play: rolePlay('heading', 'Request series') }

export const DetailWithAddForm: Story = cardStory(async (body) => {
  await seeRole(body, 'dialog')
  await isEnabled(body, 'button', 'Add to library')
  await waitFor(() => expect(body.getByRole('button', { name: /^Folder/ })).toHaveTextContent('/library/manga'))
})

export const AddingASeries: Story = cardStory(async (body, { userEvent }) => {
  const add = await body.findByRole('button', { name: 'Add to library' })
  await waitFor(() => expect(add).toBeEnabled())
  await userEvent.click(add)
  await seeRole(body, 'button', 'Go to series')
  await seeText(body, 'Added Iron Petal Academy')
})

export const AddFails: Story = cardStory(async (body, { userEvent }) => {
  const add = await body.findByRole('button', { name: 'Add to library' })
  await waitFor(() => expect(add).toBeEnabled())
  await userEvent.click(add)
  await isEnabled(body, 'button', 'Add to library')
  await expect(body.queryByRole('button', { name: 'Go to series' })).not.toBeInTheDocument()
}, { parameters: withMsw(failApi('post', '/series', 409, 'That folder is not writable', 'error.series.folderNotWritable')) })

export const DetailForOwnedSeries: Story = cardStory(async (body) => {
  await seeText(body, 'In your library')
  await seeRole(body, 'button', 'View in library')
}, { btn: 'View Lanterns Over Kasumi' })

export const DetailWithoutRootFolders: Story = cardStory(async (body) => {
  await seeText(body, /There is no root folder to add series to yet/)
  await expect(body.getByRole('button', { name: 'Open library settings' })).toBeVisible()
  await noRole(body, 'button', 'Add to library')
}, { parameters: withMsw(getJson('/rootfolder', [])) })

export const AddWithoutAGrantedRootFolder: Story = cardStory(async (body) => {
  await waitFor(async () => expect(await body.findByText(/no root folder has been granted to you yet/)).toBeVisible())
}, {
  beforeEach: ({ msw }) => { msw.use(signedInAs({ ...readerMe, permissions: 'AddSeries', permissionNames: ['AddSeries'] })) },
  parameters: withMsw(getJson('/rootfolder', [])),
})

export const AddFormForAnimeAdaptedTitle: Story = cardStory(async (body) => {
  await seeText(body, 'Mark ch. 1 to 52 watched')
}, {
  parameters: withMsw(getJson('/recommendations/detail/:id', {
    ...detailFor(3), hasAnime: true, animeStart: 'Vol 1, Chap 1 (S1)', animeEnd: 'Vol 6, Chap 52 (S1)',
    animeResume: {
      animeTitle: 'Iron Petal Academy', services: ['AniList'], score: 8, basis: 'allSeasons', coveredTo: 52, resumeAt: 53,
      coveredLabel: 'Season 1', nextLabel: null, nextFrom: null, nextTo: null, inLibrarySeriesId: null,
    },
  })),
})

export const ListView: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('button', { name: IRON_PETAL })
    await userEvent.click(await canvas.findByLabelText('List view'))
    await waitFor(() => expect(canvas.getByRole('button', { name: IRON_PETAL })).toHaveClass('discover-row-action'))
  },
}

export const Mobile: Story = {
  ...phoneViewport,
  play: async ({ canvas, canvasElement }) => {
    await seeRole(canvas, 'button', IRON_PETAL)
    const tops = [...canvasElement.querySelectorAll('.cover-card')].slice(0, 3).map((c) => Math.round(c.getBoundingClientRect().top))
    await expect(tops[0]).toBe(tops[1])
    await expect(tops[2]).toBeGreaterThan(tops[0])
  },
}

export const RequestingATitle: Story = cardStory(async (body, { userEvent }) => {
  await seeText(body, 'Ask for this')
  await userEvent.type(await body.findByLabelText('From'), '1')
  await userEvent.type(await body.findByLabelText('To'), '20')
  await clickBtn(body, userEvent, 'Request series')
  await seeText(body, 'Requested Iron Petal Academy', 'An admin decides where it lands and what gets downloaded.')
}, { parameters: readerMsw(getJson('/requests', [])) })

export const RequestAlreadyPending: Story = cardStory(async (body) => { await seeText(body, 'Requested') }, {
  btn: 'View and add Grave Robber of the Seventh Hall', parameters: readerMsw(...requestOnlyHandlers),
})

export const RequestWasRejected: Story = cardStory(async (body) => {
  await seeText(body, 'Your last request was rejected: Already coming through another title.')
  await seeRole(body, 'button', 'Request series')
}, { btn: 'View and add Neon Shrine Maiden', parameters: readerMsw(...requestOnlyHandlers) })

export const RequestFails: Story = cardStory(async (body, { userEvent }) => {
  await clickBtn(body, userEvent, 'Request series')
  await isEnabled(body, 'button', 'Request series')
  await expect(body.queryByText('Requested Iron Petal Academy')).not.toBeInTheDocument()
}, { parameters: readerMsw(getJson('/requests', []), failApi('post', '/requests', 409, 'You already asked for this title')) })

export const DensityHasItsOwnButton: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const density = await canvas.findByRole('button', { name: 'Density' })
    const more = await canvas.findAllByRole('button', { name: /^More (options|filter actions)$/ })
    await expect(more).toHaveLength(1)
    const glyph = (b: HTMLElement) => b.querySelector('svg path')?.getAttribute('d')
    await expect(glyph(density)).toBeTruthy()
    await expect(glyph(density)).not.toBe(glyph(more[0]))
    await userEvent.click(density)
    await seeRole(bodyOf(canvasElement), 'menuitem', 'Compact')
  },
}
