import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getJson } from '../.storybook/mocks/api'
import { metadataSettings, setupStatus, uiSettings } from '../.storybook/mocks/shared'
import { noRole, phoneViewport, rolePlay, route, seeRole, seeText } from '../.storybook/storyHelpers'
import App from './App'
import * as ActivityStories from './pages/ActivityPage.stories'
import * as AddSeriesStories from './pages/AddSeriesPage.stories'
import * as CreatorStories from './pages/CreatorPage.stories'
import * as DiscoverStories from './pages/DiscoverPage.stories'
import * as HealthStories from './pages/HealthPage.stories'
import * as PageConversionStories from './pages/PageConversionWizardPage.stories'
import * as HomeStories from './pages/HomePage.stories'
import * as ImportStories from './pages/ImportPage.stories'
import * as LibraryStories from './pages/LibraryPage.stories'
import * as NotificationsStories from './pages/NotificationsPage.stories'
import * as ReaderStories from './pages/reader/ReaderPage.stories'
import * as RequestsStories from './pages/RequestsPage.stories'
import * as ScrobbleStories from './pages/ScrobblePage.stories'
import * as SeriesStories from './pages/SeriesDetailPage.stories'
import * as SettingsStories from './pages/SettingsPage.stories'
import * as StatsStories from './pages/StatsPage.stories'

const meta = { component: App, tags: ['ai-generated'], parameters: { layout: 'fullscreen' } } satisfies Meta<typeof App>
export default meta
type Story = StoryObj<typeof meta>
type Handlers = NonNullable<Story['parameters']>['msw']
type Hook = (context: Parameters<NonNullable<Extract<Story['beforeEach'], (...args: never[]) => unknown>>>[0]) => unknown
type StoryLike = { parameters?: Story['parameters']; beforeEach?: unknown }

const mocksOf = (page: { default: StoryLike }, story: StoryLike): Handlers[] =>
  (story.parameters?.msw ?? page.default.parameters?.msw ?? []) as Handlers[]
const hooksOf = (page: { default: StoryLike }, story: StoryLike): Hook[] =>
  [page.default.beforeEach, story.beforeEach].flat().filter((h): h is Hook => typeof h === 'function')

const mirror = (
  path: string,
  page: { default: StoryLike },
  story: StoryLike,
  extra: Handlers[] = [],
  params?: Record<string, unknown>,
  play?: Story['play'],
): Story => ({
  parameters: { ...route(path), msw: [...extra, ...mocksOf(page, story)], ...params },
  beforeEach: async (context) => {
    const cleanups: (() => unknown)[] = []
    for (const hook of hooksOf(page, story)) {
      const cleanup = await hook(context)
      if (typeof cleanup === 'function') cleanups.push(cleanup as () => unknown)
    }
    return async () => {
      for (const cleanup of cleanups.reverse()) await cleanup()
    }
  },
  ...(play ? { play } : {}),
})

const home = (extra?: Handlers[], params?: Record<string, unknown>, play?: Story['play']) =>
  mirror('/home', HomeStories, HomeStories.Default, extra, params, play)
const library = (extra?: Handlers[], params?: Record<string, unknown>, play?: Story['play']) =>
  mirror('/library', LibraryStories, LibraryStories.Grid, extra, params, play)

const dumpMissing: Handlers[] = [
  getJson('/settings/metadata', { ...metadataSettings, dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null }),
]
const gateHeading = 'Getting the metadata database ready'

