import { Link, useLocation } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent as userEventApi, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { bulkJobHandlers, libraryHandlers, savedFilters, seedLibraryPrefs } from '../../.storybook/mocks/library'
import LibraryPage from './LibraryPage'

const meta = {
  title: 'Pages/LibraryPage/Bulk',
  component: LibraryPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { initialEntries: ['/library'] },
    msw: libraryHandlers,
  },
  beforeEach: () => seedLibraryPrefs(),
} satisfies Meta<typeof LibraryPage>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = ReturnType<typeof within>
type UserEvent = Pick<typeof userEventApi, 'click'>

const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

async function enterSelectMode(canvas: Canvas, userEvent: UserEvent, waitForTitle = /Lanterns Over Kasumi/) {
  await canvas.findByRole('link', { name: waitForTitle })
  await userEvent.click(await canvas.findByRole('button', { name: /^select$/i }))
}

async function pick(canvas: Canvas, userEvent: UserEvent, ...titles: string[]) {
  for (const title of titles) {
    // Cover cards are checkboxes while selecting; list rows stay links.
    const name = new RegExp(title)
    await userEvent.click(canvas.queryByRole('checkbox', { name }) ?? (await canvas.findByRole('link', { name })))
  }
}

const onSaveFilter = fn()
const onDefaultFilter = fn()
const onReorderFilters = fn()
const onRenameFilter = fn()

export const SaveFilterDialog: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Hiatus' } }),
  parameters: {
    msw: [
      http.post(api('/library/filters'), async ({ request }) => {
        const payload = (await request.json()) as { name: string }
        onSaveFilter(payload)
        return HttpResponse.json({ id: 99, name: payload.name, spec: {}, sortOrder: 3, isDefault: false })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Save filter' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Save this filter' })
    await userEvent.type(await within(dialog).findByLabelText('Name'), 'On hiatus')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onSaveFilter).toHaveBeenCalledWith(expect.objectContaining({ name: 'On hiatus' })))
  },
}

export const DeleteSavedFilter: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Options for Ongoing and behind' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Delete' }))
    await expect(await body(canvasElement).findByText('Saved filter deleted')).toBeVisible()
    await expect(await body(canvasElement).findByRole('button', { name: 'Undo' })).toBeVisible()
  },
}

export const RenameSavedFilter: Story = {
  parameters: {
    msw: [
      http.put(api('/library/filters/:id'), async ({ params, request }) => {
        const payload = (await request.json()) as { name: string; spec: object }
        onRenameFilter({ id: Number(params.id), name: payload.name })
        return HttpResponse.json({ id: Number(params.id), name: payload.name, spec: payload.spec, sortOrder: 0, isDefault: false })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Options for Favourites' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Rename' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Rename saved filter' })
    const input = await within(dialog).findByLabelText('Name')
    await userEvent.clear(input)
    await userEvent.type(input, 'Keepers')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onRenameFilter).toHaveBeenCalledWith({ id: 2, name: 'Keepers' }))
  },
}

export const SavedFilterAsDefault: Story = {
  parameters: {
    msw: [
      http.put(api('/library/filters/:id/default'), async ({ params, request }) => {
        const payload = (await request.json()) as { isDefault: boolean }
        onDefaultFilter({ id: Number(params.id), isDefault: payload.isDefault })
        return HttpResponse.json({ ...savedFilters[1], isDefault: payload.isDefault })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Options for Favourites' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Open the Library with this' }))
    await waitFor(() => expect(onDefaultFilter).toHaveBeenCalledWith({ id: 2, isDefault: true }))
  },
}

function LocationProbe() {
  const { search } = useLocation()
  return <output data-testid="location" hidden>{search}</output>
}

export const ViewWritesTheLink: Story = {
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Ongoing and behind' }))
    const probe = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')
    await waitFor(() => expect(probe()?.textContent).toContain('status=Ongoing'))
    await waitFor(() => expect(probe()?.textContent).toContain('completeness=behind'))
    await waitFor(() => expect(probe()?.textContent).toContain('sort=incomplete'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Clear' }))
    await waitFor(() => expect(probe()?.textContent).toBe(''))
  },
}

export const ViewFromTheLink: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Hiatus' } }),
  parameters: { router: { initialEntries: ['/library?status=Completed&sort=title&sortDir=desc&bogus=1'] } },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('4 of 14')).toBeVisible()
    await waitFor(() => expect(canvasElement.querySelector('.cover-title')).not.toBeNull())
  },
}

