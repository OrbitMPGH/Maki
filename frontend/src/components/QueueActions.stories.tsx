import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getJson, postJson } from '../../.storybook/mocks/api'
import { singleFailureGroup } from '../../.storybook/mocks/operations/queue'
import { bodyOf, clickBtn, clickRole, dialogOf, isChecked, noRole, openDialog, seeRole, seeText, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import { QueueActions } from './QueueActions'

const meta = { component: QueueActions, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof QueueActions>
export default meta
type Story = StoryObj<typeof meta>

const failed = (data: Parameters<typeof getJson>[1]) => ({ msw: [getJson('/queue/failed', data)] })
const openMenu = async (c: Scope, u: ClickUser, el: HTMLElement) => { await clickBtn(c, u, 'More queue actions'); return bodyOf(el) }
const openRemove = async (c: Scope, u: ClickUser, el: HTMLElement) => {
  const b = await openMenu(c, u, el)
  await clickRole(b, u, 'menuitem', 'Remove failed')
  return { b, d: await dialogOf('Remove 8 failed downloads?', el) }
}
const removeRequests = fn()

export const Default: Story = {
  args: { onClearQueue: fn() },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await seeRole(canvas, 'button', 'Retry failed')
    const b = await openMenu(canvas, userEvent, canvasElement)
    await seeRole(b, 'menuitem', 'Remove failed')
    await clickRole(b, userEvent, 'menuitem', 'Clear queue')
    await waitFor(() => expect(args.onClearQueue).toHaveBeenCalled())
  },
}
export const RetryNarrowedByReason: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDialog(canvas, userEvent, 'Retry failed', 'Retry failed downloads', canvasElement)
    await clickRole(d, userEvent, 'combobox', 'Reason')
    await clickRole(bodyOf(canvasElement), userEvent, 'option', 'The source returned no pages')
    await waitFor(() => expect(d.getByText('4 failed downloads match')).toBeVisible())
  },
}
export const RemoveWithTorrents: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const { d } = await openRemove(canvas, userEvent, canvasElement)
    await isChecked(d, 'checkbox', "Don't grab removed torrent releases again")
    await waitFor(() => expect(d.getByText('8 failed downloads match')).toBeVisible())
    await expect(d.getByText("They leave the queue with their failure details. This can't be undone.")).toBeVisible()
  },
}
export const RemoveAsksFirst: Story = {
  parameters: { msw: [postJson('/queue/remove-failed', () => { removeRequests(); return { affected: 6 } })] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    removeRequests.mockClear()
    const { b, d } = await openRemove(canvas, userEvent, canvasElement)
    await clickBtn(d, userEvent, 'Cancel')
    await waitFor(() => expect(b.queryByRole('dialog', { name: 'Remove 8 failed downloads?' })).toBeNull())
    await expect(removeRequests).not.toHaveBeenCalled()
    await clickBtn((await openRemove(canvas, userEvent, canvasElement)).d, userEvent, 'Remove 8 downloads')
    await seeText(b, 'Removed 6 failed downloads')
    await expect(removeRequests).toHaveBeenCalledOnce()
  },
}
export const SingleReasonRetriesAtOnce: Story = {
  parameters: failed(singleFailureGroup),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Retry failed')
    await waitFor(async () => expect(await bodyOf(canvasElement).findByText('Retrying 6 failed downloads')).toBeVisible())
  },
}
export const OnlyTorrentsFailed: Story = {
  parameters: failed([{ reasonKey: 'error.torrentImport.notInClient', sourceName: 'torrent', count: 2 }]),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRole(await openMenu(canvas, userEvent, canvasElement), 'menuitem', 'Remove failed')
    await noRole(canvas, 'button', 'Retry failed')
  },
}
export const NothingFailed: Story = {
  parameters: failed([]),
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.queryByRole('button', { name: 'More queue actions' })).toBeNull()) },
}
export const NothingFailedCanStillClear: Story = {
  args: { onClearQueue: fn() }, parameters: failed([]),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = await openMenu(canvas, userEvent, canvasElement)
    await seeRole(b, 'menuitem', 'Clear queue'); await noRole(b, 'menuitem', 'Remove failed')
  },
}
