import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { librarySeriesList } from '../../../.storybook/mocks/entry/fixtures'
import { followedRequests } from '../../../.storybook/mocks/operations/requests'
import RequestsPage from './RequestsPage'

const meta = {
  component: RequestsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { path: '/requests', initialEntries: ['/requests'] } },
} satisfies Meta<typeof RequestsPage>

export default meta
type Story = StoryObj<typeof meta>

const noRequests = http.get(api('/requests'), () => HttpResponse.json([]))

export const PendingQueue: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Starlit Ferry')).toBeVisible()
    await waitFor(() => expect((canvas.getAllByRole('button', { name: /^Approve / })).length).toBeGreaterThan(1))
    await expect(await canvas.findByText('Adjusted by Maki, asked for all chapters')).toBeVisible()
    await expect(await canvas.findByText('Ch. 151–203')).toBeVisible()
  },
}

export const ResolvedTab: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: 'Resolved' }))
    await expect(await canvas.findByText('Approved by Maki, queued 11 chapters')).toBeVisible()
    await expect(await canvas.findByText('Rejected by Maki. Not available from any enabled source')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Approve / })).not.toBeInTheDocument()
  },
}

export const AllTab: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: 'All' }))
    await expect(await canvas.findByText('Tidewater Almanac')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByText('Approval in progress').length).toBeGreaterThan(0))
  },
}

export const ApproveNewSeries: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Approve / }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Approve request' })
    // The folder list can land after the dialog opens, so pick one explicitly.
    await userEvent.click(await within(dialog).findByRole('combobox', { name: 'Root folder' }))
    await userEvent.click(await body.findByRole('option', { name: '/library/manhwa' }))
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Approve and queue' }))
    await waitFor(async () => expect(await body.findByText('Approved, queued 24 chapters')).toBeVisible())
  },
}

export const ApproveChapterRequest: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Approve / }))[1])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Approve request' })
    await expect(within(dialog).queryByRole('combobox', { name: 'Root folder' })).not.toBeInTheDocument()
    await waitFor(() => expect(within(dialog).getByText(/Ashen Crown Regression: Ch. 151–203/)).toBeVisible())
  },
}

export const ApproveFails: Story = {
  parameters: {
    msw: [http.post(api('/requests/:id/approve'), () => failWith(409, 'This request was already handled by someone else'))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Approve / }))[1])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Approve request' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Approve and queue' }))
    await expect(await canvas.findByText('This request was already handled by someone else')).toBeVisible()
  },
}

export const ApproveArchivedSeries: Story = {
  parameters: {
    msw: [
      http.post(api('/requests/:id/approve'), () =>
        HttpResponse.json(
          { code: 'error.series.archivedExists', error: 'This series is archived. Restore it instead.', seriesId: 1 },
          { status: 409 },
        ),
      ),
      http.get(api('/series'), () =>
        HttpResponse.json(
          librarySeriesList.map((s) => (s.id === 1 ? { ...s, archivedAt: '2026-10-07T09:00:00Z', archivedByUserId: 1 } : s)),
        ),
      ),
      http.post(api('/series/:id/restore'), () => HttpResponse.json({ queued: 0, queueError: null })),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Approve / }))[1])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Approve request' })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Approve and queue' }))
    await expect(await within(dialog).findByText('This series is archived. Restore it instead.')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Restore' }))
    await waitFor(async () => expect(await body.findByText('Restored to the library')).toBeVisible())
    await waitFor(() => expect(within(dialog).queryByText('This series is archived. Restore it instead.')).not.toBeInTheDocument())
  },
}

export const RejectWithNote: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Reject / }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Reject request' })
    await userEvent.type(await within(dialog).findByLabelText('Reason (optional)'), 'Not something we host')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Reject' }))
    await waitFor(async () => expect(await body.findByText('Request rejected')).toBeVisible())
  },
}

export const EditChapterRange: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions for Ashen Crown Regression' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Change the chapter range' }))
    const dialog = await body.findByRole('dialog', { name: 'Edit request' })
    await userEvent.clear(await within(dialog).findByLabelText('To'))
    await userEvent.type(await within(dialog).findByLabelText('To'), '180')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save range' }))
    await waitFor(async () => expect(await body.findByText('Now ch. 151–180')).toBeVisible())
  },
}

export const DeleteConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^More actions for / }))[0])
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Delete request' }))
    const dialog = await body.findByRole('dialog', { name: 'Delete this request?' })
    await waitFor(() => expect(within(dialog).getByText("The request for Starlit Ferry is removed. This can't be undone.")).toBeVisible())
  },
}