export const UnusableLinkParamsAreIgnored: Story = {
  parameters: { router: { initialEntries: ['/library?sort=bogus&status=&tagIds=x&readMin=80&readMax=20&yearMin=abc'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })).toBeVisible()
    expect(canvas.queryByText(/^\d+ of 14$/)).toBeNull()
  },
}

export const DefaultSavedFilterApplies: Story = {
  parameters: {
    msw: [
      http.get(api('/library/filters'), () =>
        HttpResponse.json(savedFilters.map((f) => ({ ...f, isDefault: f.id === 1 }))),
      ),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('5 of 14')).toBeVisible()
  },
}

export const ReorderSavedFilters: Story = {
  parameters: {
    msw: [
      http.put(api('/library/filters/order'), async ({ request }) => {
        const payload = (await request.json()) as { ids: number[] }
        onReorderFilters(payload.ids)
        return HttpResponse.json(savedFilters)
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Options for Favourites' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Move earlier' }))
    await waitFor(() => expect(onReorderFilters).toHaveBeenCalledWith([2, 1, 3]))
  },
}

export const NoSavedFilters: Story = {
  parameters: { msw: [http.get(api('/library/filters'), () => HttpResponse.json([])), ...libraryHandlers] },
  play: async ({ canvas }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await expect(canvas.queryByText('Saved filters')).not.toBeInTheDocument()
  },
}

export const SelectMode: Story = {
  play: async ({ canvas, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await expect(await canvas.findByText('0 selected')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Tags' })).toBeDisabled())
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'Snowfield Letters')
    await expect(await canvas.findByText('2 selected')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Tags' })).toBeEnabled())
    await userEvent.click(await canvas.findByRole('button', { name: 'Select all' }))
    await expect(await canvas.findByText('14 selected')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Clear all' }))
    await expect(await canvas.findByText('0 selected')).toBeVisible()
  },
}

export const SelectRangeWithShift: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await waitFor(() => expect(canvasElement.querySelectorAll('.cover-card').length).toBeGreaterThan(5))
    const cards = () => [...canvasElement.querySelectorAll<HTMLElement>('.cover-card')]
    await userEvent.click(cards()[1])
    await expect(await canvas.findByText('1 selected')).toBeVisible()
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(cards()[4])
    await userEvent.keyboard('{/Shift}')
    await expect(await canvas.findByText('4 selected')).toBeVisible()
    await waitFor(() => expect(cards().slice(1, 5).every((c) => c.getAttribute('aria-checked') === 'true')).toBe(true))
    await waitFor(() => expect(cards()[0]).toHaveAttribute('aria-checked', 'false'))
  },
}

export const SelectModeList: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvas, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Paper Moon Detective')
    await expect(await canvas.findByText('1 selected')).toBeVisible()
  },
}

export const SelectFiltered: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Completed' } }),
  play: async ({ canvas, userEvent }) => {
    await enterSelectMode(canvas, userEvent, /The Ninth Kitchen/)
    await userEvent.click(await canvas.findByRole('button', { name: 'Select filtered' }))
    await expect(await canvas.findByText('4 selected')).toBeVisible()
  },
}

