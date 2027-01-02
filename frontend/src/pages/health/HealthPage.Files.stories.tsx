import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { useNavigate } from 'react-router-dom'
import type { FileDetail } from '../../api/health'
import {
  heldFilesPage,
  keptDuplicateDetail,
  missingMovedDetail,
  overview,
  spareDuplicateDetail,
} from '../../../.storybook/mocks/operations/health'
import { AfterSignIn } from '../../../.storybook/AfterSignIn'
import { detailsClosed, expectPlace, fileDetails, moreFileActions, openRow } from '../../../.storybook/fileDetails'
import { monoText } from '../../../.storybook/monoText'
import { toastsSaying } from '../../../.storybook/mocks/toasts'
import { expectPicked, pressInBar, selectionBar } from '../../../.storybook/selectionBar'
import HealthPage from './HealthPage'

const meta = {
  title: 'Pages/HealthPage/Files',
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [(Story) => <AfterSignIn><Story /></AfterSignIn>],
  parameters: { layout: 'fullscreen', router: { path: '/health', initialEntries: ['/health'] } },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

const tab = (name: string) => ({
  router: { path: '/health', initialEntries: [`/health?tab=${name}${name === 'files' ? '&view=files' : ''}`] },
})
const fileDetail = (detail: FileDetail) => http.get(api('/health/files/:id'), () => HttpResponse.json(detail))
const emptyList = { items: [], total: 0 }

export const FilesTab: Story = {
  parameters: tab('files'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(monoText('Lanterns Over Kasumi/Lanterns Over Kasumi - Ch.57.cbz'))).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('Not linked').length).toBeGreaterThan(0))
  },
}

export const FilesSearch: Story = {
  parameters: tab('files'),
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search file paths' }), 'Starlit')
    await waitFor(() => expect(canvas.queryByText(monoText(/Lanterns Over Kasumi\/Lanterns/))).not.toBeInTheDocument())
    await expect(await canvas.findByText(monoText('Starlit Ferry/Starlit Ferry - Ch.4.cbz'))).toBeVisible()
  },
}

function GoBack() {
  const navigate = useNavigate()
  return (
    <button type="button" onClick={() => void navigate(-1)}>
      Browser back
    </button>
  )
}

/** The address holds only the tab and the state, so Back brings the rest of the filters with it. */
export const BackRestoresTheFilters: Story = {
  parameters: {
    ...tab('files'),
    msw: [http.get(api('/health'), () => HttpResponse.json(overview({ openFindings: 6, openFiles: 5 })))],
  },
  render: () => (
    <>
      <GoBack />
      <HealthPage />
    </>
  ),
  play: async ({ canvas, userEvent }) => {
    const search = () => canvas.findByRole('textbox', { name: 'Search file paths' })
    await userEvent.type(await search(), 'Starlit')
    const back = canvas.getByRole('button', { name: 'Browser back' })
    await userEvent.click(canvas.getByRole('tab', { name: 'Overview' }))
    await userEvent.click(await canvas.findByRole('button', { name: /Show files/ }))
    await expect(await search()).toHaveValue('')
    await userEvent.click(back)
    await waitFor(() => expect(canvas.queryByRole('textbox', { name: 'Search file paths' })).not.toBeInTheDocument())
    await userEvent.click(back)
    await expect(await search()).toHaveValue('Starlit')
  },
}

export const FilesEmpty: Story = {
  parameters: { ...tab('files'), msw: [http.get(api('/health/files'), () => HttpResponse.json(emptyList))] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('No open file problems')).toBeVisible()
    await filterBy(canvas, (el) => userEvent.click(el), 'Corrupt')
    await expect(await canvas.findByText('No corrupt files')).toBeVisible()
    await expect(await canvas.findByText('All 6,200 files were scanned 3 hours ago.')).toBeVisible()
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search file paths' }), 'Starlit')
    await expect(await canvas.findByText('No files match')).toBeVisible()
  },
}

/** Nothing was ever scanned, so an empty list says nothing about the library yet. */
export const FilesNeverScanned: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.get(api('/health/files'), () => HttpResponse.json(emptyList)),
      http.get(api('/health'), () => HttpResponse.json(overview({ files: 0, scans: [], lastFullScan: null }))),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Run a scan to inventory the library.')).toBeVisible()
  },
}

