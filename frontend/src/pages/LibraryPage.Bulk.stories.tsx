import { Link, useLocation, useNavigate } from 'react-router-dom'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent as userEventApi, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { archivedLibraryHandlers, bulkJobHandlers, libraryHandlers, savedFilters, seedLibraryPrefs } from '../../.storybook/mocks/library'
import { expectPicked, pressInBar, selectionBar } from '../../.storybook/selectionBar'
import { markOf } from '../lib/reflow'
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

/** The menu of a saved filter that isn't open. */
async function savedFilterMenu(canvas: Canvas, userEvent: Pick<ReturnType<typeof userEventApi.setup>, 'pointer'>, name: RegExp) {
  const target = await canvas.findByRole('button', { name })
  const { left, top } = target.getBoundingClientRect()
  await userEvent.pointer({ keys: '[MouseRight]', target, coords: { clientX: left + 8, clientY: top + 8 } })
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
    await savedFilterMenu(canvas, userEvent, /^Ongoing and behind/)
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
    await savedFilterMenu(canvas, userEvent, /^Favourites/)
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
    await savedFilterMenu(canvas, userEvent, /^Favourites/)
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
    await userEvent.click(await canvas.findByRole('button', { name: /^Ongoing and behind/ }))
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
    await savedFilterMenu(canvas, userEvent, /^Favourites/)
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Move earlier' }))
    await waitFor(() => expect(onReorderFilters).toHaveBeenCalledWith([2, 1, 3]))
  },
}

export const NoSavedFilters: Story = {
  parameters: { msw: [http.get(api('/library/filters'), () => HttpResponse.json([])), ...libraryHandlers] },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('link', { name: /Lanterns Over Kasumi/ })
    await expect(canvasElement.querySelector('[data-shelf^="saved:"]')).toBeNull()
    await expect(canvas.getByRole('button', { name: 'Save these filters as a shelf' })).toHaveAttribute('aria-disabled', 'true')
  },
}

export const SelectMode: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await expectPicked(canvasElement, '0 selected')
    const bar = within(await selectionBar(canvasElement))
    await expect(bar.getByText('Click to pick, Shift-click for a run')).toBeVisible()
    await expect(bar.queryByRole('button', { name: 'Remove' })).toBeNull()
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'Snowfield Letters')
    await expectPicked(canvasElement, '2 selected')
    await expect(bar.getByRole('button', { name: 'Remove' })).toBeVisible()
    await userEvent.click(bar.getByRole('button', { name: 'All 14' }))
    await expectPicked(canvasElement, '14 selected')
    await expect(bar.getByRole('button', { name: 'All 14' })).toHaveAttribute('aria-pressed', 'true')
    await userEvent.click(bar.getByRole('button', { name: 'All 14' }))
    await expectPicked(canvasElement, '0 selected')
    // Done puts the focus back where the mode was started.
    await userEvent.click(bar.getByRole('button', { name: 'Done' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^select$/i })).toHaveFocus())
  },
}

export const SelectRangeWithShift: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await waitFor(() => expect(canvasElement.querySelectorAll('.cover-card').length).toBeGreaterThan(5))
    const cards = () => [...canvasElement.querySelectorAll<HTMLElement>('.cover-card')]
    await userEvent.click(cards()[1])
    await expectPicked(canvasElement, '1 selected')
    await userEvent.keyboard('{Shift>}')
    await userEvent.click(cards()[4])
    await userEvent.keyboard('{/Shift}')
    await expectPicked(canvasElement, '4 selected')
    await waitFor(() => expect(cards().slice(1, 5).every((c) => c.getAttribute('aria-checked') === 'true')).toBe(true))
    await waitFor(() => expect(cards()[0]).toHaveAttribute('aria-checked', 'false'))
  },
}

export const SelectModeList: Story = {
  beforeEach: () => seedLibraryPrefs({ view: 'list' }),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Paper Moon Detective')
    await expectPicked(canvasElement, '1 selected')
  },
}

export const SelectFiltered: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { status: 'Completed' } }),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent, /The Ninth Kitchen/)
    await userEvent.click(within(await selectionBar(canvasElement)).getByRole('button', { name: 'All 4' }))
    await expectPicked(canvasElement, '4 selected')
  },
}