export const ReaderSelectMode: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi')
    // A reader holds none of the library permissions, so no Tags, Monitoring or Remove buttons.
    await expect(canvas.queryByRole('button', { name: 'Tags' })).not.toBeInTheDocument()
    await expect(canvas.queryByRole('button', { name: 'Remove' })).not.toBeInTheDocument()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Notifications' })).toBeEnabled())
  },
}

const onBulkTag = fn()

export const BulkTagDialog: Story = {
  parameters: {
    msw: [
      http.post(api('/tags/bulk'), async ({ request }) => {
        onBulkTag(await request.json())
        return HttpResponse.json({ updated: 2 })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'The Ninth Kitchen')
    await userEvent.click(await canvas.findByRole('button', { name: 'Tags' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Tag 2 series' })
    await userEvent.click(await within(dialog).findByLabelText('Add'))
    await userEvent.click(await body(canvasElement).findByRole('option', { name: /^To re-read/ }))
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(onBulkTag).toHaveBeenCalledWith({ seriesIds: [1, 2], add: [2], remove: [] }))
    await expect(await body(canvasElement).findByText('Tagged 2 series')).toBeVisible()
  },
}

export const BulkRemoveDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Bluefin Boys')
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Remove 1 series?' })
    await expect(await within(dialog).findByText('The series and its 120 chapters, 31 read')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('radio', { name: 'Delete' }))
    await expect(await within(dialog).findByText(/recycle bin for 14 days/)).toBeVisible()
  },
}

export const BulkRemoveRuns: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Bluefin Boys', 'Under the Willow Gate')
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Remove 2 series?' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Remove 2 series' }))
    await expect(await body(canvasElement).findByText(/Remove: 2\/2 succeeded/)).toBeVisible()
  },
}

export const BulkMonitoringDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Clockwork Tea House')
    await userEvent.click(await canvas.findByRole('button', { name: 'Monitoring' }))
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Set monitoring for 1 series' })
    await userEvent.click(await within(dialog).findByText('Smart'))
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Apply' }))
    await expect(await body(canvasElement).findByText(/Set monitoring: 1\/1 succeeded/)).toBeVisible()
  },
}

export const BulkSearchMissing: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Iron Petal Academy', 'Ashen Crown Regression')
    await userEvent.click(await canvas.findByRole('button', { name: 'Search missing' }))
    await expect(await body(canvasElement).findByText(/Search missing: 2\/2 succeeded/)).toBeVisible()
  },
}

export const BulkSearchMissingPartlyFails: Story = {
  parameters: {
    msw: [
      ...bulkJobHandlers((id) => (id === 3 ? 'A download for this series is already running' : null)),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Iron Petal Academy', 'Ashen Crown Regression')
    await userEvent.click(await canvas.findByRole('button', { name: 'Search missing' }))
    await expect(await body(canvasElement).findByText(/Search missing: 1\/2 succeeded, first error/)).toBeVisible()
  },
}

async function openMoreAction(canvas: Canvas, canvasElement: HTMLElement, userEvent: UserEvent, item: string) {
  await userEvent.click(await canvas.findByRole('button', { name: /^more$/i }))
  await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: item }))
}

export const BulkAutoMatchDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Bluefin Boys', 'Grave Robber of the Seventh Hall', 'Neon Shrine Maiden')
    await openMoreAction(canvas, canvasElement, userEvent, 'Auto-match')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Auto-match sources for 3 series' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Auto-match' }))
    await expect(await body(canvasElement).findByText('Auto-matching 3 series in the background.')).toBeVisible()
  },
}

export const BulkQualityProfileDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Snowfield Letters')
    await openMoreAction(canvas, canvasElement, userEvent, 'Quality profile')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Set quality profile for 1 series' })
    const official = await within(dialog).findByRole('radio', { name: /^Official first/ })
    await expect(within(official).getByText(/Prefers official and volume releases/)).toBeVisible()
    await userEvent.click(official)
    await waitFor(() => expect(official).toHaveAttribute('aria-checked', 'true'))
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Apply' }))
    await expect(await body(canvasElement).findByText('Quality profile set for 1 series')).toBeVisible()
  },
}