/** A folder is offline: one note holds its files, its rows offer no fix, and the rest say how many files a press takes. */
export const FilesOnHold: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.get(api('/health/files'), () => HttpResponse.json(heldFilesPage)),
      http.get(api('/health/files/:id'), () => HttpResponse.json({ ...missingMovedDetail, moved: null, rootOffline: true })),
      http.get(api('/health'), () =>
        HttpResponse.json(
          overview({
            scanNotes: ['The last scan skipped /library/manga: it was offline.'],
            roots: [
              { id: 1, path: '/library/manga', offline: true, onHold: 147 },
              { id: 2, path: '/library/manhwa', offline: false, onHold: 0 },
            ],
          }),
        ),
      ),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('147 files are on hold')).toBeVisible()
    await expect(canvas.queryByText(/The last scan skipped/)).toBeNull()
    await filterBy(canvas, (el) => userEvent.click(el), 'Missing')
    await waitFor(() => expect(canvas.getAllByText('On hold')).toHaveLength(2))
    await expect(await canvas.findByRole('button', { name: 'Download 2 of 187' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Clear 2 of 187' })).toBeVisible()
    await expect(await canvas.findByText('2 at a time. The other 185 stay in the list.')).toBeVisible()
    const details = await openRow(canvasElement, userEvent, 0)
    await expect(await details.findByText('File is on hold')).toBeVisible()
    await expect(details.queryByRole('button', { name: 'Clear the record' })).toBeNull()
    const menu = await moreFileActions(canvasElement, userEvent)
    await expect(menu.getByRole('menuitem', { name: 'Rescan' })).toBeVisible()
    await expect(menu.queryByRole('menuitem', { name: 'Review record removal' })).toBeNull()
  },
}

/** The drive is still away and the check fails: the button says so. */
export const CheckAgainFails: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.get(api('/health/files'), () => HttpResponse.json(heldFilesPage)),
      http.get(api('/health'), () =>
        HttpResponse.json(overview({ roots: [{ id: 1, path: '/library/manga', offline: true, onHold: 147 }] })),
      ),
      http.post(api('/health/refresh'), () => failWith(500, 'The database is locked')),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Check again' }))
    await waitFor(() => expect(toastsSaying('The database is locked')).toHaveLength(1))
  },
}

export const FilesLoading: Story = {
  parameters: { ...tab('files'), msw: [http.get(api('/health/files'), () => neverResolve())] },
}

export const FilesLoadFailed: Story = {
  parameters: { ...tab('files'), msw: [http.get(api('/health/files'), () => failWith(500, 'The inventory could not be read'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The inventory could not be read')).toBeVisible()
  },
}

export const BulkSelectAndDelete: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('checkbox', { name: 'Select every file on this page' }))
    await expectPicked(canvasElement, '5 selected')
    await pressInBar(canvasElement, userEvent, 'Delete 5 archives')
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Delete 5 archives?' })
    const confirm = await within(dialog).findByRole('button', { name: 'Delete 5 archives' })
    await waitFor(() => expect(confirm).toBeDisabled())
    await expect(within(dialog).getByText('Chapter records, Wanted flags and reading history')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'I confirm permanent deletion of 5 archives.' }))
    await userEvent.click(confirm)
    await expect(await canvas.findByText('4 deleted, 1 refused:')).toBeVisible()
    // The refused one is still there to try again.
    await expectPicked(canvasElement, '1 selected')
  },
}

export const ReviewDamagedArchive: Story = {
  parameters: tab('files'),
  play: async ({ canvasElement, userEvent }) => {
    const details = await openRow(canvasElement, userEvent, 0)
    await expect(await details.findByText('Archive is damaged')).toBeVisible()
    await waitFor(async () => expect((await details.findAllByText('Page 12 failed its CRC check'))[0]).toBeVisible())
    const fetch = await details.findByRole('button', { name: 'Get a new copy' })
    await waitFor(() => expect(fetch).toBeEnabled())
    // The second answer is a review of its own, and the menu has the rest.
    await expect(details.getByRole('button', { name: 'Review permanent deletion' })).toBeVisible()
    const menu = await moreFileActions(canvasElement, userEvent)
    await userEvent.click(menu.getByRole('menuitem', { name: 'Choose a source' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Request replacement' })
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Download candidate for review' })).toBeEnabled())
  },
}

/** The answer is given and the details have moved on, so a failed Undo is said in a toast. */
export const UndoOfAnAnswerFails: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.put(api('/health/findings/:id'), async ({ request }) =>
        ((await request.json()) as { state: string }).state === 'open'
          ? failWith(409, 'The file changed since it was read')
          : HttpResponse.json({}),
      ),
    ],
  },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const details = await openRow(canvasElement, userEvent, 0)
    await userEvent.click((await details.findAllByRole('button', { name: 'Ignore this version' }))[0])
    await userEvent.click(await body.findByRole('button', { name: /^Undo/ }))
    // The panel has the same sentence in it: the toast is what says that the Undo failed.
    await expect(await body.findByText(/Undo failed: The file changed since it was read/)).toBeVisible()
  },
}