export const ReaderSelectMode: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi')
    // A reader holds none of the library permissions, so no Tags, Monitoring or Remove buttons.
    const bar = within(await selectionBar(canvasElement))
    await expect(bar.queryByRole('button', { name: 'Tags' })).not.toBeInTheDocument()
    await expect(bar.queryByRole('button', { name: 'Remove' })).not.toBeInTheDocument()
    await expect(bar.getByRole('button', { name: 'Notifications' })).toBeVisible()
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
    await pressInBar(canvasElement, userEvent, 'Tags')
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
    await pressInBar(canvasElement, userEvent, 'Remove')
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
    await pressInBar(canvasElement, userEvent, 'Remove')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Remove 2 series?' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Remove 2 series' }))
    await expect(await body(canvasElement).findByText(/Remove: 2\/2 succeeded/)).toBeVisible()
  },
}

export const BulkMonitoringDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Clockwork Tea House')
    await pressInBar(canvasElement, userEvent, 'Monitoring')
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
    await pressInBar(canvasElement, userEvent, 'Search missing')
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
    await pressInBar(canvasElement, userEvent, 'Search missing')
    await expect(await body(canvasElement).findByText(/Search missing: 1\/2 succeeded, first error/)).toBeVisible()
  },
}

export const BulkAutoMatchDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Bluefin Boys', 'Grave Robber of the Seventh Hall', 'Neon Shrine Maiden')
    await pressInBar(canvasElement, userEvent, 'Auto-match')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Auto-match sources for 3 series' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Auto-match' }))
    await expect(await body(canvasElement).findByText('Auto-matching 3 series in the background.')).toBeVisible()
  },
}

export const BulkQualityProfileDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Snowfield Letters')
    await pressInBar(canvasElement, userEvent, 'Quality profile')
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
    await pressInBar(canvasElement, userEvent, 'Notifications')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Set notifications for 2 series' })
    await expect(await within(dialog).findByRole('radiogroup', { name: 'Notifications' })).toBeVisible()
  },
}

export const BulkMoveDialog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Iron Petal Academy')
    await pressInBar(canvasElement, userEvent, 'Move')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Move 1 series' })
    const move = await within(dialog).findByRole('button', { name: 'Move' })
    await waitFor(() => expect(move).toBeDisabled())
    await userEvent.click(await within(dialog).findByRole('combobox', { name: 'Destination root folder' }))
    await userEvent.click(await body(canvasElement).findByRole('option', { name: '/library/manhwa' }))
    await waitFor(() => expect(move).toBeEnabled())
  },
}

const search = (canvas: Canvas) => canvas.findByRole('textbox', { name: 'Filter library…' })
const onRemoveSeries = fn()

