import { useEffect } from 'react'
import { useLocation } from 'react-router-dom'
import type { Decorator, Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { archivedLibraryHandlers, libraryHandlers, seedLibraryPrefs } from '../../.storybook/mocks/library'
import { bodyOf, clickBtn, clickRole, dialogOf, noRole, noText, openDialog, phoneViewport, route, seeRole, seeRoles, seeText, textPlay, type Scope } from '../../.storybook/storyHelpers'
import { getConnectivity, onConnectivityChange, setConnectivity } from '../lib/connectivity'
import LibraryPage from './LibraryPage'

const meta = {
  component: LibraryPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/library'), msw: libraryHandlers },
  beforeEach: () => seedLibraryPrefs(),
} satisfies Meta<typeof LibraryPage>

export default meta
type Story = StoryObj<typeof meta>
type Ctx = Parameters<NonNullable<Story['play']>>[0]

const archivedRoute = route('/library/archived', ['/library/archived'])
const archived = { args: { scope: 'archived' as const }, parameters: { ...archivedRoute, msw: archivedLibraryHandlers } }
const prefs = (page: Record<string, unknown>, extra?: Parameters<typeof seedLibraryPrefs>[0]) => ({ beforeEach: () => seedLibraryPrefs({ ...extra, page }) })
const withMsw = (...h: typeof libraryHandlers) => ({ msw: [...h, ...libraryHandlers] })
const tableStory = (play: (ctx: Ctx) => Promise<void>, page?: Record<string, unknown>): Story => ({
  beforeEach: () => seedLibraryPrefs({ view: 'table', ...(page ? { page } : {}) }),
  play: async (ctx) => { await ctx.canvas.findByRole('table', { name: 'Library' }); await play(ctx) },
})
const drawerStory = (play: (drawer: Scope, ctx: Ctx) => Promise<void>, page?: Record<string, unknown>): Story => ({
  ...prefs({ 'filters-open': true, ...page }),
  play: async (ctx) => play(await dialogOf('Filters', ctx.canvasElement), ctx),
})

function LocationProbe() {
  const { search } = useLocation()
  return <output data-testid="location" hidden>{search}</output>
}
const withProbe: Decorator = (Story) => (<><LocationProbe /><Story /></>)

function ForceOffline({ children }: { children: React.ReactNode }) {
  useEffect(() => {
    const pin = () => { if (getConnectivity() === 'online') setConnectivity('offline') }
    pin()
    const stop = onConnectivityChange(pin)
    return () => { stop(); setConnectivity('online') }
  }, [])
  return <>{children}</>
}

export const Grid: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'link', /Lanterns Over Kasumi/)
    expect(canvas.queryByText(/ of 14$/)).toBeNull()
  },
}

export const ArchivedView: Story = {
  ...archived,
  play: async ({ canvas, canvasElement }) => {
    await seeRoles(canvas, 'link', /The Ninth Kitchen/, /Paper Moon Detective/)
    await noRole(canvas, 'link', /Lanterns Over Kasumi/)
    await waitFor(() => expect(canvas.getAllByText(/^Archived \w+ \d+, \d{4}$/)).toHaveLength(3))
    await expect(await canvas.findByText('Files removed', { selector: '.mantine-Badge-label' })).toBeVisible()
    await seeText(canvas, '2 skipped')
    const facts = [...canvasElement.querySelectorAll('.archived-card-facts')]
    await expect(facts).toHaveLength(3)
    for (const line of facts) await expect(line.textContent).toMatch(/Archived \w+ \d+, \d{4}/)
    await noText(canvas, /^Read \d+ of \d+$/, 'Ongoing and behind')
    await expect(canvasElement.querySelector('.library-saved-label')).toBeNull()
  },
}

export const ArchivedViewList: Story = {
  ...archived,
  beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelectorAll('.archived-row')).toHaveLength(3)) },
}

export const ArchivedRestoreAsksAboutFiles: Story = {
  ...archived,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Under the Willow Gate/ })
    await clickBtn(canvas, userEvent, 'Actions for Under the Willow Gate')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Restore to library')
    await seeText(await dialogOf(undefined, canvasElement), 'Download the 75 removed chapters again?')
  },
}

export const NothingArchived: Story = { args: { scope: 'archived' }, parameters: archivedRoute, play: textPlay('Nothing archived') }
export const Loading: Story = { parameters: withMsw(getHang('/series')) }
export const NoReadTracking: Story = { parameters: withMsw(getJson('/reader/used', { used: false })) }