export const ReviewUnlinkedArchive: Story = {
  parameters: tab('files'),
  play: async ({ canvasElement, userEvent }) => {
    const details = await openRow(canvasElement, userEvent, 1)
    await waitFor(async () => expect(await details.findByText('Not linked to any chapter')).toBeVisible())
    await waitFor(() => expect(details.getByRole('button', { name: 'Import this archive' })).toBeVisible())
  },
}

export const ReviewDuplicateAgainstLinkedFile: Story = {
  parameters: tab('files'),
  play: async ({ canvasElement, userEvent }) => {
    const details = await openRow(canvasElement, userEvent, 2)
    await userEvent.click(details.getByRole('button', { name: 'Compare the two' }))
    const compare = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Compare the two' }))
    await waitFor(() => expect(compare.getByText('This archive')).toBeVisible())
    await expect(compare.getByText('Linked file')).toBeVisible()
    await userEvent.click(compare.getByRole('button', { name: 'Review linked file' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog', { name: 'Compare the two' })).toBeNull())
  },
}

const filterBy = async (
  canvas: { findByRole: (role: string, options: { name: RegExp }) => Promise<HTMLElement> },
  click: (el: HTMLElement) => Promise<void>,
  finding: string,
) => {
  const button = await canvas.findByRole('button', { name: /^Finding/ })
  await click(button)
  await click(await within(button.ownerDocument.body).findByRole('menuitemradio', { name: finding }))
}
const filterDuplicates = (
  canvas: Parameters<typeof filterBy>[0],
  click: (el: HTMLElement) => Promise<void>,
) => filterBy(canvas, click, 'Duplicate')

/** The Missing filter: a file found at a new path relinks in one click, a vanished folder clears or downloads as a group. */
export const FilesMissingFilter: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.post(api('/health/deletions/bulk'), async ({ request }) => {
        const call = (await request.json()) as { files: unknown[] }
        return HttpResponse.json({ deleted: call.files.length, failures: [] })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await filterBy(canvas, (el) => userEvent.click(el), 'Missing')
    await expect(await canvas.findByText('1 file found at a new path')).toBeVisible()
    await expect(await canvas.findByText('The Ninth Kitchen (2021)/The Ninth Kitchen - Ch.61.cbz')).toBeVisible()
    await expect(await canvas.findByText('2 files gone, nowhere else in the library')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Relink it' }))
    await expect(await body.findByText('Relinked 1 file')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Clear records' }))
    const dialog = await body.findByRole('dialog', { name: 'Clear 2 records?' })
    await expect(within(dialog).queryByRole('checkbox')).toBeNull()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Clear 2 records' }))
    await expect(await body.findByText('Cleared 2 records')).toBeVisible()
  },
}

/** The Unlinked filter sorted by what each file needs; the ready ones import in one click. */
export const FilesUnlinkedCases: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await filterBy(canvas, (el) => userEvent.click(el), 'Not linked')
    await expect(await canvas.findByText(/Nothing holds these chapters yet/)).toBeVisible()
    await expect(await canvas.findByText(/No series owns the folder these sit in/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Import it' }))
    await expect(await body.findByText('Imported 1 archive')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show only: Chapter already has a file' }))
    await waitFor(() => expect(canvas.queryByText(monoText('Starlit Ferry/Starlit Ferry - Ch.4.cbz'))).toBeNull())
    await expect(await canvas.findByText(monoText('Clockwork Tea House/Clockwork Tea House - Ch.18.cbz'))).toBeVisible()
  },
}

/** A selection with damaged files offers new copies for them, and only them. */
export const BulkGetNewCopies: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('checkbox', { name: 'Select every file on this page' }))
    await pressInBar(canvasElement, userEvent, 'Get a new copy')
    await expect(await within(canvasElement.ownerDocument.body).findByText('Requested 1 replacement')).toBeVisible()
  },
}

/** The Duplicate filter: one row per set of copies, the kept one leading, and a bar to delete every spare. */
export const FilesDuplicateGroups: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(keptDuplicateDetail)] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await filterDuplicates(canvas, (el) => userEvent.click(el))
    await expect(await canvas.findByText(monoText('Ashen Crown Regression/Ashen Crown Regression v10.cbz'))).toBeVisible()
    await expect(
      await canvas.findByRole('button', { name: 'Review Ashen Crown Regression/Ashen Crown Regression - Volume 10 (Digital).cbz' }),
    ).toBeVisible()
    await expect(await canvas.findByText(/1 spare copy is identical to a file that stays/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Delete the spare copy' }))
    const dialog = await body.findByRole('dialog', { name: 'Delete 1 spare copy?' })
    await expect(within(dialog).queryByRole('checkbox')).not.toBeInTheDocument()
    await expect(within(dialog).getByText('1 spare copy, nothing is lost')).toBeVisible()
    const confirm = await within(dialog).findByRole('button', { name: 'Delete spare copy' })
    await waitFor(() => expect(confirm).toBeEnabled())
  },
}

/** Selecting a set selects every copy, but delete only ever offers the spares. */
export const FilesDuplicateSelection: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await filterDuplicates(canvas, (el) => userEvent.click(el))
    await userEvent.click(
      await canvas.findByRole('checkbox', { name: 'Select every copy of Ashen Crown Regression/Ashen Crown Regression v10.cbz' }),
    )
    await expectPicked(canvasElement, '2 selected')
    await expect(within(await selectionBar(canvasElement)).getByRole('button', { name: 'Delete 1 archive' })).toBeVisible()
  },
}