/** A search hides picks and drops none: the bar counts them, the window names them, and Remove takes all. */
export const HiddenPicksAreNamedAndRemoved: Story = {
  parameters: {
    msw: [
      http.delete(api('/series/:id'), ({ params }) => {
        onRemoveSeries(Number(params.id))
        return new HttpResponse(null, { status: 204 })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    onRemoveSeries.mockClear()
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'The Ninth Kitchen', 'Iron Petal Academy')
    await userEvent.type(await search(canvas), 'Lanterns Over Kasumi')
    await expectPicked(canvasElement, '3 selected, 2 hidden')

    // The picks alone, then the list as the search left it.
    const bar = within(await selectionBar(canvasElement))
    await userEvent.click(bar.getByRole('button', { name: '2 hidden' }))
    await expect(await canvas.findByRole('checkbox', { name: /The Ninth Kitchen/ })).toBeVisible()
    await expect(canvas.queryByRole('checkbox', { name: /Snowfield Letters/ })).toBeNull()
    await userEvent.click(bar.getByRole('button', { name: '2 hidden' }))
    await waitFor(() => expect(canvas.queryByRole('checkbox', { name: /The Ninth Kitchen/ })).toBeNull())

    await pressInBar(canvasElement, userEvent, 'Remove')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Remove 3 series?' })
    await expect(within(dialog).getByText('2 of them are hidden by the filter')).toBeVisible()
    await expect(within(dialog).getByText('The Ninth Kitchen, Iron Petal Academy')).toBeVisible()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Remove 3 series' }))
    await expect(await body(canvasElement).findByText(/Remove: 3\/3 succeeded/)).toBeVisible()
    await expect(onRemoveSeries.mock.calls.map(([id]) => id as number).sort()).toEqual([1, 2, 3])
  },
}

/** "All" under a search adds what the search shows, and nothing else. */
export const AllUnderASearchKeepsHiddenPicks: Story = {
  parameters: BulkTagDialog.parameters,
  play: async ({ canvas, canvasElement, userEvent }) => {
    onBulkTag.mockClear()
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Bluefin Boys')
    await userEvent.type(await search(canvas), 'Lanterns Over Kasumi')
    await expectPicked(canvasElement, '1 selected, 1 hidden')
    await userEvent.click(within(await selectionBar(canvasElement)).getByRole('button', { name: 'All 1' }))
    await expectPicked(canvasElement, '2 selected, 1 hidden')
    await pressInBar(canvasElement, userEvent, 'Tags')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Tag 2 series' })
    await expect(within(dialog).getByText('1 of them is hidden by the filter')).toBeVisible()
    await userEvent.click(await within(dialog).findByLabelText('Add'))
    await userEvent.click(await body(canvasElement).findByRole('option', { name: /^To re-read/ }))
    await userEvent.click(within(dialog).getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(onBulkTag).toHaveBeenCalledWith({ seriesIds: [8, 1], add: [2], remove: [] }))
  },
}

/** Escape in the search is about the search. Anywhere else it ends the mode. */
export const EscapeClearsTheSearchFirst: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Bluefin Boys')
    const field = await search(canvas)
    await userEvent.type(field, 'Lanterns')
    await expectPicked(canvasElement, '1 selected, 1 hidden')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(field).toHaveValue(''))
    await expectPicked(canvasElement, '1 selected')
    field.blur()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body(canvasElement).queryByRole('toolbar', { name: 'Selected series' })).toBeNull())
  },
}

const onArchive = fn()

