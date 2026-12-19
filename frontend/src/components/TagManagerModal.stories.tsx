import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { api, failApi, getFail, getHang, getJson, spyJson } from '../../.storybook/mocks/api'
import { libraryHandlers } from '../../.storybook/mocks/library'
import { bodyOf, calledWith, clickBtn, clickText, dialogOf, noText, seeRole, seeText } from '../../.storybook/storyHelpers'
import { TagManagerModal } from './TagManagerModal'

const tagMsw = (h: HttpHandler) => ({ parameters: { msw: [h, ...libraryHandlers] } })
const modal = (el: HTMLElement) => dialogOf('Manage tags', el)
const meta = { component: TagManagerModal, tags: ['ai-generated'], args: { opened: true, onClose: fn() }, parameters: { layout: 'fullscreen', msw: libraryHandlers } } satisfies Meta<typeof TagManagerModal>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: async ({ canvasElement }) => { await seeText(await modal(canvasElement), 'Favourites', 'Waiting for volume', '0 series') } }
export const Empty: Story = { ...tagMsw(getJson('/tags', [])), play: async ({ canvasElement }) => { await seeText(await modal(canvasElement), 'No tags yet') } }
export const Loading: Story = {
  ...tagMsw(getHang('/tags')),
  play: async ({ canvasElement }) => { const d = await modal(canvasElement); await seeRole(d, 'textbox', 'New tag…'); await noText(d, 'No tags yet') },
}
export const LoadFailed: Story = {
  ...tagMsw(getFail('/tags', 500)),
  play: async ({ canvasElement }) => { const d = await modal(canvasElement); await seeText(d, "Couldn't load your tags"); await expect(d.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
const onCreate = fn(), onRename = fn(), onRecolour = fn(), onDelete = fn()
export const CreateTag: Story = {
  ...tagMsw(spyJson<{ label: string }>('post', '/tags', (p) => onCreate(p), (p) => ({ id: 50, label: p.label, color: 'blue', seriesCount: 0 }))),
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    const add = await d.findByRole('button', { name: 'Add' })
    await waitFor(() => expect(add).toBeDisabled())
    await userEvent.type(await d.findByRole('textbox', { name: 'New tag…' }), 'Read on the train')
    await userEvent.click(add)
    await calledWith(onCreate, { label: 'Read on the train' })
  },
}
export const RenameTag: Story = {
  ...tagMsw(spyJson('put', '/tags/:id', (b, p) => onRename(p.id, b), { id: 1, label: 'All-time favourites', color: 'red', seriesCount: 3 })),
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await clickBtn(d, userEvent, 'Rename Favourites')
    const input = await d.findByRole('textbox', { name: 'Rename Favourites' })
    await userEvent.clear(input)
    await userEvent.type(input, 'All-time favourites{Enter}')
    await calledWith(onRename, '1', { label: 'All-time favourites' })
  },
}
export const ChangeColour: Story = {
  ...tagMsw(spyJson('put', '/tags/:id', (b, p) => onRecolour(p.id, b), { id: 3, label: 'Comfort reads', color: 'grape', seriesCount: 3 })),
  play: async ({ canvasElement, userEvent }) => {
    await clickText(await modal(canvasElement), userEvent, 'Comfort reads')
    const swatches = await bodyOf(canvasElement).findAllByRole('button', { name: /^Colour / })
    await expect(swatches.length).toBeGreaterThan(5)
    await userEvent.click(swatches[1])
    await calledWith(onRecolour, '3', { color: 'grape' })
  },
}
export const ChangeColourFromKeyboard: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const trigger = await (await modal(canvasElement)).findByRole('button', { name: 'Change the colour of Favourites' })
    trigger.focus()
    await userEvent.keyboard('{Enter}')
    await seeRole(bodyOf(canvasElement), 'button', 'Colour blue')
  },
}
export const DeleteTag: Story = {
  ...tagMsw(http.delete(api('/tags/:id'), ({ params }) => { onDelete(params.id); return new HttpResponse(null, { status: 204 }) })),
  play: async ({ canvasElement, userEvent }) => {
    await clickBtn(await modal(canvasElement), userEvent, 'Delete Shared with Sam')
    const confirm = await dialogOf('Delete Shared with Sam?', canvasElement)
    await expect(await confirm.findByText("It comes off 2 series. This can't be undone.")).toBeInTheDocument()
    await clickBtn(confirm, userEvent, 'Delete tag')
    await calledWith(onDelete, '5')
  },
}
export const CreateFails: Story = {
  ...tagMsw(failApi('post', '/tags', 500, 'Could not save the tag')),
  play: async ({ canvasElement, userEvent }) => {
    const d = await modal(canvasElement)
    await userEvent.type(await d.findByRole('textbox', { name: 'New tag…' }), 'Doomed')
    await clickBtn(d, userEvent, 'Add')
    await waitFor(() => expect(d.getByRole('textbox', { name: 'New tag…' })).toHaveValue('Doomed'))
  },
}
export const Closed: Story = { args: { opened: false } }
export const EscapeClosesOnlyTheConfirm: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await clickBtn(await modal(canvasElement), userEvent, 'Delete Shared with Sam')
    await body.findByRole('dialog', { name: 'Delete Shared with Sam?' })
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Delete Shared with Sam?' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
    await expect(body.getByRole('dialog', { name: 'Manage tags' })).toBeVisible()
  },
}
export const EscapeCancelsOnlyTheRename: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement), d = await modal(canvasElement)
    await clickBtn(d, userEvent, 'Rename Favourites')
    await userEvent.type(await d.findByRole('textbox', { name: 'Rename Favourites' }), ' and more')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(d.queryByRole('textbox', { name: 'Rename Favourites' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
    await expect(body.getByRole('dialog', { name: 'Manage tags' })).toBeVisible()
  },
}
