import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../.storybook/mocks/api'
import { metadataSettings, setupStatus, uiSettings } from '../.storybook/mocks/shared'
import { onPhone } from '../.storybook/phone'
import { expectPicked } from '../.storybook/selectionBar'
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

/**
 * The whole app at each route: shell, navigation, header actions and the page. The page stories are
 * where states are explored; these show how each page sits in the chrome, and each one takes its
 * mocks from the page story it mirrors, so changing that story's data changes this one too.
 */
const meta = {
  component: App,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
} satisfies Meta<typeof App>

export default meta
type Story = StoryObj<typeof meta>

type Handlers = NonNullable<Story['parameters']>['msw']
type Hook = (context: Parameters<NonNullable<Extract<Story['beforeEach'], (...args: never[]) => unknown>>>[0]) => unknown
type StoryLike = { parameters?: Story['parameters']; beforeEach?: unknown }

/**
 * The page story's mocks: its own `msw` if it sets one, else its file's. Storybook replaces a
 * file-level `msw` with a story-level one rather than merging, so that is the set the page story
 * actually renders with. Pages whose stories set none run on the global mocks, as these do anyway.
 */
const mocksOf = (page: { default: StoryLike }, story: StoryLike): Handlers[] =>
  (story.parameters?.msw ?? page.default.parameters?.msw ?? []) as Handlers[]

/** The file's then the story's `beforeEach` (seeded prefs, layered inbox handlers), as Storybook runs them. */
const hooksOf = (page: { default: StoryLike }, story: StoryLike): Hook[] =>
  [page.default.beforeEach, story.beforeEach].flat().filter((hook): hook is Hook => typeof hook === 'function')

/**
 * The app at `path`, set up exactly as the page story it mirrors (mocks and `beforeEach`), so a change
 * to that story shows here too. Extra handlers go first and win.
 */
const mirror = (path: string, page: { default: StoryLike }, story: StoryLike, extra: Handlers[] = []): Story => ({
  parameters: { router: { initialEntries: [path] }, msw: [...extra, ...mocksOf(page, story)] },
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
})

const home = (extra?: Handlers[]) => mirror('/home', HomeStories, HomeStories.Default, extra)
const library = (extra?: Handlers[]) => mirror('/library', LibraryStories, LibraryStories.Grid, extra)

export const Home: Story = {
  ...home(),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /library/i })).toBeVisible()
  },
}
// `/` is a redirect, not a page; with the start page set to Library it lands there.
export const StartPageRedirect: Story = mirror('/', LibraryStories, LibraryStories.Grid, [
  http.get(api('/settings/ui'), () => HttpResponse.json({ ...uiSettings, startPage: 'library' })),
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
export const PageConversion: Story = mirror(
  '/settings/page-conversion',
  PageConversionStories,
  PageConversionStories.Plan,
)
export const NotFound: Story = {
  parameters: { router: { initialEntries: ['/no/such/page'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: /page not found/i })).toBeVisible()
  },
}

export const AsReader: Story = {
  ...library(),
  parameters: { ...library().parameters, auth: 'reader' },
  play: async ({ canvas }) => {
    await canvas.findByRole('link', { name: /library/i })
    // Admin-only header action.
    await expect(canvas.queryByRole('button', { name: /health issues/i })).not.toBeInTheDocument()
  },
}

export const SignedOut: Story = {
  parameters: { router: { initialEntries: ['/library'] }, auth: 'signedOut' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: /sign in/i })).toBeVisible()
  },
}

// Without the MangaBaka database everyone can still read, admins can still open Settings and Health,
// and every other route, "/" included, shows the gate instead.
const dumpMissing: Handlers[] = [
  http.get(api('/settings/metadata'), () =>
    HttpResponse.json({ ...metadataSettings, dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null }),
  ),
]
const gateHeading = 'Getting the metadata database ready'

export const GateKeepsHomeClosed: Story = {
  ...home(dumpMissing),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: gateHeading })).toBeVisible()
    await expect(await canvas.findByRole('link', { name: 'Open settings' })).toHaveAttribute(
      'href',
      '/settings?tab=library&s=metadata',
    )
    await expect(await canvas.findByRole('link', { name: 'Open health' })).toHaveAttribute('href', '/health')
  },
}

export const GateLetsAdminsIntoSettings: Story = {
  ...mirror('/settings', SettingsStories, SettingsStories.AdminAllTabs, dumpMissing),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('tab', { name: 'Library' })).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: gateHeading })).toBeNull()
  },
}

