import { useEffect } from 'react'
import { useLocation } from 'react-router-dom'
import { getFail, getHang, getJson } from '@sb/mocks/api'
import { archivedLibraryHandlers, libraryHandlers, seedLibraryPrefs } from '@sb/mocks/library'
import { bodyOf, clickBtn, clickRole, dialogOf, expect, goneRole, goneText, hasFocus, isEnabled, noRole, noText, openDialog, phoneViewport, qCount, qHas, roleCount, route, seeRole, seeRoles, seeText, textCount, textPlay, wf, within, type Decorator, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { getConnectivity, onConnectivityChange, setConnectivity } from '@/lib/connectivity'
import LibraryPage from './LibraryPage'

const meta = { component: LibraryPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...route('/library'), msw: libraryHandlers }, beforeEach: () => seedLibraryPrefs() } satisfies Meta<typeof LibraryPage>

export default meta
type Story = StoryObj<typeof meta>
type Ctx = Parameters<NonNullable<Story['play']>>[0]
const archivedRoute = route('/library/archived', ['/library/archived'])
const archived = { args: { scope: 'archived' as const }, parameters: { ...archivedRoute, msw: archivedLibraryHandlers } }
const prefs = (page: Record<string, unknown>, extra?: Parameters<typeof seedLibraryPrefs>[0]) => ({ beforeEach: () => seedLibraryPrefs({ ...extra, page }) })
const withMsw = (...h: typeof libraryHandlers) => ({ msw: [...h, ...libraryHandlers] })
const tableStory = (play: (ctx: Ctx) => Promise<void>, page?: Record<string, unknown>): Story => ({
  beforeEach: () => seedLibraryPrefs({ view: 'table', ...(page ? { page } : {}) }), play: async (ctx) => { await ctx.canvas.findByRole('table', { name: 'Library' }); await play(ctx) },
})
const drawerStory = (play: (drawer: Scope, ctx: Ctx) => Promise<void>, page?: Record<string, unknown>): Story => ({
  ...prefs({ 'filters-open': true, ...page }), play: async (ctx) => play(await dialogOf('Filters', ctx.canvasElement), ctx),
})

