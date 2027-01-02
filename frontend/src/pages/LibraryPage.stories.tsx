import { useContext, useEffect, useMemo } from 'react'
import { UNSAFE_NavigationContext, useLocation, useNavigate } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, spyOn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { archivedLibraryHandlers, libraryHandlers, librarySeries, savedFilters, seedLibraryPrefs } from '../../.storybook/mocks/library'
import { getConnectivity, onConnectivityChange, setConnectivity } from '../lib/connectivity'
import { expectPicked } from '../../.storybook/selectionBar'
import type { SavedFilterDto, SeriesDto } from '../api/types'
import LibraryPage from './LibraryPage'

const meta = {
  component: LibraryPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { initialEntries: ['/library'] },
    // Home answers /series and /rootfolder first in the shared defaults, so the library set rides along here.
    msw: libraryHandlers,
  },
  beforeEach: () => seedLibraryPrefs(),
} satisfies Meta<typeof LibraryPage>

export default meta
type Story = StoryObj<typeof meta>

const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

/** The address and the browser's Back, beside the page. */
function BackAndAddress() {
  const navigate = useNavigate()
  return (
    <>
      <LocationProbe />
      <button type="button" onClick={() => void navigate(-1)}>
        Browser back
      </button>
    </>
  )
}
const withBack: Story['decorators'] = [
  (Story) => (
    <>
      <BackAndAddress />
      <Story />
    </>
  ),
]

function LocationProbe() {
  const { search } = useLocation()
  return <output data-testid="location" hidden>{search}</output>
}

export const Grid: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })).toBeVisible()
    // Unfiltered, the figure strip carries the total and the toolbar shows no count.
    expect(canvas.queryByText(/^\d+ of 14$/)).toBeNull()
  },
}

/**
 * The Archived view: three archived cards, one with files removed and one with chapters read past.
 * Each card keeps its rating, date and badges on one wrapping line, and the library's shelves stand
 * above it with Archived open.
 */
export const ArchivedView: Story = {
  args: { scope: 'archived' },
  parameters: { router: { path: '/library/archived', initialEntries: ['/library/archived'] }, msw: archivedLibraryHandlers },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('link', { name: /The Ninth Kitchen/ })).toBeVisible()
    await expect(await canvas.findByRole('link', { name: /Paper Moon Detective/ })).toBeVisible()
    await expect(canvas.queryByRole('link', { name: /Lanterns Over Kasumi/ })).toBeNull()
    await waitFor(() => expect(canvas.getAllByText(/^Archived \w+ \d+, \d{4}$/)).toHaveLength(3))
    await expect(await canvas.findByText('Files removed', { selector: '.mantine-Badge-label' })).toBeVisible()
    await expect(await canvas.findByText('2 skipped')).toBeVisible()
    const facts = [...canvasElement.querySelectorAll('.archived-card-facts')]
    await expect(facts).toHaveLength(3)
    for (const line of facts) await expect(line.textContent).toMatch(/Archived \w+ \d+, \d{4}/)
    await expect(canvas.queryByText(/^Read \d+ of \d+$/)).toBeNull()
    await expect(canvas.getByRole('button', { name: /^Archived/ })).toHaveAttribute('aria-pressed', 'true')
    await expect(canvas.getByRole('button', { name: /^Ongoing and behind/ })).toHaveAttribute('aria-pressed', 'false')
  },
}

export const ArchivedViewList: Story = {
  args: { scope: 'archived' },
  parameters: { router: { path: '/library/archived', initialEntries: ['/library/archived'] }, msw: archivedLibraryHandlers },
  beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.archived-row')).toHaveLength(3))
  },
}

export const ArchivedRestoreAsksAboutFiles: Story = {
  args: { scope: 'archived' },
  parameters: { router: { path: '/library/archived', initialEntries: ['/library/archived'] }, msw: archivedLibraryHandlers },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Under the Willow Gate/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'Actions for Under the Willow Gate' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Restore to library' }))
    const dialog = await body(canvasElement).findByRole('dialog')
    await expect(await within(dialog).findByText('Download the 75 removed chapters again?')).toBeVisible()
  },
}

