import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { api, getFail, getHang, getJson, neverResolve } from '../../.storybook/mocks/api'
import type { FileDetail } from '../api/health'
import { keptDuplicateDetail, spareDuplicateDetail } from '../../.storybook/mocks/operations/health'
import { monoText } from '../../.storybook/monoText'
import { bodyOf, clickBtn, clickRole, dialogOf, isDisabled, isEnabled, noRole, openDialog, route, seeRole, seeText, textPlay, withAfterSignIn, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import HealthPage from './HealthPage'

const meta = {
  title: 'Pages/HealthPage/Files',
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [withAfterSignIn],
  parameters: { layout: 'fullscreen', ...route('/health', ['/health?tab=files']) },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>

const fileDetail = (detail: FileDetail) => ({ msw: [getJson('/health/files/:id', detail)] })
const openReview = async (canvas: Scope, user: ClickUser, el: HTMLElement, idx = 0) => {
  await user.click((await canvas.findAllByRole('button', { name: 'Review' }))[idx])
  return dialogOf('Review archive', el)
}
const filterBy = async (canvas: Scope, user: ClickUser, finding: string) =>
  clickBtn(within(await canvas.findByRole('group', { name: 'Filter by finding' })), user, finding)

export const FilesTab: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, monoText('Lanterns Over Kasumi/Lanterns Over Kasumi - Ch.57.cbz'))
    await waitFor(() => expect(canvas.getAllByText('Not linked').length).toBeGreaterThan(0))
  },
}

export const FilesSearch: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Search file paths' }), 'Starlit')
    await waitFor(() => expect(canvas.queryByText(monoText(/Lanterns Over Kasumi\/Lanterns/))).not.toBeInTheDocument())
    await seeText(canvas, monoText('Starlit Ferry/Starlit Ferry - Ch.4.cbz'))
  },
}

export const FilesEmpty: Story = { parameters: { msw: [getJson('/health/files', { items: [], total: 0 })] }, play: textPlay('No files match') }
export const FilesLoading: Story = { parameters: { msw: [getHang('/health/files')] } }
export const FilesLoadFailed: Story = { parameters: { msw: [getFail('/health/files', 500, 'The inventory could not be read')] }, play: textPlay('The inventory could not be read') }

export const BulkSelectAndDelete: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickRole(canvas, userEvent, 'checkbox', 'Select every file on this page')
    await seeText(canvas, '5 selected')
    const dialog = await openDialog(canvas, userEvent, 'Delete', 'Delete 5 archives?', canvasElement)
    await isDisabled(dialog, 'button', 'Delete 5 archives')
    await clickRole(dialog, userEvent, 'checkbox', 'I confirm permanent deletion of 5 archives.')
    await clickBtn(dialog, userEvent, 'Delete 5 archives')
    await seeText(canvas, '4 deleted, 1 refused:')
  },
}

export const ReviewDamagedArchive: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    await seeText(dialog, 'Archive is damaged')
    await waitFor(async () => expect((await dialog.findAllByText('Page 12 failed its CRC check'))[0]).toBeVisible())
    await isEnabled(dialog, 'button', 'Get a new copy')
    await noRole(dialog, 'button', 'Download candidate for review')
    await clickBtn(dialog, userEvent, 'Other actions')
    await waitFor(async () => expect(await dialog.findByText('Request replacement', { selector: 'h3' })).toBeVisible())
    await isEnabled(dialog, 'button', 'Download candidate for review')
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Review permanent deletion' })).toBeVisible())
  },
}

export const ReviewUnlinkedArchive: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 1)
    await waitFor(async () => expect(await dialog.findByText('Not linked to any chapter')).toBeVisible())
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Import this archive' })).toBeVisible())
  },
}

export const ReviewDuplicateAgainstLinkedFile: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 2)
    await waitFor(async () => expect(await dialog.findByText('This archive')).toBeVisible())
    await waitFor(() => expect(dialog.getByText('Linked file')).toBeVisible())
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Review linked file' })).toBeVisible())
  },
}

export const FilesMissingFilter: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await filterBy(canvas, userEvent, 'Missing')
    await seeText(canvas, '1 file found at a new path', 'The Ninth Kitchen (2021)/The Ninth Kitchen - Ch.61.cbz', '2 files gone, nowhere else in the library')
    await clickBtn(canvas, userEvent, 'Relink it')
    await seeText(body, 'Relinked 1 file')
    await clickBtn(canvas, userEvent, 'Clear records')
    await seeRole(body, 'dialog', 'Delete 2 archives?')
  },
}

