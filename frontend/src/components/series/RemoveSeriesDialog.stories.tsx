import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { getJson } from '../../../.storybook/mocks/api'
import { bodyOf, calledTimes, clickBtn, clickRole, dialogOf, seeText } from '../../../.storybook/storyHelpers'
import { RemoveSeriesDialog } from './RemoveSeriesDialog'

const meta = {
  component: RemoveSeriesDialog, tags: ['ai-generated'], parameters: { msw: [getJson('/recyclebin/retention', { days: 14 })] },
  args: { opened: true, onClose: fn(), onConfirm: fn(), onDeleteFilesChange: fn(), deleteFiles: false, title: 'Remove Lanterns Over Kasumi?', children: 'Its chapters go with it, and Maki stops monitoring it.' },
} satisfies Meta<typeof RemoveSeriesDialog>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const d = await dialogOf('Remove Lanterns Over Kasumi?', canvasElement)
    await seeText(d, /Removing a series from Maki can't be undone\.$/)
    await clickBtn(d, userEvent, 'Cancel'); await calledTimes(args.onClose, 1); await expect(args.onConfirm).not.toHaveBeenCalled()
    await clickBtn(d, userEvent, 'Remove series'); await calledTimes(args.onConfirm, 1)
  },
}
export const DeletingFiles: Story = { args: { deleteFiles: true }, play: async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), /recycle bin for 14 days/) } }
export const TogglesFiles: Story = {
  render: function Render(args) {
    const [deleteFiles, setDeleteFiles] = useState(false)
    return <RemoveSeriesDialog {...args} deleteFiles={deleteFiles} onDeleteFilesChange={setDeleteFiles} />
  },
  play: async ({ canvasElement, userEvent }) => {
    const d = await dialogOf(undefined, canvasElement)
    await clickRole(d, userEvent, 'checkbox', /also delete files/i); await seeText(d, /recycle bin/)
  },
}
export const BinUnavailable: Story = { args: { deleteFiles: true, onConfirmPermanent: fn() } }
export const Removing: Story = { args: { loading: true } }
