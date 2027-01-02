import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { singleFailureGroup } from '../../.storybook/mocks/operations/queue'
import { QueueActions } from './QueueActions'

const meta = {
  component: QueueActions,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
} satisfies Meta<typeof QueueActions>

export default meta
type Story = StoryObj<typeof meta>

const openMenu = async (
  canvas: { findByRole: (role: string, options: { name: string }) => Promise<HTMLElement> },
  userEvent: { click: (element: Element) => Promise<void> },
) => userEvent.click(await canvas.findByRole('button', { name: 'More queue actions' }))

export const Default: Story = {
  args: { onClearQueue: fn() },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Retry failed' })).toBeVisible()
    await openMenu(canvas, userEvent)
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Remove failed' })).toBeVisible()
    await userEvent.click(await body.findByRole('menuitem', { name: 'Clear queue' }))
    await waitFor(() => expect(args.onClearQueue).toHaveBeenCalled())
  },
}

/** A phone keeps Retry behind the menu with the rest. */
export const Phone: Story = {
  args: { onClearQueue: fn() },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, userEvent)
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Retry failed' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Retry failed' })).toBeNull()
  },
}

export const RetryNarrowedByReason: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Retry failed' }))
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Retry failed downloads' })
    await userEvent.click(await within(dialog).findByRole('combobox', { name: 'Reason' }))
    await userEvent.click(await body.findByRole('option', { name: 'The source returned no pages' }))
    await waitFor(() =>
      expect(within(dialog).getByText('4 failed downloads match')).toBeVisible(),
    )
  },
}

export const RemoveWithTorrents: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, userEvent)
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove failed' }))
    const dialog = await body.findByRole('dialog', { name: 'Remove 8 failed downloads?' })
    await waitFor(() => expect(within(dialog).getByRole('checkbox', { name: "Don't grab removed releases again" })).toBeChecked())
    await waitFor(() => expect(within(dialog).getByText('8 failed downloads match')).toBeVisible())
    await expect(within(dialog).getByText("The failure details go too. This can't be undone.")).toBeVisible()
  },
}

const removeRequests = fn()

/** Remove asks first: Cancel sends nothing, and the counted button removes. */
export const RemoveAsksFirst: Story = {
  parameters: {
    msw: [
      http.post(api('/queue/remove-failed'), () => {
        removeRequests()
        return HttpResponse.json({ affected: 6 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    removeRequests.mockClear()
    await openMenu(canvas, userEvent)
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove failed' }))
    const dialog = await body.findByRole('dialog', { name: 'Remove 8 failed downloads?' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Remove 8 failed downloads?' })).toBeNull())
    await expect(removeRequests).not.toHaveBeenCalled()
    await openMenu(canvas, userEvent)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove failed' }))
    const again = await body.findByRole('dialog', { name: 'Remove 8 failed downloads?' })
    await userEvent.click(within(again).getByRole('button', { name: 'Remove 8 downloads' }))
    await expect(await body.findByText('Removed 6 failed downloads')).toBeVisible()
    await expect(removeRequests).toHaveBeenCalledOnce()
  },
}

const failedNow = fn()

/** Another one fails while the question stands: nothing goes, and the question counts again. */
export const RemoveCountsAgain: Story = {
  beforeEach: () => {
    failedNow.mockReset()
    failedNow.mockReturnValue({ count: 6, idSum: 21 })
  },
  parameters: {
    msw: [
      http.get(api('/queue/failed'), () => HttpResponse.json([{ ...singleFailureGroup[0], ...failedNow() }])),
      http.post(api('/queue/remove-failed'), async ({ request }) => {
        const { expected } = (await request.json()) as { expected: { count: number; idSum: number } }
        failedNow.mockReturnValue({ count: 7, idSum: 28 })
        return expected.count === 7 && expected.idSum === 28
          ? HttpResponse.json({ affected: 7 })
          : failWith(409, 'Other downloads have failed by now.')
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, userEvent)
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Remove failed' }))
    await userEvent.click(await body.findByRole('button', { name: 'Remove 6 downloads' }))
    await expect(await body.findByText('Other downloads have failed by now.')).toBeVisible()
    await expect(body.getAllByText('Other downloads have failed by now.')).toHaveLength(1)
    await userEvent.click(await body.findByRole('button', { name: 'Remove 7 downloads' }))
    await expect(await body.findByText('Removed 7 failed downloads')).toBeVisible()
  },
}

export const SingleReasonRetriesAtOnce: Story = {
  parameters: { msw: [http.get(api('/queue/failed'), () => HttpResponse.json(singleFailureGroup))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Retry failed' }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText('Retrying 6 failed downloads')).toBeVisible())
  },
}

export const OnlyTorrentsFailed: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/failed'), () =>
        HttpResponse.json([{ reasonKey: 'error.torrentImport.notInClient', sourceName: 'torrent', count: 2 }]),
      ),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, userEvent)
    await expect(await within(canvasElement.ownerDocument.body).findByRole('menuitem', { name: 'Remove failed' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Retry failed' })).not.toBeInTheDocument()
  },
}

export const NothingFailed: Story = {
  parameters: { msw: [http.get(api('/queue/failed'), () => HttpResponse.json([]))] },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'More queue actions' })).toBeNull())
  },
}

export const NothingFailedCanStillClear: Story = {
  args: { onClearQueue: fn() },
  parameters: { msw: [http.get(api('/queue/failed'), () => HttpResponse.json([]))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await openMenu(canvas, userEvent)
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Clear queue' })).toBeVisible()
    await expect(body.queryByRole('menuitem', { name: 'Remove failed' })).toBeNull()
  },
}