export const BulkNotificationsDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Snowfield Letters', 'Summer at Shiokaze Station')
    await openMoreAction(canvas, canvasElement, userEvent, 'Notifications')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Set notifications for 2 series' })
    await expect(await within(dialog).findByRole('radiogroup', { name: 'Notifications' })).toBeVisible()
  },
}

export const BulkMoveDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Iron Petal Academy')
    await openMoreAction(canvas, canvasElement, userEvent, 'Move')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Move 1 series' })
    const move = await within(dialog).findByRole('button', { name: 'Move' })
    await waitFor(() => expect(move).toBeDisabled())
    await userEvent.click(await within(dialog).findByRole('combobox', { name: 'Destination root folder' }))
    await userEvent.click(await body(canvasElement).findByRole('option', { name: '/library/manhwa' }))
    await waitFor(() => expect(move).toBeEnabled())
  },
}

const onSearchAll = fn()

/** Missing shows the series behind and offers to search for exactly those; pressed again it puts the sort back. */
export const MissingFigureSearchesAll: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { sort: 'title' } }),
  parameters: {
    msw: [
      http.post(api('/series/searchmissing/bulk'), async ({ request }) => {
        const { seriesIds } = (await request.json()) as { seriesIds: number[] }
        onSearchAll(seriesIds)
        return HttpResponse.json({ operationId: 'op-1', total: seriesIds.length, skipped: [] }, { status: 202 })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    onSearchAll.mockClear()
    const missing = () => canvas.findByRole('button', { name: /Missing\b.*Show series$/ })
    await userEvent.click(await missing())
    await expect(await missing()).toHaveAttribute('aria-pressed', 'true')
    await expect(await canvas.findByRole('button', { name: /^Sort by.*Most missing/ })).toBeVisible()
    const all = await canvas.findByRole('button', { name: /^Search all \d+$/ })
    const chapters = all.textContent?.match(/\d+/)?.[0]
    await userEvent.click(all)
    const dialog = await body(canvasElement).findByRole('dialog', { name: `Search for ${chapters} missing chapters?` })
    const series = Number((await within(dialog).findByText(/searches the sources of \d+ series/)).textContent?.match(/\d+/)?.[0])
    await userEvent.click(within(dialog).getByRole('button', { name: 'Search' }))
    await waitFor(() => expect(onSearchAll).toHaveBeenCalledTimes(1))
    await expect(onSearchAll.mock.calls[0][0]).toHaveLength(series)
    await waitFor(() => expect(body(canvasElement).queryByRole('dialog')).toBeNull())
    await userEvent.click(await missing())
    await expect(await missing()).toHaveAttribute('aria-pressed', 'false')
    await expect(await canvas.findByRole('button', { name: /^Sort by.*Title/ })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Search all/ })).toBeNull()
  },
}

/** An address with filters wins over what the open page shows; one without leaves the page alone. */
export const LinkArrivesWhileOpen: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Hiatus' } }),
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Link to="/library?monitored=monitored">Link with a filter</Link>
        <Link to="/library">Link without</Link>
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    const search = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent
    const monitored = () => canvas.findByRole('button', { name: /Monitored\b.*Show series$/ })
    await waitFor(() => expect(search()).toContain('status=Hiatus'))
    await userEvent.click(canvas.getByRole('link', { name: 'Link with a filter' }))
    await waitFor(async () => expect(await monitored()).toHaveAttribute('aria-pressed', 'true'))
    await expect(search()).toBe('?monitored=monitored')
    await userEvent.click(canvas.getByRole('link', { name: 'Link without' }))
    await waitFor(() => expect(search()).toBe('?monitored=monitored'))
    await expect(await monitored()).toHaveAttribute('aria-pressed', 'true')
  },
}