/** After a refusal only the refused series is still picked, so a second try is about that one. */
export const ArchiveKeepsTheRefusedPicked: Story = {
  parameters: {
    msw: [
      http.post(api('/series/archive/bulk'), async ({ request }) => {
        const { seriesIds } = (await request.json()) as { seriesIds: number[] }
        onArchive(seriesIds)
        return HttpResponse.json({
          results: seriesIds.map((seriesId) =>
            seriesId === 3
              ? { seriesId, ok: false, code: 'error.series.busy', error: 'A download is running', permanentDeleteAvailable: false, deleted: 0, failed: 0 }
              : { seriesId, ok: true, code: null, error: null, permanentDeleteAvailable: false, deleted: 0, failed: 0 },
          ),
        })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    onArchive.mockClear()
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'The Ninth Kitchen', 'Iron Petal Academy')
    await pressInBar(canvasElement, userEvent, 'Archive')
    const dialog = await body(canvasElement).findByRole('dialog', { name: /^Archive 3 series\?$/ })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Archive' }))
    await expect(await body(canvasElement).findByText(/Archive: 2\/3 succeeded, first error: A download is running/)).toBeVisible()
    await expect(onArchive).toHaveBeenCalledWith([1, 2, 3])
    await expectPicked(canvasElement, '1 selected')
  },
}

/** The server archives the series and says how many files it could not remove; that is what the toast is about. */
export const ArchiveSaysWhichFilesStayed: Story = {
  parameters: {
    msw: [
      http.post(api('/series/archive/bulk'), async ({ request }) => {
        const { seriesIds } = (await request.json()) as { seriesIds: number[] }
        return HttpResponse.json({
          results: seriesIds.map((seriesId, i) => ({
            seriesId, ok: true, code: null, error: null, permanentDeleteAvailable: false, deleted: i, failed: 2,
          })),
        })
      }),
      ...libraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'The Ninth Kitchen')
    await pressInBar(canvasElement, userEvent, 'Archive')
    const dialog = await body(canvasElement).findByRole('dialog', { name: /^Archive 2 series\?$/ })
    await userEvent.click(await within(dialog).findByRole('radio', { name: 'Remove' }))
    await userEvent.click(within(dialog).getByRole('button', { name: /^Archive/ }))
    await expect(await body(canvasElement).findByText('Archived, but 4 files could not be removed')).toBeVisible()
    await expect(body(canvasElement).queryByText('Archived 2 series')).toBeNull()
  },
}

/** Nothing was archived, so no card may still count as on its way out. */
export const FailedArchiveLeavesNoExitMark: Story = {
  parameters: {
    msw: [http.post(api('/series/archive/bulk'), () => failWith(500, 'Could not archive')), ...libraryHandlers],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi')
    await pressInBar(canvasElement, userEvent, 'Archive')
    const dialog = await body(canvasElement).findByRole('dialog', { name: /^Archive 1 series\?$/ })
    await userEvent.click(within(dialog).getByRole('button', { name: /^Archive/ }))
    await expect(await body(canvasElement).findByText(/Could not archive/)).toBeVisible()
    await expect(markOf('series:1')).toBeUndefined()
  },
}

/** A series with files that stayed counts as failed and stays picked. */
export const RemoveFilesKeepsTheOnesWithFilesLeft: Story = {
  args: { scope: 'archived' },
  parameters: {
    router: { path: '/library/archived', initialEntries: ['/library/archived'] },
    msw: [
      http.post(api('/series/:id/archive/removefiles'), ({ params }) =>
        HttpResponse.json({ archivedAt: '2026-10-01T00:00:00Z', deleted: params.id === '2' ? 0 : 5, failed: params.id === '2' ? 3 : 0 }),
      ),
      ...archivedLibraryHandlers,
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent, /The Ninth Kitchen/)
    await pick(canvas, userEvent, 'The Ninth Kitchen', 'Paper Moon Detective')
    await pressInBar(canvasElement, userEvent, 'Remove files')
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Remove the files of 2 series?' })
    await userEvent.click(within(dialog).getByRole('button', { name: /^Remove/ }))
    await expect(
      await body(canvasElement).findByText('Remove files: 1/2 succeeded, first error: 3 files could not be removed'),
    ).toBeVisible()
    await expectPicked(canvasElement, '1 selected')
  },
}

function BothViews() {
  const navigate = useNavigate()
  const scope = useLocation().pathname.endsWith('/archived') ? 'archived' : 'library'
  return (
    <>
      <button type="button" onClick={() => void navigate(-1)}>
        Browser back
      </button>
      <LibraryPage scope={scope} />
    </>
  )
}

/** Archived is another list: going there ends the mode, and nothing picked comes along. */
export const ArchivedEndsTheSelection: Story = {
  parameters: { router: { initialEntries: ['/library/archived', '/library'] }, msw: archivedLibraryHandlers },
  render: () => <BothViews />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await enterSelectMode(canvas, userEvent)
    await pick(canvas, userEvent, 'Lanterns Over Kasumi', 'Bluefin Boys')
    await expectPicked(canvasElement, '2 selected')
    await userEvent.click(canvas.getByRole('button', { name: 'Browser back' }))
    await expect(await canvas.findByRole('link', { name: /Paper Moon Detective/ })).toBeVisible()
    await waitFor(() => expect(body(canvasElement).queryByRole('toolbar', { name: 'Selected series' })).toBeNull())
  },
}

/** Missing shows the series behind, most missing first; pressed again it puts the sort back. */
export const MissingFigureFilters: Story = {
  beforeEach: () => seedLibraryPrefs({ page: { sort: 'title' } }),
  play: async ({ canvas, userEvent }) => {
    const missing = () => canvas.findByRole('button', { name: /Missing\b.*Show series$/ })
    await userEvent.click(await missing())
    await expect(await missing()).toHaveAttribute('aria-pressed', 'true')
    await expect(await canvas.findByRole('button', { name: /^Sort by.*Most missing/ })).toBeVisible()
    await userEvent.click(await missing())
    await expect(await missing()).toHaveAttribute('aria-pressed', 'false')
    await expect(await canvas.findByRole('button', { name: /^Sort by.*Title/ })).toBeVisible()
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
