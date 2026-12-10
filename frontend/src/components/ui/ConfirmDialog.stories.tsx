import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Modal, TextInput } from '@mantine/core'
import { expect, fn, waitFor, within } from 'storybook/test'
import { IconEye } from '../../lib/icons'
import { ConfirmDialog } from './ConfirmDialog'

const meta = {
  component: ConfirmDialog,
  tags: ['ai-generated'],
  args: {
    opened: true,
    onClose: fn(),
    onConfirm: fn(),
    title: 'Delete Favourites?',
    children: "It comes off 14 series, which stay in your library. This can't be undone.",
    confirmLabel: 'Delete tag',
  },
} satisfies Meta<typeof ConfirmDialog>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    // Mantine renders the modal in a portal on document.body, outside the story canvas.
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Delete Favourites?' })
    await waitFor(() => expect(dialog).toBeVisible())
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
    await expect(args.onConfirm).not.toHaveBeenCalled()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Delete tag' }))
    await expect(args.onConfirm).toHaveBeenCalledOnce()
  },
}

export const Loading: Story = {
  args: { loading: true },
}

export const DescriptionOnly: Story = {
  args: {
    title: 'Rename every series',
    description: 'Renames the folders and files of all 124 series on disk to match the formats above. This can take a while.',
    children: undefined,
    confirmLabel: 'Rename all',
  },
}

export const WithDetails: Story = {
  args: {
    description: 'It comes off 14 series, which stay in your library.',
    children: (
      <ul style={{ margin: 0, paddingLeft: 18 }}>
        <li>The Salt Cartographer</li>
        <li>Crown of Ash and Rain</li>
        <li>Glass Harbor Nocturne</li>
      </ul>
    ),
    status: '14 series affected',
  },
}

/** A second look at something that removes nothing: the accent tile and button instead of red. */
export const DefaultTone: Story = {
  args: {
    tone: 'default',
    icon: IconEye,
    title: 'Mark chapters 1 to 24 watched?',
    children: "Watched chapters don't count toward your reading stats.",
    confirmLabel: 'Mark 24 chapters watched',
  },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Mark chapters 1 to 24 watched?' })
    await expect(dialog.querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default')
  },
}

/** Escape in another dialog opened over the confirm (the command palette, say) closes that one, not the confirm. */
function WithDialogAbove(args: ComponentProps<typeof ConfirmDialog>) {
  const [above, setAbove] = useState(true)
  return (
    <>
      <ConfirmDialog {...args} />
      <Modal opened={above} onClose={() => setAbove(false)} title="Search" zIndex={1100}>
        <TextInput aria-label="Search" data-autofocus />
      </Modal>
    </>
  )
}

export const EscapeInDialogAbove: Story = {
  render: (args) => <WithDialogAbove {...args} />,
  play: async ({ args, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const search = await body.findByRole('textbox', { name: 'Search' })
    search.focus()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('textbox', { name: 'Search' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
    await expect(body.getByRole('dialog', { name: 'Delete Favourites?' })).toBeVisible()
  },
}
