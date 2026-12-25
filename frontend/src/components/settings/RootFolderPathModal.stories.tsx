import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api } from '../../../.storybook/mocks/api'
import type { RootFolderPathCheck } from '../../api/hooks'
import { RootFolderPathModal } from './RootFolderPathModal'

const folder = { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true }

const check = (path: string): RootFolderPathCheck => ({
  id: 1,
  oldPath: folder.path,
  path,
  series: 24,
  foldersFound: 24,
  foldersMissing: 0,
  missingFolders: [],
  busy: [],
  warnings: [],
})

const meta = {
  component: RootFolderPathModal,
  tags: ['ai-generated'],
  args: { folder, onClose: fn(), onRemove: fn() },
  parameters: {
    msw: settingsMsw(
      http.post(api('/rootfolder/:id/path/check'), async ({ request }) => {
        const { path } = (await request.json()) as { path: string }
        return HttpResponse.json(check(path))
      }),
    ),
  },
} satisfies Meta<typeof RootFolderPathModal>

export default meta
type Story = StoryObj<typeof meta>

const modalOf = async (canvasElement: HTMLElement) =>
  within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Edit root folder' }))

/** Save is held until a check has run, and the footer says so. */
export const NotCheckedYet: Story = {
  play: async ({ canvasElement }) => {
    const modal = await modalOf(canvasElement)
    await expect(await modal.findByText('Check the new path before saving.')).toBeVisible()
    await expect(modal.getByRole('button', { name: 'Save path' })).toBeDisabled()
  },
}

/** Checking the path the folder already has leaves Save off, with the reason in the footer. */
export const SamePath: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const modal = await modalOf(canvasElement)
    await expect(await modal.findByRole('textbox', { name: 'New path' })).toHaveValue(folder.path)
    await userEvent.click(modal.getByRole('button', { name: 'Check' }))
    await expect(await modal.findByText("This is already the root folder's path.")).toBeVisible()
    await expect(modal.getByRole('button', { name: 'Save path' })).toBeDisabled()
  },
}

/** A checked new path clears the footer and turns Save on. */
export const ReadyToSave: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const modal = await modalOf(canvasElement)
    const field = await modal.findByRole('textbox', { name: 'New path' })
    await userEvent.clear(field)
    await userEvent.type(field, '/mnt/new/manga')
    await userEvent.click(modal.getByRole('button', { name: 'Check' }))
    await expect(await modal.findByText('All 24 series folders are there.')).toBeVisible()
    await waitFor(() => expect(modal.getByRole('button', { name: 'Save path' })).toBeEnabled())
    await expect(modal.queryByText('Check the new path before saving.')).toBeNull()
  },
}