export const FilesUnlinkedCases: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await filterBy(canvas, userEvent, 'Not linked')
    await seeText(canvas, /Nothing holds these chapters yet/, /No series owns the folder these sit in/)
    await clickBtn(canvas, userEvent, 'Import it')
    await seeText(bodyOf(canvasElement), 'Imported 1 archive')
    await clickBtn(canvas, userEvent, 'Show only: Chapter already has a file')
    await waitFor(() => expect(canvas.queryByText(monoText('Starlit Ferry/Starlit Ferry - Ch.4.cbz'))).toBeNull())
    await seeText(canvas, monoText('Clockwork Tea House/Clockwork Tea House - Ch.18.cbz'))
  },
}

export const BulkGetNewCopies: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickRole(canvas, userEvent, 'checkbox', 'Select every file on this page')
    await clickBtn(canvas, userEvent, 'Get a new copy')
    await seeText(bodyOf(canvasElement), 'Requested 1 replacement')
  },
}

export const FilesDuplicateGroups: Story = {
  parameters: fileDetail(keptDuplicateDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await filterBy(canvas, userEvent, 'Duplicate')
    await seeText(canvas, monoText('Ashen Crown Regression/Ashen Crown Regression v10.cbz'), /1 spare copy is identical to a file that stays/)
    await seeRole(canvas, 'button', 'Review Ashen Crown Regression/Ashen Crown Regression - Volume 10 (Digital).cbz')
    const dialog = await openDialog(canvas, userEvent, 'Delete the spare copy', 'Delete 1 spare copy?', canvasElement)
    await expect(dialog.queryByRole('checkbox')).not.toBeInTheDocument()
    await isEnabled(dialog, 'button', 'Delete spare copy')
  },
}

export const FilesDuplicateSelection: Story = {
  play: async ({ canvas, userEvent }) => {
    await filterBy(canvas, userEvent, 'Duplicate')
    await clickRole(canvas, userEvent, 'checkbox', 'Select every copy of Ashen Crown Regression/Ashen Crown Regression v10.cbz')
    await seeText(canvas, '2 selected')
    await isEnabled(canvas, 'button', 'Delete 1 spare copy')
  },
}

export const FilesPlaceholderDisablesActions: Story = {
  parameters: { msw: [http.get(api('/health/files'), ({ request }) => (new URL(request.url).searchParams.get('kind') === 'missing' ? neverResolve() : undefined))] },
  play: async ({ canvas, userEvent }) => {
    const selectAll = await canvas.findByRole('checkbox', { name: 'Select every file on this page' })
    await waitFor(() => expect(selectAll).toBeEnabled())
    await filterBy(canvas, userEvent, 'Missing')
    await waitFor(() => expect(selectAll).toBeDisabled())
    for (const checkbox of canvas.getAllByRole('checkbox')) await expect(checkbox).toBeDisabled()
  },
}

export const ReviewKeptDuplicate: Story = {
  parameters: fileDetail(keptDuplicateDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    await seeText(dialog, 'Identical copies', /One other file is byte for byte the same as this one/, 'Chapters read from it: Ch. 77–85')
    await expect(dialog.queryByRole('button', { name: 'Download candidate for review' })).not.toBeInTheDocument()
    const confirm = await openDialog(dialog, userEvent, 'Delete the spare copy', 'Delete the spare copy?', canvasElement)
    await expect(confirm.getByText("This file stays and no chapter changes. This can't be undone.")).toBeVisible()
    await clickBtn(confirm, userEvent, 'Delete spare copy')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'Delete the spare copy?' })).toBeNull())
    await clickBtn(dialog, userEvent, 'Other actions')
    await seeRole(dialog, 'button', 'Download candidate for review')
  },
}

export const ReviewKeptDuplicateDeleteInstead: Story = {
  parameters: fileDetail(keptDuplicateDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    const body = bodyOf(canvasElement)
    const trigger = 'Keep the other copy and delete this one instead'
    const confirm = await openDialog(dialog, userEvent, trigger, 'Delete this copy?', canvasElement)
    await seeText(confirm, /Ch\. 77–85 then read from Ashen Crown Regression\/Ashen Crown Regression - Volume 10/)
    await clickBtn(confirm, userEvent, 'Cancel')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Delete this copy?' })).toBeNull())
    await expect(dialog.getByText('Identical copies')).toBeVisible()
    const again = await openDialog(dialog, userEvent, trigger, 'Delete this copy?', canvasElement)
    await clickBtn(again, userEvent, 'Delete this copy')
    await seeText(body, /^Deleted this copy\. Its chapters now read from /)
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Review archive' })).toBeNull())
  },
}

export const ReviewSpareDuplicate: Story = {
  parameters: fileDetail(spareDuplicateDetail),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openReview(canvas, userEvent, canvasElement, 0)
    await seeText(dialog, /This file is byte for byte the same as the copy marked Keep/)
    await expect(dialog.queryByText('Not linked to any chapter')).not.toBeInTheDocument()
    await seeRole(dialog, 'button', 'Delete this copy')
  },
}