export const NothingArchived: Story = {
  args: { scope: 'archived' },
  parameters: { router: { path: '/library/archived', initialEntries: ['/library/archived'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing archived')).toBeVisible()
  },
}

// Every API response flips connectivity back to online, so the offline story pins it while mounted.
function ForceOffline({ children }: { children: React.ReactNode }) {
  useEffect(() => {
    const pin = () => {
      if (getConnectivity() === 'online') setConnectivity('offline')
    }
    pin()
    const stop = onConnectivityChange(pin)
    return () => {
      stop()
      setConnectivity('online')
    }
  }, [])
  return <>{children}</>
}

/** Offline with nothing on this device: every card is dimmed and says it is not available. */
export const OfflineNothingSaved: Story = {
  decorators: [(Story) => <ForceOffline><Story /></ForceOffline>],
  play: async ({ canvas }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await waitFor(() => expect(canvas.getAllByText('Not available offline').length).toBeGreaterThan(5))
  },
}

export const ListView: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.series-row')).toHaveLength(14))
  },
}

export const TableView: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'table' }),
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('table', { name: 'Library' })
    await waitFor(() => expect(canvasElement.querySelectorAll('.library-table-body > [role="row"]')).toHaveLength(14))
    await waitFor(() => expect(canvas.getAllByRole('columnheader').map((h) => h.textContent)).toEqual([
      'Title', 'Status', 'Chapters', 'Unread', 'Last read', 'Latest release', 'Size on disk', 'Sources',
    ]))
  },
}

/** A header with a Library sort sets it; clicking it again reverses it. Sources has no sort and is not a button. */
export const TableHeaderSorts: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'table' }),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    await userEvent.click(await canvas.findByRole('button', { name: 'Title' }))
    const title = () => canvas.getAllByRole('columnheader').find((h) => h.textContent === 'Title')
    await waitFor(() => expect(title()).toHaveAttribute('aria-sort', 'ascending'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Title' }))
    await waitFor(() => expect(title()).toHaveAttribute('aria-sort', 'descending'))
    expect(canvas.queryByRole('button', { name: 'Sources' })).toBeNull()
  },
}

export const TableColumnPicker: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'table' }),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    await userEvent.click(await canvas.findByRole('button', { name: 'Columns' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Columns' })
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Tags' }))
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Size on disk' }))
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Move Tags up' }))
    await waitFor(() =>
      expect(JSON.parse(localStorage.getItem('library-table-columns') ?? '[]')).toEqual([
        'status', 'chapters', 'unread', 'lastRead', 'released', 'tags', 'sources',
      ]),
    )
    await waitFor(() => expect(canvas.getAllByRole('columnheader').at(-2)?.textContent).toBe('Tags'))
  },
}

export const TableColumnResize: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'table' }),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    const box = (col: string) => canvasElement.querySelector(`.library-table-th[data-col="${col}"]`)!.getBoundingClientRect()
    const rowBox = (col: string) =>
      canvasElement.querySelector(`.library-table-body > [role="row"] [data-col="${col}"]`)!.getBoundingClientRect()
    const stored = () => JSON.parse(localStorage.getItem('library-table-widths') ?? '{}')
    const titleWidth = box('title').width
    const statusLeft = box('status').left

    // Shrinking Title pins it and pulls every column after it left, rows included.
    ;(await canvas.findByRole('separator', { name: 'Resize Title column' })).focus()
    await userEvent.keyboard('{ArrowLeft}')
    await waitFor(() => expect(stored().title).toBeLessThan(Math.round(titleWidth)))
    const shrunk = Math.round(titleWidth) - stored().title
    await waitFor(() => expect(box('status').left).toBeCloseTo(statusLeft - shrunk, 0))
    await waitFor(() => expect(rowBox('status').left).toBeCloseTo(statusLeft - shrunk, 0))

    // Widening Status pushes the next column right and leaves Status where it is.
    const chaptersLeft = box('chapters').left
    const status = await canvas.findByRole('separator', { name: 'Resize Status column' })
    status.focus()
    await userEvent.keyboard('{ArrowRight}{ArrowRight}')
    await waitFor(() => expect(stored().status).toBe(160))
    await waitFor(() => expect(box('chapters').left).toBeCloseTo(chaptersLeft + 32, 0))
    await waitFor(() => expect(box('status').left).toBeCloseTo(statusLeft - shrunk, 0))

    // Double-click resets: Status to its default, Title back to filling the row.
    await userEvent.dblClick(status)
    await userEvent.dblClick(await canvas.findByRole('separator', { name: 'Resize Title column' }))
    await waitFor(() => expect(localStorage.getItem('library-table-widths')).toBeNull())
    await waitFor(() => expect(box('status').left).toBeCloseTo(statusLeft, 0))
  },
}

