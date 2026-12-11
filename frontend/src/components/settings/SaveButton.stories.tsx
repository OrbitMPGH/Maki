import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { SaveButton } from './SaveButton'

const meta = {
  component: SaveButton,
  tags: ['ai-generated'],
  args: { onClick: fn() },
} satisfies Meta<typeof SaveButton>

export default meta
type Story = StoryObj<typeof meta>

export const Clean: Story = {
  args: { dirty: false },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeDisabled())
    await expect(canvas.queryByText('Unsaved changes')).toBeNull()
  },
}

export const Dirty: Story = {
  args: { dirty: true },
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByText('Unsaved changes')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Save' }))
    await expect(args.onClick).toHaveBeenCalledOnce()
  },
}

export const Saving: Story = {
  args: { dirty: true, loading: true },
}

export const DirtyButBlocked: Story = {
  args: { dirty: true, disabled: true },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeDisabled())
  },
}

export const UnknownDirtyState: Story = {
  args: {},
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeEnabled())
  },
}

export const DirtyWithDiscard: Story = {
  args: { dirty: true, onDiscard: fn() },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Discard' }))
    await expect(args.onDiscard).toHaveBeenCalledOnce()
    await expect(args.onClick).not.toHaveBeenCalled()
  },
}

export const CleanHidesDiscard: Story = {
  args: { dirty: false, onDiscard: fn() },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Save' })).toBeDisabled())
    await expect(canvas.queryByRole('button', { name: 'Discard' })).toBeNull()
  },
}
