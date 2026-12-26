import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { removalPreview } from '../../../.storybook/mocks/series'
import { RemoveSeriesDialog } from './RemoveSeriesDialog'

const retention = (days = 14) => http.get(api('/recyclebin/retention'), () => HttpResponse.json({ days }))

const meta = {
  component: RemoveSeriesDialog,
  tags: ['ai-generated'],
  args: {
    opened: true,
    onClose: fn(),
    onConfirm: fn(),
    onDeleteFilesChange: fn(),
    deleteFiles: false,
    title: 'Remove Lanterns Over Kasumi?',
    seriesIds: [1],
    coverUrl: '/api/v1/mediacover/1/cover.jpg',
  },
  parameters: { msw: [retention(), removalPreview()] },
} satisfies Meta<typeof RemoveSeriesDialog>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Remove Lanterns Over Kasumi?' })
    await expect(await within(dialog).findByText('The series and its 162 chapters, 40 read')).toBeVisible()
    await expect(within(dialog).getByText(/^Everyone's reading progress.* This can't be undone\.$/)).toBeVisible()
    await expect(within(dialog).getByText('159 files, 3.9 GB')).toBeVisible()
    await expect(within(dialog).getByRole('radio', { name: 'Keep' })).toBeChecked()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Cancel' }))
    await expect(args.onClose).toHaveBeenCalledOnce()
    await expect(args.onConfirm).not.toHaveBeenCalled()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Remove series' }))
    await expect(args.onConfirm).toHaveBeenCalledOnce()
  },
}

export const DeletingFiles: Story = {
  args: { deleteFiles: true },
  play: async ({ canvasElement }) => {
    await waitFor(() =>
      expect(within(canvasElement.ownerDocument.body).getByText(/recycle bin for 14 days/)).toBeVisible(),
    )
  },
}

export const TogglesFiles: Story = {
  render: function Render(args) {
    const [deleteFiles, setDeleteFiles] = useState(false)
    return <RemoveSeriesDialog {...args} deleteFiles={deleteFiles} onDeleteFilesChange={setDeleteFiles} />
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText('They stay on disk.')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('radio', { name: 'Delete' }))
    await expect(await within(dialog).findByText('They go to the recycle bin for 14 days.')).toBeVisible()
  },
}

/** Several at once: the numbers are for the whole selection, and there is no cover to show. */
export const Several: Story = {
  args: { title: 'Remove 3 series?', seriesIds: [1, 2, 3], coverUrl: undefined },
  play: async ({ canvasElement }) => {
    await expect(
      await within(canvasElement.ownerDocument.body).findByText('The series and their 162 chapters, 40 read'),
    ).toBeVisible()
  },
}

export const Counting: Story = {
  parameters: { msw: [retention(), http.post(api('/series/removal-preview'), () => neverResolve())] },
}

/** Without the numbers the lines still say what goes, and the button works. */
export const CountFails: Story = {
  parameters: { msw: [retention(), http.post(api('/series/removal-preview'), () => failWith(500))] },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(within(dialog).getByText('The series and its chapters')).toBeVisible(), { timeout: 5000 })
    await expect(within(dialog).getByText('Files on disk')).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Remove series' })).toBeEnabled()
  },
}

/** With the recycle bin off, nothing promises one. */
export const BinOff: Story = {
  args: { deleteFiles: true },
  parameters: { msw: [retention(0), removalPreview()] },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText(/^They are deleted for good\./)).toBeVisible()
    await expect(within(dialog).queryByText(/recycle bin/)).toBeNull()
  },
}

export const BinUnavailable: Story = {
  args: {
    deleteFiles: true,
    onConfirmPermanent: fn(),
  },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText(/^They are deleted for good\./)).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Delete permanently' })).toBeVisible()
  },
}

export const Removing: Story = {
  args: { loading: true },
}