export const TableSelectRangeWithShift: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'table' }),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    await userEvent.click(await canvas.findByRole('button', { name: /^select$/i }))
    const rows = () => [...canvasElement.querySelectorAll<HTMLElement>('.library-table-body > [role="row"]')]
    await waitFor(() => expect(rows().length).toBe(14))
    await userEvent.click(rows()[1].querySelector('[data-col="status"]')!)
    await expectPicked(canvasElement, '1 selected')
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(rows()[4].querySelector('[data-col="status"]')!)
    await userEvent.keyboard('{/Shift}')
    await expectPicked(canvasElement, '4 selected')
    await waitFor(() => expect(rows()[0]).not.toHaveAttribute('data-selected'))
  },
}

export const TableViewFromTheLink: Story = {
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Story />
      </>
    ),
  ],
  parameters: { router: { initialEntries: ['/library?view=table'] } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    // The link does not change what this browser remembers.
    expect(localStorage.getItem('library-view')).toBeNull()
    await userEvent.click(await canvas.findByRole('radio', { name: 'List view' }))
    const probe = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')
    await waitFor(() => expect(probe()?.textContent).toBe('?view=list'))
  },
}

function Visits() {
  const navigate = useNavigate()
  return (
    <>
      <button type="button" onClick={() => void navigate('/library?q=kasumi')}>
        Follow a link
      </button>
      <button type="button" onClick={() => void navigate(-1)}>
        Browser back
      </button>
    </>
  )
}

/** Back shows what that visit held, its view included, whatever was picked since. */
export const BackRestoresTheView: Story = {
  parameters: { router: { initialEntries: ['/library?view=table'] } },
  decorators: [
    (Story) => (
      <>
        <Visits />
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    await userEvent.click(canvas.getByRole('button', { name: 'Follow a link' }))
    await expect(await canvas.findByText('1 of 14')).toBeVisible()
    await userEvent.click(await canvas.findByRole('radio', { name: 'List view' }))
    await waitFor(() => expect(canvas.queryByRole('table', { name: 'Library' })).toBeNull())
    await userEvent.click(canvas.getByRole('button', { name: 'Browser back' }))
    await expect(await canvas.findByRole('table', { name: 'Library' })).toBeVisible()
    await waitFor(() => expect(canvas.queryByText('1 of 14')).toBeNull())
  },
}

/** Grouped by status from a link: one header per status, and a fold is remembered by the browser. */
export const GroupedByStatus: Story = {
  parameters: { router: { initialEntries: ['/library?groupBy=status'] } },
  play: async ({ canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('.library-groups')).not.toBeNull())
    const groups = within(canvasElement.querySelector<HTMLElement>('.library-groups')!)
    const ongoing = await groups.findByRole('button', { name: /^Ongoing/ })
    await waitFor(() => expect(ongoing).toHaveAttribute('aria-expanded', 'true'))
    const cards = () => canvasElement.querySelectorAll('.cover-card').length
    await waitFor(() => expect(cards()).toBe(14))
    await userEvent.click(ongoing)
    await waitFor(() => expect(ongoing).toHaveAttribute('aria-expanded', 'false'))
    await waitFor(() => expect(cards()).toBeLessThan(14))
    await waitFor(() => expect(JSON.parse(localStorage.getItem('library-collapsed-groups') ?? '[]')).toEqual(['status:Ongoing']))
  },
}