const onDeletions = fn()

/**
 * What was picked as a duplicate stays one after the filter changes: its kept copy is never deleted. With
 * other files picked too, those go in a call of their own, before the spares.
 */
export const DuplicatePicksKeepTheirSense: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.post(api('/health/deletions/bulk'), async ({ request }) => {
        const call = (await request.json()) as { files: { fileId: number }[]; spares: boolean }
        onDeletions({ ids: call.files.map((f) => f.fileId), spares: call.spares })
        return HttpResponse.json({ deleted: call.files.length, failures: [] })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    onDeletions.mockClear()
    const page = within(canvasElement.ownerDocument.body)
    await filterDuplicates(canvas, (el) => userEvent.click(el))
    await userEvent.click(
      await canvas.findByRole('checkbox', { name: 'Select every copy of Ashen Crown Regression/Ashen Crown Regression v10.cbz' }),
    )
    await filterBy(canvas, (el) => userEvent.click(el), 'All findings')
    await expect(await page.findByText('0 on this page')).toBeVisible()
    const bar = within(await selectionBar(canvasElement))
    await userEvent.click(bar.getByRole('button', { name: 'Delete 1 archive' }))
    const first = await page.findByRole('dialog', { name: 'Delete 1 spare copy?' })
    await expect(within(first).getByText('1 spare copy, nothing is lost')).toBeVisible()
    await expect(within(first).getByText('1 kept copy stays')).toBeVisible()
    await userEvent.click(within(first).getByRole('button', { name: 'Cancel' }))

    await userEvent.click(await canvas.findByRole('checkbox', { name: 'Select every file on this page' }))
    await expect(await bar.findByText('5 on this page')).toBeVisible()
    await userEvent.click(bar.getByRole('button', { name: 'Delete 6 archives' }))
    const both = await page.findByRole('dialog', { name: 'Delete 6 archives?' })
    await expect(within(both).getByText('5 archives')).toBeVisible()
    await expect(within(both).getByText('1 spare copy')).toBeVisible()
    await expect(within(both).queryByText(/nothing is lost/)).toBeNull()
    await userEvent.click(within(both).getByRole('checkbox', { name: 'I confirm permanent deletion of 6 archives.' }))
    await userEvent.click(within(both).getByRole('button', { name: 'Delete 6 archives' }))
    await expect(await page.findByText('Deleted 6 archives')).toBeVisible()
    await expect(onDeletions.mock.calls.map(([call]) => (call as { spares: boolean }).spares)).toEqual([false, true])
    await expect(onDeletions).toHaveBeenLastCalledWith({ ids: [8], spares: true })
    await waitFor(() => expect(page.queryByRole('toolbar', { name: 'Selected files' })).toBeNull())
  },
}