export const OfflineNothingSaved: Story = {
  decorators: [(Story) => <ForceOffline><Story /></ForceOffline>],
  play: async ({ canvas }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await waitFor(() => expect(canvas.getAllByText('Not available offline').length).toBeGreaterThan(5))
  },
}

export const ListView: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelectorAll('.series-row')).toHaveLength(14)) },
}

export const TableView: Story = tableStory(async ({ canvas, canvasElement }) => {
  await waitFor(() => expect(canvasElement.querySelectorAll('.library-table-body > [role="row"]')).toHaveLength(14))
  await waitFor(() => expect(canvas.getAllByRole('columnheader').map((h) => h.textContent)).toEqual([
    'Title', 'Status', 'Chapters', 'Unread', 'Last read', 'Latest release', 'Size on disk', 'Sources',
  ]))
})

export const TableHeaderSorts: Story = tableStory(async ({ canvas, userEvent }) => {
  const title = () => canvas.getAllByRole('columnheader').find((h) => h.textContent === 'Title')
  await clickBtn(canvas, userEvent, 'Title')
  await waitFor(() => expect(title()).toHaveAttribute('aria-sort', 'ascending'))
  await clickBtn(canvas, userEvent, 'Title')
  await waitFor(() => expect(title()).toHaveAttribute('aria-sort', 'descending'))
  expect(canvas.queryByRole('button', { name: 'Sources' })).toBeNull()
})

export const TableColumnPicker: Story = tableStory(async ({ canvas, canvasElement, userEvent }) => {
  const d = await openDialog(canvas, userEvent, 'Columns', 'Columns', canvasElement)
  await clickRole(d, userEvent, 'checkbox', 'Tags')
  await clickRole(d, userEvent, 'checkbox', 'Size on disk')
  await clickBtn(d, userEvent, 'Move Tags up')
  await waitFor(() => expect(JSON.parse(localStorage.getItem('library-table-columns') ?? '[]')).toEqual([
    'status', 'chapters', 'unread', 'lastRead', 'released', 'tags', 'sources',
  ]))
  await waitFor(() => expect(canvas.getAllByRole('columnheader').at(-2)?.textContent).toBe('Tags'))
})

export const TableColumnResize: Story = tableStory(async ({ canvas, canvasElement, userEvent }) => {
  const box = (col: string) => canvasElement.querySelector(`.library-table-th[data-col="${col}"]`)!.getBoundingClientRect()
  const rowBox = (col: string) => canvasElement.querySelector(`.library-table-body > [role="row"] [data-col="${col}"]`)!.getBoundingClientRect()
  const stored = () => JSON.parse(localStorage.getItem('library-table-widths') ?? '{}')
  const titleWidth = box('title').width
  const statusLeft = box('status').left
  ;(await canvas.findByRole('separator', { name: 'Resize Title column' })).focus()
  await userEvent.keyboard('{ArrowLeft}')
  await waitFor(() => expect(stored().title).toBeLessThan(Math.round(titleWidth)))
  const shrunk = Math.round(titleWidth) - stored().title
  await waitFor(() => expect(box('status').left).toBeCloseTo(statusLeft - shrunk, 0))
  await waitFor(() => expect(rowBox('status').left).toBeCloseTo(statusLeft - shrunk, 0))
  const chaptersLeft = box('chapters').left
  const status = await canvas.findByRole('separator', { name: 'Resize Status column' })
  status.focus()
  await userEvent.keyboard('{ArrowRight}{ArrowRight}')
  await waitFor(() => expect(stored().status).toBe(160))
  await waitFor(() => expect(box('chapters').left).toBeCloseTo(chaptersLeft + 32, 0))
  await waitFor(() => expect(box('status').left).toBeCloseTo(statusLeft - shrunk, 0))
  await userEvent.dblClick(status)
  await userEvent.dblClick(await canvas.findByRole('separator', { name: 'Resize Title column' }))
  await waitFor(() => expect(localStorage.getItem('library-table-widths')).toBeNull())
  await waitFor(() => expect(box('status').left).toBeCloseTo(statusLeft, 0))
})

export const TableSelectRangeWithShift: Story = tableStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, /^select$/i)
  const rows = () => [...canvasElement.querySelectorAll<HTMLElement>('.library-table-body > [role="row"]')]
  await waitFor(() => expect(rows().length).toBe(14))
  await userEvent.click(rows()[1].querySelector('[data-col="status"]')!)
  await seeText(canvas, '1 selected')
  await userEvent.keyboard('{Shift>}')
  await userEvent.click(rows()[4].querySelector('[data-col="status"]')!)
  await userEvent.keyboard('{/Shift}')
  await seeText(canvas, '4 selected')
  await waitFor(() => expect(rows()[0]).not.toHaveAttribute('data-selected'))
})