export const GateLetsAdminsIntoHealth: Story = {
  ...mirror('/health', HealthStories, HealthStories.Healthy, dumpMissing),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('System checks')).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: gateHeading })).toBeNull()
  },
}

export const GateKeepsSettingsClosedToReaders: Story = {
  ...mirror('/settings', SettingsStories, SettingsStories.AdminAllTabs, dumpMissing),
  parameters: { ...mirror('/settings', SettingsStories, SettingsStories.AdminAllTabs, dumpMissing).parameters, auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: gateHeading })).toBeVisible()
    await expect(canvas.queryByRole('link', { name: 'Open settings' })).toBeNull()
  },
}

export const GateLetsReadersRead: Story = {
  ...mirror('/read/1132', ReaderStories, ReaderStories.PagedManga, dumpMissing),
  parameters: { ...mirror('/read/1132', ReaderStories, ReaderStories.PagedManga, dumpMissing).parameters, auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: gateHeading })).toBeNull()
  },
}

export const FirstRun: Story = home([
  http.get(api('/settings/setup'), () => HttpResponse.json({ ...setupStatus, completed: false })),
])

type Size = Parameters<typeof onPhone>[0]
type Context = Parameters<NonNullable<Story['play']>>[0]

/** A mirrored story on a phone. */
const phoneSized = (story: Story, size?: Size): Story => ({
  ...story,
  globals: onPhone(size).globals,
  parameters: { ...story.parameters, ...onPhone(size).parameters },
})

/** A phone has a bar at the bottom in place of the sidebar and its menu button, and the account at the top. */
export const OnAPhone: Story = {
  ...phoneSized(home()),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const bar = within(await canvas.findByRole('navigation', { name: 'Main' }))
    await expect(canvasElement.querySelector('#app-navbar')).toBeNull()
    await expect(canvas.getByRole('link', { name: 'Go to start page' })).toHaveAttribute('href', '/')
    await expect(await canvas.findByRole('button', { name: /^Account menu, / })).toBeVisible()
    await userEvent.click(bar.getByRole('button', { name: /^Menu/ }))
    const menu = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Menu' }))
    await waitFor(() => expect(menu.getByRole('link', { name: /^Settings/ })).toBeVisible())
  },
}

const foldedSidebar = (story: Story): Story => ({
  ...story,
  beforeEach: async (context) => {
    const cleanup = await (story.beforeEach as Hook)(context)
    localStorage.setItem('sidebar-collapsed', '1')
    return cleanup as () => Promise<void>
  },
})

export const FoldedSidebarOpen: Story = {
  ...foldedSidebar(home()),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const burger = await canvas.findByRole('button', { name: /^Menu/ })
    await userEvent.click(burger)
    await waitFor(() => expect(burger).toHaveAttribute('aria-expanded', 'true'))
    await expect(canvasElement.querySelector('.phone-bar')).toBeNull()
    await expect(canvas.getByRole('link', { name: 'Settings' })).toBeVisible()
  },
}

/** Escape shuts what is on top: first the drawer, and only then the picking under it. */
export const EscapeShutsTheDrawerFirst: Story = {
  ...foldedSidebar(mirror('/library', LibraryStories, LibraryStories.TableSelectRangeWithShift)),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    await userEvent.click(await canvas.findByRole('button', { name: /^select$/i }))
    await waitFor(() => expect(canvasElement.querySelectorAll('.library-table-body [data-col="status"]').length).toBeGreaterThan(1))
    await userEvent.click(canvasElement.querySelectorAll('.library-table-body [data-col="status"]')[1])
    await expectPicked(canvasElement, '1 selected')

    const burger = await canvas.findByRole('button', { name: /^Menu/ })
    await userEvent.click(burger)
    await waitFor(() => expect(burger).toHaveAttribute('aria-expanded', 'true'))
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(burger).toHaveAttribute('aria-expanded', 'false'))
    await expectPicked(canvasElement, '1 selected')

    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(within(document.body).queryByRole('toolbar', { name: /^Selected / })).toBeNull())
  },
}

/**
 * Scrolled to its end, the page's lowest button, link or field lies above what stands at the bottom of a
 * phone. Pages whose main button is their last one would otherwise end under the bar.
 */
