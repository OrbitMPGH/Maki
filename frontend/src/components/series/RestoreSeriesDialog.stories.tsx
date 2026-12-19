import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { archivePreview } from '../../../.storybook/mocks/series'
import { bodyOf, calledWith, clickBtn, clickRole, dialogOf, noRole, noText, seeRole, seeText, type Scope } from '../../../.storybook/storyHelpers'
import { RestoreSeriesDialog } from './RestoreSeriesDialog'

const meta = { component: RestoreSeriesDialog, tags: ['ai-generated'], args: { opened: true, onClose: fn(), onRestore: fn(), removedCount: 142 } } satisfies Meta<typeof RestoreSeriesDialog>
export default meta

type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const inDialog = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, extra?: Partial<Story>): Story => ({
  ...extra, play: async (ctx) => run(await dialogOf(undefined, ctx.canvasElement), ctx),
})
const single = (redownloadableChapters: number) => ({
  args: { seriesId: 1, removedCount: undefined }, parameters: { msw: [archivePreview({ redownloadableChapters })] },
})

export const Default = inDialog(async (d, { args, userEvent }) => {
  await seeText(d, 'Download the 142 removed chapters again?')
  await clickBtn(d, userEvent, 'Restore and download')
  await calledWith(args.onRestore, true)
})
export const RestoreOnly = inDialog(async (d, { args, userEvent }) => {
  await clickRole(d, userEvent, 'radio', /Restore only/)
  await clickBtn(d, userEvent, 'Restore only')
  await calledWith(args.onRestore, false)
})
export const OneChapter: Story = {
  args: { removedCount: 1 },
  play: async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), 'Download the 1 removed chapter again?') },
}
export const WithoutDownloadPermission = inDialog(async (d) => {
  await seeRole(d, 'button', 'Restore only')
  await noRole(d, 'radio')
  await noRole(d, 'button', 'Restore and download')
  await seeText(d, 'Restores the series without downloading anything.')
  await noText(d, /chapters? wanted/)
}, { args: { canDownload: false } })
export const SingleSeries = inDialog(async (d) => {
  await seeText(d, 'Download the 96 removed chapters again?')
  await seeRole(d, 'button', 'Restore and download')
}, single(96))
export const NothingToDownload = inDialog(async (d) => {
  await seeRole(d, 'button', 'Restore')
  await waitFor(() => expect(d.queryByRole('radio')).toBeNull())
}, single(0))
export const Restoring: Story = { args: { loading: true } }