/** By tag, a series with two tags is listed under both, and untagged series close the list. */
export const GroupedByTagInTable: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'table', page: { 'group-by': 'tag' } }),
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('table', { name: 'Library' })
    const names = () => [...canvasElement.querySelectorAll('.library-group-name')].map((n) => n.textContent)
    await waitFor(() =>
      expect(names()).toEqual(['Comfort reads', 'Favourites', 'Shared with Sam', 'To re-read', 'Waiting for volume', 'No tag']),
    )
    await waitFor(() => expect(canvas.getAllByRole('link', { name: /Lanterns Over Kasumi/ })).toHaveLength(2))
  },
}

export const GroupByWritesTheLink: Story = {
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'Group by' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitemradio', { name: 'Type' }))
    const probe = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')
    await waitFor(() => expect(probe()?.textContent).toContain('groupBy=type'))
    await expect(await canvas.findByRole('button', { name: /^Manga/ })).toBeVisible()
  },
}

const replaced = fn()

/** A router that has already gone to a series while the page it leaves is still up, as during a page transition. */
function LeavingForSeries({ children }: { children: React.ReactNode }) {
  const context = useContext(UNSAFE_NavigationContext)
  const value = useMemo(
    () => ({
      ...context,
      navigator: { ...context.navigator, replace: replaced, location: { pathname: '/series/1' } },
    }),
    [context],
  )
  return <UNSAFE_NavigationContext.Provider value={value}>{children}</UNSAFE_NavigationContext.Provider>
}

export const TypingThenLeavingKeepsTheClick: Story = {
  decorators: [
    (Story) => (
      <LeavingForSeries>
        <Story />
      </LeavingForSeries>
    ),
  ],
  beforeEach: () => {
    replaced.mockClear()
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Filter library…' }), 'kasumi')
    await expect(await canvas.findByText('1 of 14')).toBeVisible()
    await new Promise((done) => setTimeout(done, 100))
    await expect(replaced).not.toHaveBeenCalled()
  },
}

export const DensityChoiceIsKept: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Compact' }))
    await waitFor(() => expect(localStorage.getItem('library-density')).toBe('compact'))

    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    const compact = await body(canvasElement).findByRole('menuitem', { name: 'Compact' })
    await waitFor(() => expect(compact).toHaveAttribute('aria-current', 'true'))
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/series'), () => neverResolve()), ...libraryHandlers] },
}

export const LoadError: Story = {
  parameters: { msw: [http.get(api('/series'), () => failWith(500, 'The database is locked')), ...libraryHandlers] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Failed to load library')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
    // Nothing is known, so no figure says 0.
    await expect(canvasElement.querySelector('.library-index-metrics')).toBeNull()
  },
}

export const EmptyLibrary: Story = {
  parameters: { msw: [http.get(api('/series'), () => HttpResponse.json([])), ...libraryHandlers] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Your library is empty')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: /Import a folder/ })).toBeVisible()
  },
}

export const NoReadTracking: Story = {
  parameters: { msw: [http.get(api('/reader/used'), () => HttpResponse.json({ used: false })), ...libraryHandlers] },
}

export const ReaderView: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await expect(await canvas.findByRole('link', { name: 'Request series' })).toBeVisible()
    await expect(canvas.queryByRole('link', { name: 'Add series' })).not.toBeInTheDocument()
  },
}

export const PhoneLayout: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('button', { name: 'Filters' })).toBeVisible()
    // Two posters a row at Default density: the third card starts a new row.
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    const cards = [...canvasElement.querySelectorAll('.cover-card')].slice(0, 3)
    const tops = cards.map((c) => Math.round(c.getBoundingClientRect().top))
    await expect(tops[0]).toBe(tops[1])
    await expect(tops[2]).toBeGreaterThan(tops[0])
  },
}

