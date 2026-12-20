import { http, HttpResponse } from 'msw'
import { api, failApi, getFail, getHang, getJson, postJson } from '@sb/mocks/api'
import { librarySeriesList } from '@sb/mocks/entry/fixtures'
import { ownRequests, requestsFor } from '@sb/mocks/operations/requests'
import { mswStory, bodyOf, clickBtn, clickRole, dialogOf, expect, noText, openDialog, qCount, roleAttr, route, seeAll, seeRole, seeText, textPlay, wf, type ClickUser, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import RequestsPage from './RequestsPage'

const meta = { component: RequestsPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...route('/requests', ['/requests']) } } satisfies Meta<typeof RequestsPage>
export default meta
type Story = StoryObj<typeof meta>
const readerRequests = http.get(api('/requests'), ({ request }) => HttpResponse.json(requestsFor(new URL(request.url).searchParams.get('status'), ownRequests)))
const noRequests = getJson('/requests', [])
const seeToast = (el: HTMLElement, text: string) => wf(async () => seeText(bodyOf(el), text))
async function openApprove(canvas: Scope, el: HTMLElement, user: ClickUser, index = 0) {
  await user.click((await canvas.findAllByRole('button', { name: /^Approve / }))[index])
  return dialogOf('Approve request', el)
}
const emptyTab = (tab: string | null, msg: string): Story => ({
  parameters: { msw: [noRequests] }, play: async ({ canvas, userEvent }) => { if (tab) await clickRole(canvas, userEvent, 'tab', tab); await seeText(canvas, msg) },
})
export const PendingQueue: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'Starlit Ferry')
    await wf(() => expect(canvas.getAllByRole('button', { name: /^Approve / }).length).toBeGreaterThan(1))
    await seeText(canvas, 'Adjusted by Maki, asked for all chapters', 'Ch. 151–203')
  },
}
export const ResolvedTab: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'tab', 'Resolved')
    await seeText(canvas, 'Approved by Maki, queued 11 chapters', 'Rejected by Maki. Not available from any enabled source')
    await expect(canvas.queryByRole('button', { name: /^Approve / })).not.toBeInTheDocument()
  },
}
export const AllTab: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'tab', 'All')
    await seeText(canvas, 'Tidewater Almanac')
    await seeAll(canvas, 'Approval in progress')
  },
}
export const ApproveNewSeries: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openApprove(canvas, canvasElement, userEvent, 0)
    await clickRole(dialog, userEvent, 'combobox', 'Root folder')
    await clickRole(bodyOf(canvasElement), userEvent, 'option', '/library/manhwa')
    await clickBtn(dialog, userEvent, 'Approve and queue')
    await seeToast(canvasElement, 'Approved, queued 24 chapters')
  },
}
export const ApproveChapterRequest: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openApprove(canvas, canvasElement, userEvent, 1)
    await expect(dialog.queryByRole('combobox', { name: 'Root folder' })).not.toBeInTheDocument()
    await wf(() => expect(dialog.getByText(/Ashen Crown Regression: Ch. 151–203/)).toBeVisible())
  },
}
export const ApproveFails: Story = {
  parameters: { msw: [failApi('post', '/requests/:id/approve', 409, 'This request was already handled by someone else')] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(await openApprove(canvas, canvasElement, userEvent, 1), userEvent, 'Approve and queue')
    await seeText(canvas, 'This request was already handled by someone else')
  },
}
export const ApproveArchivedSeries: Story = {
  parameters: {
    msw: [
      postJson('/requests/:id/approve', { code: 'error.series.archivedExists', error: 'This series is archived. Restore it instead.', seriesId: 1 }, 409),
      getJson('/series', librarySeriesList.map((s) => (s.id === 1 ? { ...s, archivedAt: '2026-10-07T09:00:00Z', archivedByUserId: 1 } : s))),
      postJson('/series/:id/restore', { queued: 0, queueError: null }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openApprove(canvas, canvasElement, userEvent, 1)
    await clickBtn(dialog, userEvent, 'Approve and queue')
    await seeText(dialog, 'This series is archived. Restore it instead.')
    await clickBtn(dialog, userEvent, 'Restore')
    await seeToast(canvasElement, 'Restored to the library')
    await wf(() => expect(dialog.queryByText('This series is archived. Restore it instead.')).not.toBeInTheDocument())
  },
}
export const RejectWithNote: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Reject / }))[0])
    const dialog = await dialogOf('Reject request', canvasElement)
    await userEvent.type(await dialog.findByLabelText('Reason (optional)'), 'Not something we host')
    await clickBtn(dialog, userEvent, 'Reject')
    await seeToast(canvasElement, 'Request rejected')
  },
}
export const EditChapterRange: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openDialog(canvas, userEvent, 'Edit request for Ashen Crown Regression', 'Edit request', canvasElement)
    await userEvent.clear(await dialog.findByLabelText('To'))
    await userEvent.type(await dialog.findByLabelText('To'), '180')
    await clickBtn(dialog, userEvent, 'Save range')
    await seeToast(canvasElement, 'Now ch. 151–180')
  },
}
export const DeleteConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^(Delete|Cancel) request for / }))[0])
    const dialog = await dialogOf('Delete this request?', canvasElement)
    await wf(() => expect(dialog.getByText("The request for Starlit Ferry is removed. This can't be undone.")).toBeVisible())
  },
}
export const NoPendingRequests = mswStory([noRequests], textPlay('No pending requests'))
export const NothingResolved = emptyTab('Resolved', 'No resolved requests')
export const NoRequestsAtAll = emptyTab('All', 'No requests yet')
export const Loading: Story = {
  parameters: { msw: [getHang('/requests')] },
  play: async ({ canvasElement }) => {
    await qCount(canvasElement, '.requests-row', 3)
    await qCount(canvasElement, '.requests-row .mantine-Skeleton-root', 9)
  },
}
export const ApproveWithoutRootFolders: Story = {
  parameters: { msw: [getJson('/rootfolder', [])] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const dialog = await openApprove(canvas, canvasElement, userEvent, 0)
    await roleAttr(dialog, 'combobox', 'Root folder', 'placeholder', 'No root folders yet')
    await seeText(dialog, 'Add a root folder first, in Settings under Library.')
    await expect(dialog.getByRole('button', { name: 'Approve and queue' })).toBeDisabled()
  },
}
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/requests', 500, 'The requests could not be loaded')] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load requests"); await seeRole(canvas, 'button', 'Retry') },
}
export const ReaderOwnRequests: Story = {
  parameters: { auth: 'reader', msw: [readerRequests] },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Starlit Ferry')
    await expect(canvas.queryByRole('button', { name: /^Approve / })).not.toBeInTheDocument()
    await expect(canvas.queryByRole('button', { name: /Edit request for/ })).not.toBeInTheDocument()
    await wf(() => expect(canvas.getAllByRole('button', { name: /^(Delete|Cancel) request for / }).length).toBeGreaterThan(0))
  },
}
export const ReaderResolvedRequests: Story = {
  parameters: { auth: 'reader', msw: [readerRequests] },
  play: async ({ canvas, userEvent }) => {
    await clickRole(canvas, userEvent, 'tab', 'Resolved')
    await seeText(canvas, 'Approved by Maki, queued 11 chapters')
    await wf(() => expect(canvas.queryByRole('button', { name: /^(Delete|Cancel) request for / })).not.toBeInTheDocument())
  },
}
export const ReaderNoRequests: Story = {
  parameters: { auth: 'reader', msw: [noRequests] },
  play: async ({ canvas }) => { await seeText(canvas, 'No pending requests'); await noText(canvas, 'Approving adds the series and queues the chapters.') },
}