/** Switching filters while the next page is still loading keeps old rows for layout but disables selection and mutations. */
export const FilesPlaceholderDisablesActions: Story = {
  parameters: {
    ...tab('files'),
    msw: [
      http.get(api('/health/files'), ({ request }) => {
        if (new URL(request.url).searchParams.get('kind') === 'missing') return neverResolve()
        return undefined
      }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    const selectAll = await canvas.findByRole('checkbox', { name: 'Select every file on this page' })
    await waitFor(() => expect(selectAll).toBeEnabled())
    await filterBy(canvas, (el) => userEvent.click(el), 'Missing')
    await waitFor(() => expect(selectAll).toBeDisabled())
    for (const checkbox of canvas.getAllByRole('checkbox')) {
      await expect(checkbox).toBeDisabled()
    }
  },
}

/** Opened from the kept copy: the spare goes in two clicks. */
export const ReviewKeptDuplicate: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(keptDuplicateDetail)] },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const details = await openRow(canvasElement, userEvent, 0)
    await expect(await details.findByText('2 identical copies')).toBeVisible()
    await expect(await details.findByText(/One other file is byte for byte the same as this one/)).toBeVisible()
    await expect(await details.findByText('Chapters read from it: Ch. 77–85')).toBeVisible()

    await userEvent.click(await details.findByRole('button', { name: 'Delete the spare copy' }))
    const confirm = await body.findByRole('dialog', { name: 'Delete the spare copy?' })
    await expect(within(confirm).getByText("This file stays and no chapter changes. This can't be undone.")).toBeVisible()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Delete spare copy' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Delete the spare copy?' })).toBeNull())

    // What it did is in a toast, and the next file has taken its place.
    await expect(await body.findByText('Deleted the spare copy')).toBeVisible()
    await expectPlace(canvasElement, '2 of 5')
  },
}

/** Deleting the kept copy is offered only because an identical copy in the same folder takes its chapters. Cancel keeps it; the confirm deletes it and the next file opens. */
export const ReviewKeptDuplicateDeleteInstead: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(keptDuplicateDetail)] },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const details = await openRow(canvasElement, userEvent, 0)
    const askTo = async () =>
      userEvent.click(
        (await moreFileActions(canvasElement, userEvent)).getByRole('menuitem', { name: 'Keep the other copy and delete this one instead' }),
      )
    await askTo()
    const confirm = await body.findByRole('dialog', { name: 'Delete this copy?' })
    await expect(await within(confirm).findByText(/Ch\. 77–85 then read from Ashen Crown Regression\/Ashen Crown Regression - Volume 10/)).toBeVisible()
    await userEvent.click(within(confirm).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Delete this copy?' })).toBeNull())
    await expect(details.getByText('2 identical copies')).toBeVisible()

    await askTo()
    const again = await body.findByRole('dialog', { name: 'Delete this copy?' })
    await userEvent.click(within(again).getByRole('button', { name: 'Delete this copy' }))
    await expect(await body.findByText(/^Deleted this copy\. Its chapters now read from /)).toBeVisible()
    await expectPlace(canvasElement, '2 of 5')
  },
}

/** Opened from the spare: its only rival is its own twin, so the unlinked comparison is not repeated. */
export const ReviewSpareDuplicate: Story = {
  parameters: { ...tab('files'), msw: [fileDetail(spareDuplicateDetail)] },
  play: async ({ canvasElement, userEvent }) => {
    const details = await openRow(canvasElement, userEvent, 0)
    await expect(await details.findByText(/This file is byte for byte the same as the copy marked Keep/)).toBeVisible()
    await expect(details.queryByText('Not linked to any chapter')).not.toBeInTheDocument()
    await expect(await details.findByRole('button', { name: 'Delete this copy' })).toBeVisible()
  },
}

/** Up and Down walk the list and the details follow. A box in the row is only a box. */
export const WalkingTheFiles: Story = {
  parameters: tab('files'),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('checkbox', { name: 'Select Starlit Ferry/Starlit Ferry - Ch.4.cbz' }))
    await detailsClosed(canvasElement)
    await openRow(canvasElement, userEvent, 0)
    await expectPlace(canvasElement, '1 of 5')
    const details = await fileDetails(canvasElement)
    await expect(await details.findByRole('link', { name: 'Lanterns Over Kasumi' })).toBeVisible()
    await userEvent.click(details.getByRole('button', { name: 'Next file' }))
    await expectPlace(canvasElement, '2 of 5')
    await expect(await details.findByText('Not linked to any chapter')).toBeVisible()
    await userEvent.click(details.getByRole('button', { name: 'Close' }))
    await detailsClosed(canvasElement)
  },
}

/** A link that names a file opens its details, and stops naming it once another one is open. */
export const LinkToAFile: Story = {
  parameters: { router: { path: '/health', initialEntries: ['/health?tab=files&view=files&file=4'] } },
  play: async ({ canvasElement, userEvent }) => {
    const details = await fileDetails(canvasElement)
    await expect(details.getByText('File is gone from disk')).toBeVisible()
    await expectPlace(canvasElement, '4 of 5')
    await userEvent.click(details.getByRole('button', { name: 'Next file' }))
    await expectPlace(canvasElement, '5 of 5')
  },
}
