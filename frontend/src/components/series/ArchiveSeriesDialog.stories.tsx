import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, within } from 'storybook/test'
import { getHang, getJson } from '../../../.storybook/mocks/api'
import { archivePreview } from '../../../.storybook/mocks/series'
import { bodyOf, calledTimes, calledWith, clickBtn, clickRole, dialogOf, isDisabled, noText, seeRole, seeText, type Scope } from '../../../.storybook/storyHelpers'
import { ArchiveSeriesDialog } from './ArchiveSeriesDialog'

const retention = getJson('/recyclebin/retention', { days: 14 })
const meta = {
  component: ArchiveSeriesDialog, tags: ['ai-generated'], parameters: { msw: [retention, archivePreview()] },
  args: { opened: true, onClose: fn(), onConfirm: fn(), onRemoveFilesChange: fn(), removeFiles: false, title: 'Lanterns Over Kasumi', seriesId: 1 },
} satisfies Meta<typeof ArchiveSeriesDialog>
export default meta

type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const inDialog = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, extra?: Partial<Story>): Story => ({
  ...extra, play: async (ctx) => run(await dialogOf(undefined, ctx.canvasElement), ctx),
})
const seesPlainRemove: Story['play'] = async ({ canvasElement }) => { await seeRole(bodyOf(canvasElement), 'checkbox', 'Also remove the files') }
const seesRetention: Story['play'] = async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), /recycle bin for 14 days/) }

export const FilesKept = inDialog(async (d, { args, userEvent }) => {
  await expect(await d.findByRole('checkbox', { name: /also remove the files to free/i })).not.toBeChecked()
  await noText(d, /recycle bin/)
  await clickBtn(d, userEvent, 'Archive')
  await calledTimes(args.onConfirm, 1)
})
export const RateBeforeLeaving = inDialog(async (d, { args, userEvent }) => {
  await seeText(d, 'Want to rate it before it goes? You had it at 6 so far.')
  await clickBtn(within(await d.findByRole('group', { name: 'Your rating for Lanterns Over Kasumi' })), userEvent, 'Excellent 9')
  await calledWith(args.leavingRating!.onChange, 9)
}, { args: { leavingRating: { value: null, soFar: 6, onChange: fn() } } })
export const FilesRemoved: Story = { args: { removeFiles: true }, play: seesRetention }
export const TogglesFiles = inDialog(async (d, { userEvent }) => {
  await clickRole(d, userEvent, 'checkbox', /also remove the files/i)
  await seeText(d, /recycle bin/)
}, {
  render: function Render(args) {
    const [removeFiles, setRemoveFiles] = useState(false)
    return <ArchiveSeriesDialog {...args} removeFiles={removeFiles} onRemoveFilesChange={setRemoveFiles} />
  },
})
export const OtherReadersWarning: Story = {
  parameters: { msw: [retention, archivePreview({ otherActiveReaders: 2 })] },
  play: async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), /2 other readers are partway through this series/) },
}
export const NoFilesToFree: Story = { parameters: { msw: [retention, archivePreview({ freeableBytes: 0 })] }, play: seesPlainRemove }
export const SizeLoading: Story = { parameters: { msw: [retention, getHang('/series/:id/archive-preview')] }, play: seesPlainRemove }
export const Bulk: Story = { args: { seriesId: null, title: '3 series' }, parameters: { msw: [retention] }, play: seesPlainRemove }
export const WithoutDeletePermission = inDialog(async (d) => { await isDisabled(d, 'checkbox', /also remove the files/i) }, { args: { canRemoveFiles: false, removeFiles: true } })
export const PermanentFallback: Story = { args: { removeFiles: true, onConfirmPermanent: fn() }, play: seesRetention }
export const Archiving: Story = { args: { loading: true } }
