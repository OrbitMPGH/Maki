import { http, HttpResponse } from 'msw'
import { api, getFail, getHang, spyJson } from '@sb/mocks/api'
import { awaitingImportItem, guardedItem, importPlan } from '@sb/mocks/operations/queue'
import { bodyOf, called, calledWith, clickBtn, clickRole, clickText, expect, fn, isDisabled, noText, seeRole, seeText, wf, within, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { ImportReviewModal } from './ImportReviewModal'

const settled = fn()
const meta = {
  component: ImportReviewModal, tags: ['ai-generated'], args: { queueItemId: awaitingImportItem.id, onClose: fn() },
  parameters: { msw: [spyJson('post', '/queue/:id/import', (b) => settled(b), { imported: 2, linked: 14, skipped: 1, deleted: 6 })] }, beforeEach: () => { settled.mockClear() },
} satisfies Meta<typeof ImportReviewModal>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const reviewStory = (run: (d: Scope, el: HTMLElement, ctx: PlayCtx) => Promise<void>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra, play: async (ctx) => { const el = await bodyOf(ctx.canvasElement).findByRole('dialog', { name: 'Review import' }); await run(within(el), el, ctx) },
})
const errorStory = (handler: ReturnType<typeof getFail>, text: string, btn: string): Story => ({
  parameters: { msw: [handler] },
  play: async ({ canvasElement }) => {
    const b = bodyOf(canvasElement)
    await wf(async () => seeText(b, text))
    await wf(() => expect(b.getByRole('button', { name: btn })).toBeVisible())
  },
})
export const Default = reviewStory(async (d, el, { args, userEvent }) => {
  await d.findByRole('checkbox', { name: 'Import Clockwork Tea House v01.cbz' })
  await wf(() => { expect(el).toHaveTextContent('12 replaced'); expect(el).toHaveTextContent('2 new'); expect(d.getByText(/6 files go to the trash/)).toBeVisible() })
  await clickBtn(d, userEvent, 'Import 3 files')
  await calledWith(settled, expect.objectContaining({ mode: 'Replace' }))
  await called(args.onClose)
})
export const OnlyAddWhatIsMissing = reviewStory(async (d, el, { userEvent }) => {
  await clickText(d, userEvent, 'Only add what is missing')
  await wf(() => { expect(d.getByText('nothing new')).toBeVisible(); expect(el).toHaveTextContent('4 kept') })
  await noText(d, /go to the trash/)
  await clickBtn(d, userEvent, 'Import 2 files')
  await calledWith(settled, expect.objectContaining({ mode: 'SkipExisting' }))
})
export const LeaveAFileOut = reviewStory(async (d, el, { userEvent }) => {
  await clickRole(d, userEvent, 'checkbox', 'Import Clockwork Tea House v02.cbz')
  await wf(() => { expect(el).toHaveTextContent('4 replaced'); expect(d.getByText(/1 file goes to the trash/)).toBeVisible() })
  await clickBtn(d, userEvent, 'Import 2 files')
  await calledWith(settled, expect.objectContaining({ skipFiles: ['Clockwork Tea House v02.cbz'] }))
})
export const NothingTicked = reviewStory(async (d, _el, { userEvent }) => { await clickBtn(d, userEvent, 'None'); await isDisabled(d, 'button', 'Nothing to import') })
export const IgnoreDownload = reviewStory(async (d, _el, { args, userEvent }) => {
  await clickBtn(d, userEvent, 'Ignore this download')
  await calledWith(settled, expect.objectContaining({ mode: 'Reject' }))
  await called(args.onClose)
})
export const UpgradeWithSkips = reviewStory(async (d, _el, { userEvent }) => {
  await wf(async () => seeText(d, 'Held back before importing'))
  const atCutoff = await d.findByRole('checkbox', { name: 'Import Clockwork Tea House v02.cbz' })
  await wf(() => { expect(atCutoff).not.toBeChecked(); expect(d.getByText('At cutoff')).toBeVisible(); expect(d.getByText(/1 file goes to the trash/)).toBeVisible() })
  await userEvent.click(atCutoff)
  await wf(() => expect(d.getByText(/6 files go to the trash/)).toBeVisible())
}, { args: { queueItemId: guardedItem.id } })
export const UnreadableDownload = errorStory(
  http.get(api('/queue/:id/import-plan'), ({ params }) => HttpResponse.json(importPlan(Number(params.id), { error: 'The download folder is empty or no longer reachable.', files: [] }))),
  "Can't read this download",
  'Discard download',
)
export const LoadFailed = errorStory(getFail('/queue/:id/import-plan', 500, 'The plan could not be built'), "Can't load this import", 'Retry')
export const Loading: Story = {
  parameters: { msw: [getHang('/queue/:id/import-plan')] },
  play: async ({ canvasElement }) => { await wf(async () => seeRole(bodyOf(canvasElement), 'dialog', 'Review import')) },
}