export const SearchMatches: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { query: 'kasumi' } }),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1 of 14')).toBeVisible()
    await expect(canvas.queryByRole('link', { name: /The Ninth Kitchen/ })).not.toBeInTheDocument()
  },
}

/** Clearing the search doesn't wait for a pause in the typing. */
export const ClearingTheSearchIsInstant: Story = {
  beforeEach: () => {
    seedLibraryPrefs({ page: { query: 'kasumi' } })
    const real = window.setTimeout
    const timers = spyOn(window, 'setTimeout').mockImplementation(((run: TimerHandler, ms?: number, ...args: unknown[]) =>
      ms === 200 ? -1 : real(run, ms, ...args)) as typeof window.setTimeout)
    return () => timers.mockRestore()
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('1 of 14')).toBeVisible()
    await userEvent.clear(canvas.getByDisplayValue('kasumi'))
    await expect(await canvas.findByRole('link', { name: /The Ninth Kitchen/ })).toBeVisible()
  },
}

export const SearchToleratesTypos: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { query: 'lantrens over kasmui' } }),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1 of 14')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })).toBeVisible()
  },
}

export const NoMatches: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { query: 'zzzz nothing like this' } }),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No matches')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Clear all filters' })).toBeVisible()
  },
}

export const OngoingAndBehind: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Ongoing', completeness: 'behind', sort: 'incomplete' } }),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Save filter' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Clear' }))
    await waitFor(() => expect(canvas.queryByText('5 of 14')).toBeNull())
  },
}

export const SortedByTitleReversed: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { sort: 'title', 'sort-dir': 'desc' } }),
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('untitled_import_0042'))
  },
}

export const ReverseSortOrder: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Newest first by default: the freshly imported series leads.
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('untitled_import_0042'))
    await userEvent.click(await canvas.findByRole('button', { name: /^Sort by/ }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: /Reverse sort order/ }))
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('Under the Willow Gate'))
  },
}

export const ManageTagsFromMenu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Manage tags' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Manage tags' })
    await expect(await within(dialog).findByText('Favourites')).toBeVisible()
  },
}

export const FilterDrawer: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { 'filters-open': true } }),
  play: async ({ canvasElement, userEvent }) => {
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'Filters' })
    await waitFor(async () => expect(await within(drawer).findByText('14 series')).toBeVisible())
    await userEvent.click(await within(drawer).findByRole('button', { name: /^Chapters/ }))
    await waitFor(async () => expect(await within(drawer).findByRole('textbox', { name: 'Minimum chapters' })).toBeVisible())
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Back Chapters' }))
    await userEvent.click(await within(drawer).findByRole('button', { name: /^Your tags/ }))
    await expect(await within(drawer).findByRole('switch', { name: /Untagged only/ })).toBeInTheDocument()
  },
}

export const FilterDrawerWithActiveFilters: Story = {
  beforeEach: () =>
    seedLibraryPrefs({
      page: {
        'filters-open': true,
        status: 'Ongoing',
        types: ['manhwa'],
        tags: ['4'],
        genres: ['Fantasy'],
      },
    }),
  play: async ({ canvasElement }) => {
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'Filters' })
    await waitFor(async () => expect(await within(drawer).findByText('1 series')).toBeVisible())
    await waitFor(() => expect(within(drawer).getByRole('button', { name: 'Reset' })).toBeEnabled())
    await waitFor(() => expect(within(drawer).getByRole('button', { name: 'Ongoing', pressed: true })).toBeVisible())
  },
}

export const FilterDrawerClearAll: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { 'filters-open': true, status: 'Completed', monitored: 'unmonitored' } }),
  play: async ({ canvasElement, userEvent }) => {
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'Filters' })
    await waitFor(async () => expect(await within(drawer).findByText(/^[0-9] series$/)).toBeVisible())
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Reset' }))
    await waitFor(async () => expect(await within(drawer).findByText('14 series')).toBeVisible())
  },
}