function LocationProbe() { const { search } = useLocation(); return <output data-testid="location" hidden>{search}</output> }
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
    noText(canvas, / of 14$/)
  },
}
export const ArchivedView: Story = {
  ...archived,
  play: async ({ canvas, canvasElement }) => {
    await seeRoles(canvas, 'link', /The Ninth Kitchen/, /Paper Moon Detective/)
    await noRole(canvas, 'link', /Lanterns Over Kasumi/)
    await textCount(canvas, /^Archived \w+ \d+, \d{4}$/, 3)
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
  ...archived, beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvasElement }) => { await qCount(canvasElement, '.archived-row', 3) },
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
    await wf(() => expect(canvas.getAllByText('Not available offline').length).toBeGreaterThan(5))
  },
}
export const ListView: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'list' }), play: async ({ canvasElement }) => { await qCount(canvasElement, '.series-row', 14) },
}
export const TableView = tableStory(async ({ canvas, canvasElement }) => {
  await qCount(canvasElement, '.library-table-body > [role="row"]', 14)
  await wf(() => expect(canvas.getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Title', 'Status', 'Chapters', 'Unread', 'Last read', 'Latest release', 'Size on disk', 'Sources']))
})
export const TableHeaderSorts = tableStory(async ({ canvas, userEvent }) => {
  const title = () => canvas.getAllByRole('columnheader').find((h) => h.textContent === 'Title')
  await clickBtn(canvas, userEvent, 'Title')
  await wf(() => expect(title()).toHaveAttribute('aria-sort', 'ascending'))
  await clickBtn(canvas, userEvent, 'Title')
  await wf(() => expect(title()).toHaveAttribute('aria-sort', 'descending'))
  noRole(canvas, 'button', 'Sources')
})
export const TableColumnPicker = tableStory(async ({ canvas, canvasElement, userEvent }) => {
  const d = await openDialog(canvas, userEvent, 'Columns', 'Columns', canvasElement)
  await clickRole(d, userEvent, 'checkbox', 'Tags')
  await clickRole(d, userEvent, 'checkbox', 'Size on disk')
  await clickBtn(d, userEvent, 'Move Tags up')
  await wf(() => expect(JSON.parse(localStorage.getItem('library-table-columns') ?? '[]')).toEqual(['status', 'chapters', 'unread', 'lastRead', 'released', 'tags', 'sources']))
  await wf(() => expect(canvas.getAllByRole('columnheader').at(-2)?.textContent).toBe('Tags'))
})
export const TableColumnResize = tableStory(async ({ canvas, canvasElement, userEvent }) => {
  const box = (col: string) => canvasElement.querySelector(`.library-table-th[data-col="${col}"]`)!.getBoundingClientRect()
  const rowBox = (col: string) => canvasElement.querySelector(`.library-table-body > [role="row"] [data-col="${col}"]`)!.getBoundingClientRect()
  const stored = () => JSON.parse(localStorage.getItem('library-table-widths') ?? '{}')
  const titleWidth = box('title').width
  const statusLeft = box('status').left;(await canvas.findByRole('separator', { name: 'Resize Title column' })).focus()
  await userEvent.keyboard('{ArrowLeft}')
  await wf(() => expect(stored().title).toBeLessThan(Math.round(titleWidth)))
  const shrunk = Math.round(titleWidth) - stored().title
  await wf(() => expect(box('status').left).toBeCloseTo(statusLeft - shrunk, 0))
  await wf(() => expect(rowBox('status').left).toBeCloseTo(statusLeft - shrunk, 0))
  const chaptersLeft = box('chapters').left
  const status = await canvas.findByRole('separator', { name: 'Resize Status column' })
  status.focus()
  await userEvent.keyboard('{ArrowRight}{ArrowRight}')
  await wf(() => expect(stored().status).toBe(160))
  await wf(() => expect(box('chapters').left).toBeCloseTo(chaptersLeft + 32, 0))
  await wf(() => expect(box('status').left).toBeCloseTo(statusLeft - shrunk, 0))
  await userEvent.dblClick(status)
  await userEvent.dblClick(await canvas.findByRole('separator', { name: 'Resize Title column' }))
  await wf(() => expect(localStorage.getItem('library-table-widths')).toBeNull())
  await wf(() => expect(box('status').left).toBeCloseTo(statusLeft, 0))
})
export const TableSelectRangeWithShift = tableStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, /^select$/i)
  const rows = () => [...canvasElement.querySelectorAll<HTMLElement>('.library-table-body > [role="row"]')]
  await wf(() => expect(rows().length).toBe(14))
  await userEvent.click(rows()[1].querySelector('[data-col="status"]')!)
  await seeText(canvas, '1 selected')
  await userEvent.keyboard('{Shift>}')
  await userEvent.click(rows()[4].querySelector('[data-col="status"]')!)
  await userEvent.keyboard('{/Shift}')
  await seeText(canvas, '4 selected')
  await wf(() => expect(rows()[0]).not.toHaveAttribute('data-selected'))
})
export const TableViewFromTheLink: Story = {
  decorators: [withProbe],
  parameters: route('/library?view=table'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('table', { name: 'Library' })
    expect(localStorage.getItem('library-view')).toBeNull()
    await clickRole(canvas, userEvent, 'radio', 'List view')
    await wf(() => expect(canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent).toBe('?view=list'))
  },
}
export const GroupedByStatus: Story = {
  parameters: route('/library?groupBy=status'),
  play: async ({ canvasElement, userEvent }) => {
    await qHas(canvasElement, '.library-groups')
    const ongoing = await within(canvasElement.querySelector<HTMLElement>('.library-groups')!).findByRole('button', { name: /^Ongoing/ })
    await wf(() => expect(ongoing).toHaveAttribute('aria-expanded', 'true'))
    const cards = () => canvasElement.querySelectorAll('.cover-card').length
    await wf(() => expect(cards()).toBe(14))
    await userEvent.click(ongoing)
    await wf(() => expect(ongoing).toHaveAttribute('aria-expanded', 'false'))
    await wf(() => expect(cards()).toBeLessThan(14))
    await wf(() => expect(JSON.parse(localStorage.getItem('library-collapsed-groups') ?? '[]')).toEqual(['status:Ongoing']))
  },
}
export const GroupedByTagInTable = tableStory(async ({ canvas, canvasElement }) => {
  const names = () => [...canvasElement.querySelectorAll('.library-group-name')].map((n) => n.textContent)
  await wf(() => expect(names()).toEqual(['Comfort reads', 'Favourites', 'Shared with Sam', 'To re-read', 'Waiting for volume', 'No tag']))
  await roleCount(canvas, 'link', /Lanterns Over Kasumi/, 2)
}, { 'group-by': 'tag' })
export const GroupByWritesTheLink: Story = {
  decorators: [withProbe],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await clickBtn(canvas, userEvent, 'Group by')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitemradio', 'Type')
    await wf(() => expect(canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent).toContain('groupBy=type'))
    await seeRole(canvas, 'button', /^Manga/)
  },
}
export const DensityChoiceIsKept: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await clickBtn(canvas, userEvent, 'More options')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Compact')
    await wf(() => expect(localStorage.getItem('library-density')).toBe('compact'))
    await clickBtn(canvas, userEvent, 'More options')
    await wf(async () => expect(await bodyOf(canvasElement).findByRole('menuitem', { name: 'Compact' })).toHaveAttribute('aria-current', 'true'))
  },
}
export const LoadError: Story = {
  parameters: withMsw(getFail('/series', 500, 'The database is locked')),
  play: async ({ canvas }) => { await seeText(canvas, 'Failed to load library'); await seeRole(canvas, 'button', 'Retry') },
}
export const EmptyLibrary: Story = {
  parameters: withMsw(getJson('/series', [])), play: async ({ canvas }) => { await seeText(canvas, 'Your library is empty'); await seeRole(canvas, 'link', /Import a folder/) },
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
  ...prefs({ query: 'kasumi' }), play: async ({ canvas }) => { await seeText(canvas, '1 of 14'); await expect(canvas.queryByRole('link', { name: /The Ninth Kitchen/ })).not.toBeInTheDocument() },
}
export const SearchToleratesTypos: Story = {
  ...prefs({ query: 'lantrens over kasmui' }), play: async ({ canvas }) => { await seeText(canvas, '1 of 14'); await seeRole(canvas, 'link', /Lanterns Over Kasumi/) },
}
export const NoMatches: Story = {
  ...prefs({ query: 'zzzz nothing like this' }), play: async ({ canvas }) => { await seeText(canvas, 'No matches'); await seeRole(canvas, 'button', 'Clear all filters') },
}
export const OngoingAndBehind: Story = {
  ...prefs({ status: 'Ongoing', completeness: 'behind', sort: 'incomplete' }),
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '5 of 14')
    await seeRole(canvas, 'button', 'Save filter')
    await clickBtn(canvas, userEvent, 'Clear')
    await goneText(canvas, '5 of 14')
  },
}
export const SortedByTitleReversed: Story = {
  ...prefs({ sort: 'title', 'sort-dir': 'desc' }),
  play: async ({ canvasElement }) => { await wf(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('untitled_import_0042')) },
}
export const ReverseSortOrder: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await wf(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('untitled_import_0042'))
    await clickBtn(canvas, userEvent, /^Sort by/)
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', /Reverse sort order/)
    await wf(() => expect(canvasElement.querySelector('.cover-title')).toHaveTextContent('Under the Willow Gate'))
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
export const FilterDrawer = drawerStory(async (drawer, { userEvent }) => {
  await wf(async () => seeText(drawer, '14 series'))
  await clickBtn(drawer, userEvent, /^Chapters/)
  await wf(async () => seeRole(drawer, 'textbox', 'Minimum chapters'))
  await clickBtn(drawer, userEvent, 'Back Chapters')
  await clickBtn(drawer, userEvent, /^Your tags/)
  await expect(await drawer.findByRole('switch', { name: /Untagged only/ })).toBeInTheDocument()
})
export const FilterDrawerWithActiveFilters = drawerStory(async (drawer) => {
  await wf(async () => seeText(drawer, '1 series'))
  await isEnabled(drawer, 'button', 'Reset')
  await wf(() => expect(drawer.getByRole('button', { name: 'Ongoing', pressed: true })).toBeVisible())
}, { status: 'Ongoing', types: ['manhwa'], tags: ['4'], genres: ['Fantasy'] })
export const FilterDrawerClearAll = drawerStory(async (drawer, { userEvent }) => {
  await wf(async () => seeText(drawer, /^[0-9] series$/))
  await clickBtn(drawer, userEvent, 'Reset')
  await wf(async () => seeText(drawer, '14 series'))
}, { status: 'Completed', monitored: 'unmonitored' })
export const FilterDrawerChipAndRowAgree = drawerStory(async (drawer, { canvas, canvasElement, userEvent }) => {
  await userEvent.click(await drawer.findByRole('button', { name: 'Ongoing', pressed: false }))
  await wf(() => expect(canvas.getByText(/ of 14$/)).toBeVisible())
  await clickBtn(drawer, userEvent, /^Monitoring/)
  await clickRole(drawer, userEvent, 'radio', 'Unmonitored')
  await hasFocus(drawer, 'button', /^Monitoring Unmonitored/)
  await userEvent.keyboard('{Escape}')
  await noRole(bodyOf(canvasElement), 'dialog', 'Filters')
})
export const FilterDrawerEscapeStepsBack = drawerStory(async (drawer, { canvasElement, userEvent }) => {
  await clickBtn(drawer, userEvent, /^Year/)
  await hasFocus(drawer, 'button', 'Back Year')
  await userEvent.keyboard('{Escape}')
  await hasFocus(drawer, 'button', /^Year/)
  await expect(bodyOf(canvasElement).getByRole('dialog', { name: 'Filters' })).toBeVisible()
})
export const ActiveFilterChips: Story = {
  ...prefs({ status: 'Ongoing', completeness: 'behind' }),
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '5 of 14')
    await clickBtn(canvas, userEvent, /^Remove filter: Behind/)
    await goneRole(canvas, 'button', /^Remove filter: Behind/)
    await seeRole(canvas, 'button', /^Remove filter: Ongoing/)
  },
}
export const SavedFilterChips: Story = {
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Ongoing and behind'); await seeText(canvas, '5 of 14'); await seeRole(canvas, 'button', 'Clear') },
}
