import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { renamePlan, seriesMsw } from '../../.storybook/mocks/series'
import { RenameSeriesModal } from './RenameSeriesModal'

const previewing = (plan: ReturnType<typeof renamePlan>) =>
  seriesMsw(http.get(api('/series/:id/rename/preview'), () => HttpResponse.json(plan)))

const meta = {
  component: RenameSeriesModal,
  tags: ['ai-generated'],
  args: { seriesId: 1, opened: true, onClose: fn() },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof RenameSeriesModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Rename files' })

export const RenameApplies: Story = {
  args: { onClose: fn() },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const rename = await within(dialog).findByRole('button', { name: 'Rename files' })
    await waitFor(() => expect(rename).toBeEnabled())
    await userEvent.click(rename)
  },
}

export const AlreadyMatches: Story = {
  parameters: { msw: previewing(renamePlan(1, { hasChanges: false, folderChanged: false, files: [] })) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText(/already match the current naming formats/)).toBeVisible()
  },
}

export const Conflicts: Story = {
  parameters: {
    msw: previewing(renamePlan(1, { conflicts: ['Lanterns Over Kasumi (2021) - c004.cbz', 'Lanterns Over Kasumi (2021) - c008.cbz'] })),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Two chapters want one name')).toBeVisible()
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Rename files' })).toBeDisabled())
  },
}

/** A refused rename says why in the dialog and holds the button until a new preview, instead of a toast. */
export const RefusedSaysWhy: Story = {
  parameters: {
    msw: seriesMsw(
      http.post(api('/series/:id/rename'), () =>
        failWith(409, 'Series has an active download, wait for it to finish before renaming', 'error.seriesRename.activeDownload'),
      ),
    ),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const rename = await within(dialog).findByRole('button', { name: 'Rename files' })
    await waitFor(() => expect(rename).toBeEnabled())
    await userEvent.click(rename)
    await expect(await within(dialog).findByText('Nothing was renamed')).toBeVisible()
    await expect(within(dialog).getByText(/active download/)).toBeVisible()
    await waitFor(() => expect(rename).toBeDisabled())
  },
}

export const FilesOnly: Story = {
  parameters: { msw: previewing(renamePlan(1, { folderChanged: false })) },
}

export const Loading: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/rename/preview'), () => neverResolve())) },
}

export const PreviewFails: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/rename/preview'), () => failWith(500, 'The series folder is missing'))) },
  play: async ({ canvasElement }) => {
    const dialog = within(await dialogOf(canvasElement))
    await expect(await dialog.findByText("Couldn't preview the renames")).toBeVisible()
    await expect(dialog.getByText('The series folder is missing')).toBeVisible()
  },
}

const LONG_TITLE = 'The Lantern Keeper of the Kasumi Night Market Who Never Learned to Sleep'

/** On a phone, a long new name with tags wraps inside the dialog instead of running past its edge. */
export const LongNamesOnPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: {
    msw: previewing(
      renamePlan(1, {
        folderFrom: LONG_TITLE,
        folderTo: `${LONG_TITLE} (2021) [Official] [Digital]`,
        files: [1, 2, 3].map((n) => ({
          chapterFileId: 800 + n,
          from: `${LONG_TITLE} - Ch.${n}.cbz`,
          to: `${LONG_TITLE} (2021) - v01 c00${n} (Digital) [Official Translation] [SquareEnixMangaUpPlusEdition].cbz`,
        })),
      }),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await within(dialog).findAllByText(/SquareEnixMangaUpPlusEdition/)
    const names = dialog.querySelectorAll<HTMLElement>('.rename-to, .rename-from')
    await expect(names.length).toBeGreaterThan(0)
    for (const name of names) await expect(name.scrollWidth).toBeLessThanOrEqual(name.clientWidth)
    const body = dialog.querySelector<HTMLElement>('.mantine-Modal-body')!
    await expect(body.scrollWidth).toBeLessThanOrEqual(body.clientWidth)
  },
}