export const FilterDrawerChipAndRowAgree: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { 'filters-open': true } }),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'Filters' })
    await userEvent.click(await within(drawer).findByRole('button', { name: 'Ongoing', pressed: false }))
    await waitFor(() => expect(canvas.getByText(/^\d+ of 14$/)).toBeVisible())
    await userEvent.click(await within(drawer).findByRole('button', { name: /^Monitoring/ }))
    await userEvent.click(await within(drawer).findByRole('radio', { name: 'Unmonitored' }))
    await waitFor(() => expect(within(drawer).getByRole('button', { name: /^Monitoring Unmonitored/ })).toHaveFocus())
    await userEvent.keyboard('{Escape}')
    await expect(body(canvasElement).queryByRole('dialog', { name: 'Filters' })).toBeNull()
  },
}

export const FilterDrawerEscapeStepsBack: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { 'filters-open': true } }),
  play: async ({ canvasElement, userEvent }) => {
    const drawer = await body(canvasElement).findByRole('dialog', { name: 'Filters' })
    await userEvent.click(await within(drawer).findByRole('button', { name: /^Year/ }))
    await waitFor(() => expect(within(drawer).getByRole('button', { name: 'Back Year' })).toHaveFocus())
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(within(drawer).getByRole('button', { name: /^Year/ })).toHaveFocus())
    await expect(body(canvasElement).getByRole('dialog', { name: 'Filters' })).toBeVisible()
  },
}

/** Every active filter shows as a chip under the bar; removing one drops just that filter. */
export const ActiveFilterChips: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Ongoing', completeness: 'behind' } }),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: /^Remove filter: Behind/ }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Remove filter: Behind/ })).toBeNull())
    await expect(await canvas.findByRole('button', { name: /^Remove filter: Status: Ongoing/ })).toBeVisible()
  },
}

/** Two statuses are two chips, and each can go on its own. */
export const TwoStatusChips: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: ['Ongoing', 'Hiatus'] } }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Remove filter: Status: Ongoing/ }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Remove filter: Status: Ongoing/ })).toBeNull())
    await expect(await canvas.findByRole('button', { name: /^Remove filter: Status: Hiatus/ })).toBeVisible()
  },
}

export const SavedFilterOpens: Story = {
  play: async ({ canvas, userEvent }) => {
    const shelf = await canvas.findByRole('button', { name: /^Ongoing and behind/ })
    await userEvent.click(shelf)
    await expect(shelf).toHaveAttribute('aria-pressed', 'true')
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Clear' })).toBeVisible()
  },
}

// --- shelves

/** Two completed series, one of them with the Favourites tag. */
const withCompleted: SeriesDto[] = librarySeries.map((s) =>
  s.id === 1 ? { ...s, readingStatus: 'Completed', tagIds: [1] } : s.id === 2 ? { ...s, readingStatus: 'Completed', tagIds: [] } : s,
)
const completedHandlers = [http.get(api('/series'), () => HttpResponse.json(withCompleted)), ...libraryHandlers]
const shelf = (canvas: ReturnType<typeof within>, name: RegExp) => canvas.findByRole('button', { name })
const cards = (canvasElement: HTMLElement) => canvasElement.querySelectorAll('.library-card').length

/** Another shelf changes the reading status alone, so a tag that is filtered on stays. */
export const ShelfKeepsTheOtherFilters: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { tags: ['1'] } }),
  parameters: { msw: completedHandlers },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await shelf(canvas, /^Completed/))
    await expect(await canvas.findByText('1 of 2')).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Remove filter: Your tags/ })).toBeVisible()
    // The shelf names the status, so there is no chip for it, and Clear leaves it.
    await expect(canvas.queryByRole('button', { name: /^Remove filter: Reading status/ })).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: 'Clear' }))
    await waitFor(() => expect(cards(canvasElement)).toBe(2))
    await expect(await shelf(canvas, /^Completed/)).toHaveAttribute('aria-pressed', 'true')
  },
}

/** Off a saved filter none of its rules stays, or it would have no name. */
export const LeavingASavedFilter: Story = {
  decorators: withBack,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await shelf(canvas, /^Ongoing and behind/))
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
    await userEvent.click(await shelf(canvas, /^All/))
    await waitFor(() => expect(cards(canvasElement)).toBe(14))
    await expect(canvas.queryByRole('button', { name: /^Remove filter/ })).toBeNull()
    await waitFor(() => expect(canvas.getByTestId('location')).toHaveTextContent(/^$/))
  },
}

