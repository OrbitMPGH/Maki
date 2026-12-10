import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { archivePreview } from '../../../.storybook/mocks/series'
import { RestoreSeriesDialog } from './RestoreSeriesDialog'

const meta = {
  component: RestoreSeriesDialog,
  tags: ['ai-generated'],
  args: {
    opened: true,
    onClose: fn(),
    onRestore: fn(),
    removedCount: 142,
  },
} satisfies Meta<typeof RestoreSeriesDialog>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText('Download the 142 removed chapters again?')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Restore and download' }))
    await waitFor(() => expect(args.onRestore).toHaveBeenCalledWith(true))
  },
}

export const RestoreOnly: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('radio', { name: /Restore only/ }))
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Restore only' }))
    await waitFor(() => expect(args.onRestore).toHaveBeenCalledWith(false))
  },
}

export const OneChapter: Story = {
  args: { removedCount: 1 },
  play: async ({ canvasElement }) => {
    await expect(
      await within(canvasElement.ownerDocument.body).findByText('Download the 1 removed chapter again?'),
    ).toBeVisible()
  },
}

export const WithoutDownloadPermission: Story = {
  args: { canDownload: false },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByRole('button', { name: 'Restore only' })).toBeVisible()
    await expect(within(dialog).queryByRole('radio')).toBeNull()
    await expect(within(dialog).queryByRole('button', { name: 'Restore and download' })).toBeNull()
    // The body says what happens, and the footer offers no "chapters wanted" count for a download
    // that is not on offer.
    await expect(within(dialog).getByText('Restores the series without downloading anything.')).toBeVisible()
    await expect(within(dialog).queryByText(/chapters? wanted/)).toBeNull()
  },
}

/** One series: the count is what the server would queue, removed chapters no longer wanted left out. */
export const SingleSeries: Story = {
  args: { seriesId: 1, removedCount: undefined },
  parameters: { msw: [archivePreview({ redownloadableChapters: 96 })] },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText('Download the 96 removed chapters again?')).toBeVisible()
    await expect(await within(dialog).findByRole('button', { name: 'Restore and download' })).toBeVisible()
  },
}

/** Every removed chapter was unwanted since: nothing to download, so only a plain restore is offered. */
export const NothingToDownload: Story = {
  args: { seriesId: 1, removedCount: undefined },
  parameters: { msw: [archivePreview({ redownloadableChapters: 0 })] },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByRole('button', { name: 'Restore' })).toBeVisible()
    await waitFor(() => expect(within(dialog).queryByRole('radio')).toBeNull())
  },
}

export const Restoring: Story = {
  args: { loading: true },
}
