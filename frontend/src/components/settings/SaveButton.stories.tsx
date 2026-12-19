import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { clickBtn, isDisabled, isEnabled, noRole, noText, seeText } from '../../../.storybook/storyHelpers'
import { SaveButton } from './SaveButton'

const meta = { component: SaveButton, tags: ['ai-generated'], args: { onClick: fn() } } satisfies Meta<typeof SaveButton>
export default meta
type Story = StoryObj<typeof meta>

export const Clean: Story = {
  args: { dirty: false },
  play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Save'); await noText(canvas, 'Unsaved changes') },
}
export const Dirty: Story = {
  args: { dirty: true },
  play: async ({ args, canvas, userEvent }) => {
    await seeText(canvas, 'Unsaved changes')
    await clickBtn(canvas, userEvent, 'Save')
    await expect(args.onClick).toHaveBeenCalledOnce()
  },
}
export const Saving: Story = { args: { dirty: true, loading: true } }
export const DirtyButBlocked: Story = {
  args: { dirty: true, disabled: true },
  play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Save') },
}
export const UnknownDirtyState: Story = {
  args: {},
  play: async ({ canvas }) => { await isEnabled(canvas, 'button', 'Save') },
}
export const DirtyWithDiscard: Story = {
  args: { dirty: true, onDiscard: fn() },
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Discard')
    await expect(args.onDiscard).toHaveBeenCalledOnce()
    await expect(args.onClick).not.toHaveBeenCalled()
  },
}
export const CleanHidesDiscard: Story = {
  args: { dirty: false, onDiscard: fn() },
  play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Save'); await noRole(canvas, 'button', 'Discard') },
}