/** Leaving a saved filter with unsaved changes drops them, Back brings them back, and what is stored never changed. */
export const BackBringsUnsavedChangesBack: Story = {
  decorators: withBack,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await shelf(canvas, /^Ongoing and behind/))
    await userEvent.click(await canvas.findByRole('button', { name: /^Remove filter: Status: Ongoing/ }))
    await expect(await shelf(canvas, /^Ongoing and behind.*Unsaved changes/)).toBeVisible()
    await waitFor(() => expect(canvas.getByTestId('location')).not.toHaveTextContent('status='))
    const changed = cards(canvasElement)

    await userEvent.click(await shelf(canvas, /^All/))
    await waitFor(() => expect(cards(canvasElement)).toBe(14))
    await userEvent.click(canvas.getByRole('button', { name: 'Browser back' }))
    await expect(await shelf(canvas, /^Ongoing and behind.*Unsaved changes/)).toHaveAttribute('aria-pressed', 'true')
    await waitFor(() => expect(cards(canvasElement)).toBe(changed))

    // Pressed from another shelf, it opens as it is stored.
    await userEvent.click(await shelf(canvas, /^All/))
    await userEvent.click(await shelf(canvas, /^Ongoing and behind/))
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
    await expect(canvas.queryByText('Unsaved changes')).toBeNull()
  },
}

const onSaved = fn()
/** A server that remembers its saved filters. */
const statefulFilters = () => {
  let stored: SavedFilterDto[] = savedFilters
  return [
    http.get(api('/library/filters'), () => HttpResponse.json(stored)),
    http.delete(api('/library/filters/:id'), ({ params }) => {
      stored = stored.filter((f) => f.id !== Number(params.id))
      return new HttpResponse(null, { status: 204 })
    }),
    http.post(api('/library/filters/restore'), async ({ request }) => {
      const back = (await request.json()) as SavedFilterDto
      stored = [...stored, back].sort((a, b) => a.sortOrder - b.sortOrder)
      return HttpResponse.json(back)
    }),
    http.put(api('/library/filters/:id'), async ({ params, request }) => {
      const change = (await request.json()) as Pick<SavedFilterDto, 'name' | 'spec'>
      onSaved(change.spec)
      stored = stored.map((f) => (f.id === Number(params.id) ? { ...f, ...change } : f))
      return HttpResponse.json(stored.find((f) => f.id === Number(params.id)))
    }),
    ...libraryHandlers,
  ]
}

/** Deleted while it is open: its rows stay, under All. Undo brings it back, open. */
export const DeleteTheOpenFilterAndUndo: Story = {
  parameters: { msw: statefulFilters() },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await shelf(canvas, /^Ongoing and behind/))
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Options for Ongoing and behind' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Delete' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Ongoing and behind/ })).toBeNull())
    await expect(await shelf(canvas, /^All/)).toHaveAttribute('aria-pressed', 'true')
    await expect(canvas.getByText('5 of 14')).toBeVisible()
    await userEvent.click(await body(canvasElement).findByRole('button', { name: 'Undo' }))
    await expect(await shelf(canvas, /^Ongoing and behind/)).toHaveAttribute('aria-pressed', 'true')
  },
}