export const NoPendingRequests: Story = {
  parameters: { msw: [noRequests] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No pending requests')).toBeVisible()
  },
}

export const NothingResolved: Story = {
  parameters: { msw: [noRequests] },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: 'Resolved' }))
    await expect(await canvas.findByText('No resolved requests')).toBeVisible()
  },
}

export const NoRequestsAtAll: Story = {
  parameters: { msw: [noRequests] },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: 'All' }))
    await expect(await canvas.findByText('No requests yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/requests'), () => neverResolve())] },
  play: async ({ canvasElement }) => {
    // Each placeholder row holds a cover block and two text lines, like a loaded request.
    await waitFor(() => expect(canvasElement.querySelectorAll('.requests-row')).toHaveLength(3))
    await waitFor(() => expect(canvasElement.querySelectorAll('.requests-row .mantine-Skeleton-root')).toHaveLength(9))
  },
}

/** Without a root folder the picker says so and approving stays off. */
export const ApproveWithoutRootFolders: Story = {
  parameters: { msw: [http.get(api('/rootfolder'), () => HttpResponse.json([]))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /^Approve / }))[0])
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Approve request' })
    await waitFor(() =>
      expect(within(dialog).getByRole('combobox', { name: 'Root folder' })).toHaveAttribute('placeholder', 'No root folders yet'),
    )
    await expect(await within(dialog).findByText('Add a root folder first, in Settings under Library.')).toBeVisible()
    await expect(within(dialog).getByRole('button', { name: 'Approve and queue' })).toBeDisabled()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/requests'), () => failWith(500, 'The requests could not be loaded'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load requests")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

const followed = http.get(api('/requests'), () => HttpResponse.json(followedRequests))
const rowOf = (canvasElement: HTMLElement, title: string) =>
  within([...canvasElement.querySelectorAll<HTMLElement>('.request-mine')].find((row) => row.textContent?.includes(title))!)

export const ReaderOwnRequests: Story = {
  parameters: { auth: 'reader', msw: [followed] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Starlit Ferry')).toBeVisible()
    await expect(canvas.queryByRole('tab')).not.toBeInTheDocument()
    await expect(canvas.queryByRole('button', { name: /^Approve / })).not.toBeInTheDocument()

    const waiting = rowOf(canvasElement, 'Starlit Ferry')
    await expect(waiting.getByText('You and 1 other')).toBeVisible()
    await expect(waiting.getByRole('button', { name: 'Take back the request for Starlit Ferry' })).toBeVisible()

    const coming = rowOf(canvasElement, 'Neon Shrine Maiden')
    await expect(coming.getByRole('link', { name: 'Read Ch. 1, Neon Shrine Maiden' })).toHaveAttribute('href', '/read/1101')
    await expect(coming.getAllByText(/58 of 220/).length).toBeGreaterThan(0)

    const hidden = rowOf(canvasElement, 'Tidewater Almanac')
    await expect(hidden.getByText(/in a folder you can't open/)).toBeVisible()
    await expect(hidden.queryByRole('link')).toBeNull()
    await expect(hidden.queryByRole('button')).toBeNull()
  },
}

export const ReaderTakesBack: Story = {
  parameters: { auth: 'reader', msw: [followed, http.delete(api('/requests/:id'), () => new HttpResponse(null, { status: 204 }))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Take back the request for Starlit Ferry' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Request taken back')).toBeVisible()
    await expect(await body.findByRole('button', { name: /Undo/ })).toBeVisible()
  },
}

export const ReaderAsksAgain: Story = {
  parameters: { auth: 'reader', msw: [followed] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Only the raws exist so far.')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Ask for Paper Crane Cartel again' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Ask for Paper Crane Cartel again' })
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Ask again' })).toBeVisible())
  },
}

export const ReaderNoRequests: Story = {
  parameters: { auth: 'reader', msw: [noRequests] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('textbox', { name: 'What would you like to read?' })).toBeVisible()
    await expect(await canvas.findByText(/What you ask for shows up here/)).toBeVisible()
    // The approval note is for admins only.
    await expect(canvas.queryByText('Approving adds the series and queues the chapters.')).toBeNull()
  },
}

export const ReaderListFails: Story = {
  parameters: { auth: 'reader', msw: [http.get(api('/requests'), () => failWith(500, 'The database is locked'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load requests", undefined, { timeout: 8000 })).toBeVisible()
  },
}
