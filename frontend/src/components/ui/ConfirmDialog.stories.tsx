import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Modal, TextInput } from '@mantine/core'
import { expect, fn, waitFor, within } from 'storybook/test'
import { bodyOf, clickBtn } from '../../../.storybook/storyHelpers'
import { IconEye } from '../../lib/icons'
import { ConfirmDialog } from './ConfirmDialog'

const dlg = (el: HTMLElement, name: string) => bodyOf(el).findByRole('dialog', { name })

function WithDialogAbove(args: ComponentProps<typeof ConfirmDialog>) {
  const [above, setAbove] = useState(true)
  return <><ConfirmDialog {...args} /><Modal opened={above} onClose={() => setAbove(false)} title="Search" zIndex={1100}><TextInput aria-label="Search" data-autofocus /></Modal></>
}

const meta = {
  component: ConfirmDialog, tags: ['ai-generated'],
  args: {
    opened: true, onClose: fn(), onConfirm: fn(), title: 'Delete Favourites?', confirmLabel: 'Delete tag',
    children: "It comes off 14 series, which stay in your library. This can't be undone.",
  },
} satisfies Meta<typeof ConfirmDialog>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await dlg(canvasElement, 'Delete Favourites?')
    await waitFor(() => expect(dialog).toBeVisible())
    await clickBtn(within(dialog), userEvent, 'Cancel')
    await waitFor(() => expect(args.onClose).toHaveBeenCalled()); await expect(args.onConfirm).not.toHaveBeenCalled()
    await clickBtn(within(dialog), userEvent, 'Delete tag'); await expect(args.onConfirm).toHaveBeenCalledOnce()
  },
}
export const Loading: Story = { args: { loading: true } }
export const DescriptionOnly: Story = {
  args: { title: 'Rename every series', confirmLabel: 'Rename all', children: undefined, description: 'Renames the folders and files of all 124 series on disk to match the formats above. This can take a while.' },
}
export const WithDetails: Story = {
  args: {
    description: 'It comes off 14 series, which stay in your library.', status: '14 series affected',
    children: <ul style={{ margin: 0, paddingLeft: 18 }}>{['The Salt Cartographer', 'Crown of Ash and Rain', 'Glass Harbor Nocturne'].map((t) => <li key={t}>{t}</li>)}</ul>,
  },
}
export const DefaultTone: Story = {
  args: { tone: 'default', icon: IconEye, title: 'Mark chapters 1 to 24 watched?', children: "Watched chapters don't count toward your reading stats.", confirmLabel: 'Mark 24 chapters watched' },
  play: async ({ canvasElement }) => { await expect((await dlg(canvasElement, 'Mark chapters 1 to 24 watched?')).querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default') },
}
export const EscapeInDialogAbove: Story = {
  render: (args) => <WithDialogAbove {...args} />,
  play: async ({ args, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    ;(await body.findByRole('textbox', { name: 'Search' })).focus(); await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('textbox', { name: 'Search' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled(); await expect(body.getByRole('dialog', { name: 'Delete Favourites?' })).toBeVisible()
  },
}
