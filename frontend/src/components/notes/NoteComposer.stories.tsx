import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import {
  calledWith, clickBtn, clickRole, clickText, isDisabled, isEnabled, noRole, noText,
  seeRole, seeText, textPlay, withBox, type TextMatch,
} from '../../../.storybook/storyHelpers'
import NoteComposer from './NoteComposer'

const meta = {
  component: NoteComposer, tags: ['ai-generated'], args: { onSubmit: fn(), singleUser: false },
  decorators: [withBox({ maxWidth: 420, padding: 16 })],
} satisfies Meta<typeof NoteComposer>
export default meta
type Story = StoryObj<typeof meta>

const sharedClick = (args: Story['args'], ...texts: TextMatch[]): Story => ({
  args,
  play: async ({ canvas, userEvent }) => { await clickText(canvas, userEvent, 'Shared'); await seeText(canvas, ...texts) },
})

export const NewNote: Story = {
  args: { pinPage: 5 },
  play: async ({ args, canvas, userEvent }) => {
    await isDisabled(canvas, 'button', 'Add note')
    await userEvent.type(await canvas.findByRole('textbox', { name: 'Write a note' }), '  A thought  ')
    await expect(await canvas.findByRole('checkbox', { name: 'Pin to page 6' })).toBeChecked()
    await seeText(canvas, 'Only you')
    await isEnabled(canvas, 'button', 'Add note')
    await clickBtn(canvas, userEvent, 'Add note')
    await calledWith(args.onSubmit, { body: 'A thought', pageIndex: 5, visibility: 'private' })
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Write a note' })).toHaveValue(''))
  },
}
export const SharedWithoutDisplayName = sharedClick({ hasDisplayName: false }, 'Everyone who can see this series', /Others will see you as "Another reader"/)
export const SharedUnderLoginName = sharedClick({ hasDisplayName: false, loginName: 'ana' }, 'Others will see your login name, ana.')
export const SharedOnIncognitoSeries: Story = {
  args: { incognito: true },
  play: async ({ canvas, userEvent }) => {
    await noText(canvas, /This series is incognito/)
    await clickText(canvas, userEvent, 'Shared')
    await seeText(canvas, /This series is incognito/)
  },
}
export const SingleUser: Story = {
  args: { singleUser: true },
  play: async ({ canvas }) => { await seeRole(canvas, 'textbox', 'Write a note'); await noText(canvas, 'Only you') },
}
export const Reply: Story = {
  args: { variant: 'reply' },
  play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Reply'); await noRole(canvas, 'checkbox') },
}
export const Editing: Story = {
  args: { initial: { body: 'Old text', pageIndex: 11, visibility: 'shared' }, submitLabel: 'Save', onCancel: fn() },
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByRole('textbox', { name: 'Write a note' })).toHaveValue('Old text')
    await clickRole(canvas, userEvent, 'checkbox', 'Pin to page 12')
    await clickBtn(canvas, userEvent, 'Save')
    await calledWith(args.onSubmit, { body: 'Old text', pageIndex: null, visibility: 'shared' })
  },
}
export const NearTheLimit: Story = {
  args: { initial: { body: 'x'.repeat(3990), pageIndex: null, visibility: 'private' } },
  play: async ({ canvas }) => {
    await seeText(canvas, '3990 / 4000')
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Write a note' })).toHaveAttribute('maxlength', '4000'))
  },
}
export const Offline: Story = {
  args: { disabled: true },
  play: async ({ canvas }) => { await isDisabled(canvas, 'textbox', 'Write a note'); await isDisabled(canvas, 'button', 'Add note') },
}
export const WithError: Story = { args: { error: 'That note is too long.' }, play: textPlay('That note is too long.') }
