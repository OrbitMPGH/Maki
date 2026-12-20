import { delay, http, HttpResponse } from 'msw'
import { adminMe, api, getJson, signedInAs } from '@sb/mocks/api'
import { rootFolders } from '@sb/mocks/operations/common'
import { scanCandidates } from '@sb/mocks/operations/import'
import { mswStory, bodyOf, clickBtn, clickRole, expect, goneText, isChecked, isDisabled, isEnabled, noText, openDialog, qHas, roleAttr, route, seeRole, seeText, textPlay, wf, within, type ClickUser, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import ImportPage from './ImportPage'

const meta = { component: ImportPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...route('/import', ['/import']) } } satisfies Meta<typeof ImportPage>
export default meta
type Story = StoryObj<typeof meta>
const restoreOnly = [getJson('/libraryimport/scan', scanCandidates.filter((c) => c.kind === 'restore'))]
async function pickRoot(canvas: Scope, el: HTMLElement, user: ClickUser, folder = '/library/manga') {
  await clickBtn(canvas, user, /^Root folder/)
  await clickRole(bodyOf(el), user, 'menuitemradio', folder)
}
const afterScan = (
  fn: (c: Scope, el: HTMLElement, u: ClickUser) => Promise<void>,
  msw?: NonNullable<Story['parameters']>['msw'],
): Story => ({
  ...(msw ? { parameters: { msw } } : {}),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await pickRoot(canvas, canvasElement, userEvent)
    await clickBtn(canvas, userEvent, 'Scan')
    if (!msw) await canvas.findByText('Moth Orchard')
    await fn(canvas, canvasElement, userEvent)
  },
})
export const BeforeScanning: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'button', /^Root folder/)
    await roleAttr(canvas, 'button', 'Scan', 'aria-disabled', 'true')
    await seeText(canvas, 'Choose a root folder')
  },
}
export const Scanning = afterScan(async (canvas, el) => {
  await goneText(canvas, 'Choose a root folder')
  await qHas(el, '[aria-busy] .table-panel')
}, [http.get(api('/libraryimport/scan'), async () => { await delay(60_000); return HttpResponse.json([]) })])
export const ScanFailed = afterScan(async (canvas) => {
  const failed = (await canvas.findByText("Couldn't scan the folder")).closest('[role="alert"]') as HTMLElement
  await expect(within(failed).getByRole('button', { name: 'Retry' })).toBeVisible()
  await noText(canvas, 'Choose a root folder')
}, [getJson('/libraryimport/scan', { error: 'The folder is not readable.' }, 500)])
export const NoRootFolders = mswStory([getJson('/rootfolder', [])], textPlay('No root folders yet'))
export const ScanResults = afterScan(async (canvas) => {
  await isEnabled(canvas, 'button', 'Import 3 selected')
  await seeText(canvas, 'searched as “Starlit Ferry”', '8 unrecognized', 'No metadata match found.')
  await seeRole(canvas, 'button', '3 ignored folders')
  await isChecked(canvas, 'switch', /Show 1 series already in the library/, false)
})
export const ShowSeriesAlreadyInLibrary = afterScan(async (canvas, _, user) => {
  await clickRole(canvas, user, 'switch', /Show 1 series already in the library/)
  await seeText(canvas, 'In library')
})
export const RestoreAnArchivedSeries = afterScan(async (canvas, el, user) => {
  await seeText(canvas, 'Restore Lantern Keepers')
  await expect(canvas.queryByRole('switch', { name: /already in the library/ })).not.toBeInTheDocument()
  await clickRole(canvas, user, 'checkbox', 'Restore Lantern Keepers')
  await seeRole(await openDialog(canvas, user, 'Restore 1 selected', 'Restore 1 folder?', el), 'button', 'Restore')
}, restoreOnly)
export const RestoreNeedsArchivePermission = afterScan(async (canvas) => {
  await canvas.findByRole('checkbox', { name: 'Restore Lantern Keepers' })
  await isDisabled(canvas, 'checkbox', 'Restore Lantern Keepers')
}, [signedInAs({ ...adminMe, isAdmin: false, permissionNames: adminMe.permissionNames.filter((p) => p !== 'ArchiveSeries') }), ...restoreOnly])
export const NothingToImport = afterScan(async (canvas) => { await seeText(canvas, 'Nothing to import') }, [getJson('/libraryimport/scan', [])])
export const PreviewSelected = afterScan(async (canvas, el, user) => {
  await seeText(await openDialog(canvas, user, 'Preview 3 selected', 'Import preview', el), 'The folder holds no readable comic files.')
  await expect(bodyOf(el).getAllByRole('dialog', { name: 'Import preview' })).toHaveLength(1)
})
export const ConfirmAndImport = afterScan(async (canvas, el, user) => {
  const dialog = await openDialog(canvas, user, 'Import 3 selected', 'Import 3 folders?', el)
  await isChecked(dialog, 'checkbox', /Standardize ComicInfo.xml/)
  await clickBtn(dialog, user, 'Import')
  await seeText(
    canvas,
    /Starlit Ferry \(2023\): added 41 files, linking once sources are found/,
    /The folder is read-only, nothing was changed\./,
    'Cover could not be downloaded, using the first page instead.',
  )
  await seeRole(canvas, 'button', 'Undo this import')
})
export const FindAMatchByHand = afterScan(async (canvas, el, user) => {
  const dialog = await openDialog(canvas, user, 'Find match', /Find a match for zz_unsorted_scans_2019/, el)
  await user.click(await dialog.findByRole('button', { name: /^Paper Crane Cartel\s?\d{4}$/ }, { timeout: 4000 }))
  await wf(() => expect(bodyOf(el).queryByRole('dialog')).not.toBeInTheDocument())
  await seeRole(canvas, 'button', 'Import 4 selected')
})
export const IgnoreAFolder = afterScan(async (canvas, _, user) => {
  await clickBtn(canvas, user, 'Ignore Moth Orchard')
  await wf(() => expect(canvas.queryByText('Moth Orchard')).not.toBeInTheDocument())
})
export const IgnoredFolders = afterScan(async (canvas, el, user) => {
  const dialog = await openDialog(canvas, user, '3 ignored folders', 'Ignored folders', el)
  await wf(async () => seeText(dialog, '_unsorted'))
})
export const RecentImportsListed: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await pickRoot(canvas, canvasElement, userEvent, rootFolders[0].path)
    await seeText(canvas, 'Recent imports', 'Imports can be undone for 30 days.')
  },
}