async function expectEndAboveTheBar(canvasElement: HTMLElement) {
  const main = canvasElement.querySelector<HTMLElement>('#main')!
  const bar = canvasElement.querySelector<HTMLElement>('.phone-bar')!
  await waitFor(() => {
    window.scrollTo(0, document.documentElement.scrollHeight)
    expect(Math.ceil(window.scrollY + window.innerHeight)).toBeGreaterThanOrEqual(document.documentElement.scrollHeight)
    // Folded or not, the page keeps the strip's room.
    const strip = canvasElement.querySelector('.last-chapter-dock:not([data-away])')
    const top = (strip ?? bar).getBoundingClientRect().top
    const lowest = [...main.querySelectorAll<HTMLElement>('a[href], button, input, select, textarea')]
      .filter((el) => el.checkVisibility() && el.getBoundingClientRect().height > 1)
      .map((el) => ({ el, bottom: el.getBoundingClientRect().bottom }))
      .sort((a, b) => b.bottom - a.bottom)[0]
    expect(lowest, 'a button or link on the page').toBeDefined()
    expect(lowest.bottom, lowest.el.outerHTML.slice(0, 120)).toBeLessThanOrEqual(top)
  })
}

const endsAboveTheBar = (story: Story, size: Size, ready: (context: Context) => Promise<unknown>): Story => ({
  ...phoneSized(story, size),
  play: async (context) => {
    await ready(context)
    await expectEndAboveTheBar(context.canvasElement)
  },
})

const settings = mirror('/settings?tab=integrations', SettingsStories, SettingsStories.IntegrationsTab)
const settingsReady = async ({ canvas }: Context) => {
  await canvas.findByRole('heading', { name: 'Suwayomi' })
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Save' }).length).toBeGreaterThan(0))
}
export const SettingsEndsAboveTheBar = endsAboveTheBar(settings, 'phone', settingsReady)
export const SettingsEndsAboveTheBarOnASmallPhone = endsAboveTheBar(settings, 'smallPhone', settingsReady)

const addReady = ({ canvas }: Context) => canvas.findByRole('button', { name: 'View and add Iron Petal Academy' })
export const AddSeriesEndsAboveTheBar = endsAboveTheBar(AddSeries, 'phone', addReady)
export const AddSeriesEndsAboveTheBarOnASmallPhone = endsAboveTheBar(AddSeries, 'smallPhone', addReady)

/** The form to add a series is a window, and stands over the bar. */
export const AddFormStandsOverTheBar: Story = {
  ...phoneSized(AddSeries, 'smallPhone'),
  play: async (context) => {
    await AddSeriesStories.DetailWithAddForm.play!(context as never)
    const add = within(context.canvasElement.ownerDocument.body).getByRole('button', { name: 'Add to library' })
    add.scrollIntoView({ block: 'nearest' })
    await waitFor(() => {
      const box = add.getBoundingClientRect()
      expect(box.bottom).toBeLessThanOrEqual(window.innerHeight)
      expect(add.contains(document.elementFromPoint(box.left + box.width / 2, box.bottom - 4))).toBe(true)
    })
  },
}

const importReady = async (context: Context) => {
  const body = within(context.canvasElement.ownerDocument.body)
  const { canvas, userEvent } = context
  await userEvent.click(await canvas.findByRole('button', { name: /^Root folder/ }))
  await userEvent.click(await body.findByRole('menuitemradio', { name: '/library/manga' }))
  await userEvent.click(await canvas.findByRole('button', { name: 'Scan' }))
  await canvas.findByText('Moth Orchard')
}
export const ImportEndsAboveTheBar = endsAboveTheBar(Import, 'phone', importReady)
export const ImportEndsAboveTheBarOnASmallPhone = endsAboveTheBar(Import, 'smallPhone', importReady)

const conversionReady = ({ canvasElement }: Context) =>
  waitFor(() => expect(canvasElement.querySelector('.pc-plan-footer button')).toBeVisible())
export const PageConversionEndsAboveTheBar = endsAboveTheBar(PageConversion, 'phone', conversionReady)
export const PageConversionEndsAboveTheBarOnASmallPhone = endsAboveTheBar(PageConversion, 'smallPhone', conversionReady)

const requestsReady = ({ canvas }: Context) => canvas.findByText('Starlit Ferry')
export const RequestsEndAboveTheBar = endsAboveTheBar(Requests, 'phone', requestsReady)
export const RequestsEndAboveTheBarOnASmallPhone = endsAboveTheBar(Requests, 'smallPhone', requestsReady)