export const TableViewFromTheLink: Story = {
  decorators: [withProbe],
  parameters: route('/library?view=table'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    expect(localStorage.getItem('library-view')).toBeNull()
    await clickRole(canvas, userEvent, 'radio', 'List view')
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent).toBe('?view=list'))
  },
}

export const GroupedByStatus: Story = {
  parameters: route('/library?groupBy=status'),
  play: async ({ canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('.library-groups')).not.toBeNull())
    const ongoing = await within(canvasElement.querySelector<HTMLElement>('.library-groups')!).findByRole('button', { name: /^Ongoing/ })
    await waitFor(() => expect(ongoing).toHaveAttribute('aria-expanded', 'true'))
    const cards = () => canvasElement.querySelectorAll('.cover-card').length
    await waitFor(() => expect(cards()).toBe(14))
    await userEvent.click(ongoing)
    await waitFor(() => expect(ongoing).toHaveAttribute('aria-expanded', 'false'))
    await waitFor(() => expect(cards()).toBeLessThan(14))
    await waitFor(() => expect(JSON.parse(localStorage.getItem('library-collapsed-groups') ?? '[]')).toEqual(['status:Ongoing']))
  },
}

export const GroupedByTagInTable: Story = tableStory(async ({ canvas, canvasElement }) => {
  const names = () => [...canvasElement.querySelectorAll('.library-group-name')].map((n) => n.textContent)
  await waitFor(() => expect(names()).toEqual(['Comfort reads', 'Favourites', 'Shared with Sam', 'To re-read', 'Waiting for volume', 'No tag']))
  await waitFor(() => expect(canvas.getAllByRole('link', { name: /Lanterns Over Kasumi/ })).toHaveLength(2))
}, { 'group-by': 'tag' })

export const GroupByWritesTheLink: Story = {
  decorators: [withProbe],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await clickBtn(canvas, userEvent, 'Group by')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitemradio', 'Type')
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent).toContain('groupBy=type'))
    await seeRole(canvas, 'button', /^Manga/)
  },
}

export const DensityChoiceIsKept: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await clickBtn(canvas, userEvent, 'More options')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Compact')
    await waitFor(() => expect(localStorage.getItem('library-density')).toBe('compact'))
    await clickBtn(canvas, userEvent, 'More options')
    await waitFor(async () => expect(await bodyOf(canvasElement).findByRole('menuitem', { name: 'Compact' })).toHaveAttribute('aria-current', 'true'))
  },
}

export const LoadError: Story = {
  parameters: withMsw(getFail('/series', 500, 'The database is locked')),
  play: async ({ canvas }) => { await seeText(canvas, 'Failed to load library'); await seeRole(canvas, 'button', 'Retry') },
}

export const EmptyLibrary: Story = {
  parameters: withMsw(getJson('/series', [])),
  play: async ({ canvas }) => { await seeText(canvas, 'Your library is empty'); await seeRole(canvas, 'link', /Import a folder/) },
}

export const ReaderView: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await seeRole(canvas, 'link', 'Request series')
    await expect(canvas.queryByRole('link', { name: 'Add series' })).not.toBeInTheDocument()
  },
}

export const PhoneLayout: Story = {
  ...phoneViewport,
  play: async ({ canvas, canvasElement }) => {
    await seeRole(canvas, 'button', 'Filters')
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    const tops = [...canvasElement.querySelectorAll('.cover-card')].slice(0, 3).map((c) => Math.round(c.getBoundingClientRect().top))
    await expect(tops[0]).toBe(tops[1])
    await expect(tops[2]).toBeGreaterThan(tops[0])
  },
}

export const SearchMatches: Story = {
  ...prefs({ query: 'kasumi' }),
  play: async ({ canvas }) => { await seeText(canvas, '1 of 14'); await expect(canvas.queryByRole('link', { name: /The Ninth Kitchen/ })).not.toBeInTheDocument() },
}

export const SearchToleratesTypos: Story = {
  ...prefs({ query: 'lantrens over kasmui' }),
  play: async ({ canvas }) => { await seeText(canvas, '1 of 14'); await seeRole(canvas, 'link', /Lanterns Over Kasumi/) },
}

export const NoMatches: Story = {
  ...prefs({ query: 'zzzz nothing like this' }),
  play: async ({ canvas }) => { await seeText(canvas, 'No matches'); await seeRole(canvas, 'button', 'Clear all filters') },
}