/** What is stored changes only from the menu, and Undo puts it back. */
export const SaveChangesAndUndo: Story = {
  parameters: { msw: statefulFilters() },
  play: async ({ canvas, canvasElement, userEvent }) => {
    onSaved.mockClear()
    await userEvent.click(await shelf(canvas, /^Ongoing and behind/))
    await userEvent.click(await canvas.findByRole('button', { name: /^Remove filter: Status: Ongoing/ }))
    await shelf(canvas, /^Ongoing and behind.*Unsaved changes/)
    await expect(onSaved).not.toHaveBeenCalled()
    await userEvent.click(canvas.getByRole('button', { name: 'Options for Ongoing and behind' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Save changes to Ongoing and behind' }))
    await waitFor(() => expect(canvas.queryByText('Unsaved changes')).toBeNull())
    await expect(onSaved).toHaveBeenLastCalledWith(expect.objectContaining({ statuses: [], completeness: 'behind' }))
    await userEvent.click(await body(canvasElement).findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(onSaved).toHaveBeenLastCalledWith(expect.objectContaining({ status: 'Ongoing', completeness: 'behind' })))
    await expect(await shelf(canvas, /^Ongoing and behind.*Unsaved changes/)).toBeVisible()
  },
}

/** Picks from two shelves are one selection, and the bar says how many aren't in view. */
export const PicksFromTwoShelves: Story = {
  parameters: { msw: completedHandlers },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await shelf(canvas, /^Completed/))
    await waitFor(() => expect(cards(canvasElement)).toBe(2))
    await userEvent.click(canvas.getByRole('button', { name: 'Select' }))
    await userEvent.click((await canvas.findAllByRole('checkbox'))[0])
    await expectPicked(canvasElement, '1 selected')
    await userEvent.click(await shelf(canvas, /^Reading/))
    await waitFor(() => expect(canvas.queryByRole('checkbox', { name: new RegExp(withCompleted[0].displayTitle) })).toBeNull())
    await userEvent.click((await canvas.findAllByRole('checkbox'))[0])
    await expectPicked(canvasElement, '2 selected, 1 hidden')
  },
}

/** A new tab opens the status shelf last used on this device, in its own order. */
export const OpensTheLastShelf: Story = {
  beforeEach: () => {
    seedLibraryPrefs()
    localStorage.setItem('library-shelf', 'Reading')
  },
  play: async ({ canvas }) => {
    await expect(await shelf(canvas, /^Reading/)).toHaveAttribute('aria-pressed', 'true')
    await expect(await canvas.findByRole('button', { name: /^Sort by.*Recently read/ })).toBeVisible()
  },
}

/** An order chosen on a status shelf stays there, and All keeps its own. */
export const OrderPerShelf: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const sort = (name: RegExp) => canvas.findByRole('button', { name })
    await userEvent.click(await shelf(canvas, /^Reading/))
    await userEvent.click(await sort(/^Sort by.*Recently read/))
    await userEvent.click(await body(canvasElement).findByRole('menuitemradio', { name: 'Title' }))
    await sort(/^Sort by.*Title/)
    await userEvent.click(await shelf(canvas, /^All/))
    await sort(/^Sort by.*Recently added/)
    await userEvent.click(await shelf(canvas, /^Reading/))
    await sort(/^Sort by.*Title/)
  },
}

/** The same menu as a right click on the shelf, for a keyboard. */
export const SavedFilterMenuFromTheToolbar: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await shelf(canvas, /^Favourites/)
    await userEvent.click(canvas.getByRole('button', { name: 'More options' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Options for Favourites' }))
    const menu = await body(canvasElement).findByRole('menu', { name: 'Options for Favourites' })
    await expect(within(menu).getByRole('menuitem', { name: 'Move later' })).toBeVisible()
  },
}

/** Archived has other actions, so a selection can't go there. It says why. */
export const ArchivedWhileSelecting: Story = {
  parameters: { msw: archivedLibraryHandlers },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const archived = await shelf(canvas, /^Archived/)
    await userEvent.click(canvas.getByRole('button', { name: 'Select' }))
    await expect(archived).toHaveAttribute('aria-disabled', 'true')
    await userEvent.hover(archived)
    await expect(await body(canvasElement).findByText('Finish selecting first')).toBeVisible()
  },
}

/** Tags can be read and filtered by anyone; the window that edits them is for who may. */
export const ReaderHasNoTagManager: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    await expect((await body(canvasElement).findAllByRole('menuitem')).length).toBeGreaterThan(0)
    await expect(body(canvasElement).queryByRole('menuitem', { name: 'Manage tags' })).toBeNull()
  },
}