export const Home: Story = home(undefined, undefined, rolePlay('link', /library/i))
export const StartPageRedirect: Story = mirror('/', LibraryStories, LibraryStories.Grid, [
  getJson('/settings/ui', { ...uiSettings, startPage: 'library' }),
])
export const Library: Story = library()
export const LibraryArchived: Story = mirror('/library/archived', LibraryStories, LibraryStories.ArchivedView)
export const Series: Story = mirror('/series/1', SeriesStories, SeriesStories.Ongoing)
export const AddSeries: Story = mirror('/add', AddSeriesStories, AddSeriesStories.BrowsingTheCatalogue)
export const Creator: Story = mirror('/creator/Aoi%20Mizuhara', CreatorStories, CreatorStories.Default)
export const Discover: Story = mirror('/discover', DiscoverStories, DiscoverStories.Browse)
export const DiscoverRecommended: Story = mirror('/discover/recommended', DiscoverStories, DiscoverStories.Recommended)
export const DiscoverTaste: Story = mirror('/discover/taste', DiscoverStories, DiscoverStories.YourTaste)
export const DiscoverShortlist: Story = mirror('/discover/shortlist', DiscoverStories, DiscoverStories.Shortlist)
export const Import: Story = mirror('/import', ImportStories, ImportStories.BeforeScanning)
export const Activity: Story = mirror('/activity', ActivityStories, ActivityStories.Default)
export const Requests: Story = mirror('/requests', RequestsStories, RequestsStories.PendingQueue)
export const Scrobble: Story = mirror('/scrobble', ScrobbleStories, ScrobbleStories.Default)
export const Stats: Story = mirror('/stats', StatsStories, StatsStories.Default)
export const Notifications: Story = mirror('/notifications', NotificationsStories, NotificationsStories.Default)
export const Settings: Story = mirror('/settings', SettingsStories, SettingsStories.AdminAllTabs)
export const Health: Story = mirror('/health', HealthStories, HealthStories.Healthy)
export const PageConversion: Story = mirror('/settings/page-conversion', PageConversionStories, PageConversionStories.Plan)
export const FirstRun: Story = home([getJson('/settings/setup', { ...setupStatus, completed: false })])
export const SignedOut: Story = { parameters: { ...route('/library'), auth: 'signedOut' }, play: rolePlay('heading', /sign in/i) }

export const NotFound: Story = {
  parameters: route('/no/such/page'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: /page not found/i })).toBeVisible()
  },
}

export const AsReader: Story = library(undefined, { auth: 'reader' }, async ({ canvas }) => {
  await canvas.findByRole('link', { name: /library/i })
  await expect(canvas.queryByRole('button', { name: /health issues/i })).not.toBeInTheDocument()
})

export const GateKeepsHomeClosed: Story = home(dumpMissing, undefined, async ({ canvas }) => {
  await seeRole(canvas, 'heading', gateHeading)
  await expect(await canvas.findByRole('link', { name: 'Open settings' })).toHaveAttribute('href', '/settings?tab=library&s=metadata')
  await expect(await canvas.findByRole('link', { name: 'Open health' })).toHaveAttribute('href', '/health')
})

export const GateLetsAdminsIntoSettings: Story = mirror('/settings', SettingsStories, SettingsStories.AdminAllTabs, dumpMissing, undefined, async ({ canvas }) => {
  await seeRole(canvas, 'tab', 'Library')
  await noRole(canvas, 'heading', gateHeading)
})

export const GateLetsAdminsIntoHealth: Story = mirror('/health', HealthStories, HealthStories.Healthy, dumpMissing, undefined, async ({ canvas }) => {
  await seeText(canvas, 'System checks')
  await noRole(canvas, 'heading', gateHeading)
})

export const GateKeepsSettingsClosedToReaders: Story = mirror('/settings', SettingsStories, SettingsStories.AdminAllTabs, dumpMissing, { auth: 'reader' }, async ({ canvas }) => {
  await seeRole(canvas, 'heading', gateHeading)
  await noRole(canvas, 'link', 'Open settings')
})

export const GateLetsReadersRead: Story = mirror('/read/1132', ReaderStories, ReaderStories.PagedManga, dumpMissing, { auth: 'reader' }, async ({ canvas }) => {
  await seeRole(canvas, 'img', 'Chapter 132 - page 6')
  await noRole(canvas, 'heading', gateHeading)
})

export const MobileNavOpen: Story = {
  ...home(undefined, phoneViewport.parameters),
  globals: phoneViewport.globals,
  play: async ({ canvas, canvasElement, userEvent }) => {
    const burger = await canvas.findByRole('button', { name: /menu/i })
    await userEvent.click(burger)
    await waitFor(() => expect(burger).toHaveAttribute('aria-expanded', 'true'))
    await expect((await within(canvasElement).findAllByRole('link', { name: /settings/i }))[0]).toBeVisible()
  },
}