export const OngoingAndBehind: Story = {
  ...prefs({ status: 'Ongoing', completeness: 'behind', sort: 'incomplete' }),
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '5 of 14')
    await seeRole(canvas, 'button', 'Save filter')
    await clickBtn(canvas, userEvent, 'Clear')
    await waitFor(() => expect(canvas.queryByText('5 of 14')).toBeNull())
  },
}

export const SortedByTitleReversed: Story = {
  ...prefs({ sort: 'title', 'sort-dir': 'desc' }),
  play: async ({ canvasElement }) => { await waitFor(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('untitled_import_0042')) },
}

export const ReverseSortOrder: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('untitled_import_0042'))
    await clickBtn(canvas, userEvent, /^Sort by/)
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', /Reverse sort order/)
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('Under the Willow Gate'))
  },
}

export const ManageTagsFromMenu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await clickBtn(canvas, userEvent, 'More options')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Manage tags')
    await seeText(await dialogOf('Manage tags', canvasElement), 'Favourites')
  },
}

export const FilterDrawer: Story = drawerStory(async (drawer, { userEvent }) => {
  await waitFor(async () => expect(await drawer.findByText('14 series')).toBeVisible())
  await clickBtn(drawer, userEvent, /^Chapters/)
  await waitFor(async () => expect(await drawer.findByRole('textbox', { name: 'Minimum chapters' })).toBeVisible())
  await clickBtn(drawer, userEvent, 'Back Chapters')
  await clickBtn(drawer, userEvent, /^Your tags/)
  await expect(await drawer.findByRole('switch', { name: /Untagged only/ })).toBeInTheDocument()
})

export const FilterDrawerWithActiveFilters: Story = drawerStory(async (drawer) => {
  await waitFor(async () => expect(await drawer.findByText('1 series')).toBeVisible())
  await waitFor(() => expect(drawer.getByRole('button', { name: 'Reset' })).toBeEnabled())
  await waitFor(() => expect(drawer.getByRole('button', { name: 'Ongoing', pressed: true })).toBeVisible())
}, { status: 'Ongoing', types: ['manhwa'], tags: ['4'], genres: ['Fantasy'] })

export const FilterDrawerClearAll: Story = drawerStory(async (drawer, { userEvent }) => {
  await waitFor(async () => expect(await drawer.findByText(/^[0-9] series$/)).toBeVisible())
  await clickBtn(drawer, userEvent, 'Reset')
  await waitFor(async () => expect(await drawer.findByText('14 series')).toBeVisible())
}, { status: 'Completed', monitored: 'unmonitored' })

export const FilterDrawerChipAndRowAgree: Story = drawerStory(async (drawer, { canvas, canvasElement, userEvent }) => {
  await userEvent.click(await drawer.findByRole('button', { name: 'Ongoing', pressed: false }))
  await waitFor(() => expect(canvas.getByText(/ of 14$/)).toBeVisible())
  await clickBtn(drawer, userEvent, /^Monitoring/)
  await clickRole(drawer, userEvent, 'radio', 'Unmonitored')
  await waitFor(() => expect(drawer.getByRole('button', { name: /^Monitoring Unmonitored/ })).toHaveFocus())
  await userEvent.keyboard('{Escape}')
  await noRole(bodyOf(canvasElement), 'dialog', 'Filters')
})

export const FilterDrawerEscapeStepsBack: Story = drawerStory(async (drawer, { canvasElement, userEvent }) => {
  await clickBtn(drawer, userEvent, /^Year/)
  await waitFor(() => expect(drawer.getByRole('button', { name: 'Back Year' })).toHaveFocus())
  await userEvent.keyboard('{Escape}')
  await waitFor(() => expect(drawer.getByRole('button', { name: /^Year/ })).toHaveFocus())
  await expect(bodyOf(canvasElement).getByRole('dialog', { name: 'Filters' })).toBeVisible()
})

export const ActiveFilterChips: Story = {
  ...prefs({ status: 'Ongoing', completeness: 'behind' }),
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '5 of 14')
    await clickBtn(canvas, userEvent, /^Remove filter: Behind/)
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Remove filter: Behind/ })).toBeNull())
    await seeRole(canvas, 'button', /^Remove filter: Ongoing/)
  },
}

export const SavedFilterChips: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Ongoing and behind')
    await seeText(canvas, '5 of 14')
    await seeRole(canvas, 'button', 'Clear')
  },
}
