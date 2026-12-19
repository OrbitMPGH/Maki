import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { readerNotes } from '../../../.storybook/mocks/notes'
import { bodyOf, calledWith, clickBtn, isDisabled, noRole, noText, openDialog, seeText, textPlay, withBox } from '../../../.storybook/storyHelpers'
import NoteThread, { type NoteThreadActions } from './NoteThread'

const remove = fn(async () => {})
const actions: NoteThreadActions = { reply: fn(async () => {}), update: fn(async () => {}), remove }
const byId = (id: number) => readerNotes.find((n) => n.id === id)!

const meta = {
  component: NoteThread, tags: ['ai-generated'], args: { note: byId(2), actions, pageCount: 18 },
  decorators: [withBox({ maxWidth: 420, padding: 16 })],
} satisfies Meta<typeof NoteThread>
export default meta
type Story = StoryObj<typeof meta>

export const SharedThread: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await seeText(canvas, 'Rin', 'Another reader', 'Page 12')
    await clickBtn(canvas, userEvent, 'Reply')
    const box = await canvas.findByRole('textbox', { name: 'Write a reply' })
    await waitFor(() => expect(box).toHaveFocus())
    await userEvent.type(box, 'Same here')
    await clickBtn(canvas, userEvent, 'Reply')
    await calledWith(args.actions.reply, 2, 'Same here')
  },
}
export const OwnPrivateNote: Story = {
  args: { note: byId(1) },
  play: async ({ canvas }) => { await seeText(canvas, 'You', 'Private'); await noRole(canvas, 'button', 'Reply') },
}
export const DeleteAsksFirst: Story = {
  args: { note: byId(1) },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    remove.mockClear()
    const d1 = await openDialog(canvas, userEvent, 'Delete', 'Delete this note?', canvasElement)
    await seeText(d1, "This can't be undone.")
    await clickBtn(d1, userEvent, 'Cancel')
    await waitFor(() => expect(b.queryByRole('dialog', { name: 'Delete this note?' })).toBeNull())
    await expect(args.actions.remove).not.toHaveBeenCalled()
    const d2 = await openDialog(canvas, userEvent, 'Delete', 'Delete this note?', canvasElement)
    await clickBtn(d2, userEvent, 'Delete note')
    await calledWith(args.actions.remove, 1)
    await waitFor(() => expect(b.queryByRole('dialog', { name: 'Delete this note?' })).toBeNull())
  },
}
export const EditingOwnNote: Story = {
  args: { note: byId(1) },
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Edit')
    const box = await canvas.findByRole('textbox', { name: 'Write a note' })
    await waitFor(() => expect(box).toHaveFocus())
    await userEvent.clear(box)
    await userEvent.type(box, 'Rewritten')
    await clickBtn(canvas, userEvent, 'Save')
    await calledWith(args.actions.update, 1, { body: 'Rewritten' })
  },
}
export const Tombstone: Story = { args: { note: byId(7) }, play: textPlay('Note deleted', 'I wrote this one down before it went.') }
export const RemovedByAdmin: Story = { args: { note: { ...byId(7), deleted: 'moderator' } }, play: textPlay('Removed by an admin') }
export const DeletedAccount: Story = { args: { note: { ...byId(2), author: null, replies: [] } }, play: textPlay('Deleted account') }
export const FoldedUntilFinished: Story = {
  args: { fold: true },
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, 'Tap to show')
    await noText(canvas, /Best fight so far/)
    await clickBtn(canvas, userEvent, /Rin/)
    await seeText(canvas, /Best fight so far/)
  },
}
export const FoldSparesOwnNotes: Story = {
  args: { note: byId(1), fold: true },
  play: async ({ canvas }) => { await seeText(canvas, /tea cups/); await noText(canvas, 'Tap to show') },
}
export const PageChipJumps: Story = {
  args: { onGoToPage: fn() },
  play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Go to page 12'); await calledWith(args.onGoToPage, 11) },
}
export const PagePastTheEndIsWholeChapter: Story = {
  args: { pageCount: 8 },
  play: async ({ canvas }) => { await seeText(canvas, 'Rin'); await noText(canvas, 'Page 12') },
}
export const ActionFails: Story = {
  args: { note: byId(1), actions: { ...actions, remove: fn(async () => { throw new Error('That note is already gone.') }) } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(await openDialog(canvas, userEvent, 'Delete', 'Delete this note?', canvasElement), userEvent, 'Delete note')
    await seeText(canvas, 'That note is already gone.')
  },
}
export const Offline: Story = { args: { readOnly: true }, play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Reply') } }
