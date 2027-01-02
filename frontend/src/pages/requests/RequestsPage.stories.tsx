import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../../.storybook/mocks/api'
import { followedRequests } from '../../../.storybook/mocks/operations/requests'
import RequestsPage from './RequestsPage'

const meta = {
  component: RequestsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { path: '/requests', initialEntries: ['/requests'] } },
} satisfies Meta<typeof RequestsPage>

export default meta
type Story = StoryObj<typeof meta>

const askedAgain = fn()
const noRequests = http.get(api('/requests'), () => HttpResponse.json([]))

/** The admin's side has its own stories (RequestsAdmin.stories.tsx). */
export const PendingQueue: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Starlit Ferry')).toBeVisible()
    await expect(await canvas.findByText('Adjusted by Maki, asked for all chapters')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Not this one/ }).length).toBeGreaterThan(1))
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

/** The address a notification about an answer opens. */
export const ReaderFromANotification: Story = {
  parameters: {
    auth: 'reader',
    msw: [followed],
    router: { path: '/requests', initialEntries: ['/requests?request=23'] },
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Paper Crane Cartel')).toBeVisible()
    await waitFor(() => expect(document.activeElement).toHaveAttribute('data-request', '23'))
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

/** An admin changed the range: Undo asks for the one this person had asked for. */
export const ReaderUndoesTakingBack: Story = {
  parameters: {
    auth: 'reader',
    msw: [
      http.get(api('/requests'), () =>
        HttpResponse.json([
          {
            ...followedRequests[0],
            others: 0,
            chapterStart: 1,
            chapterEnd: 10,
            editedAt: followedRequests[0].created,
            originalChapterStart: 5,
            originalChapterEnd: null,
          },
        ]),
      ),
      http.delete(api('/requests/:id'), () => new HttpResponse(null, { status: 204 })),
      http.post(api('/requests'), async ({ request }) => {
        askedAgain(await request.json())
        return HttpResponse.json(followedRequests[0])
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    askedAgain.mockClear()
    await userEvent.click(await canvas.findByRole('button', { name: 'Take back the request for Starlit Ferry' }))
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('button', { name: /Undo/ }))
    await waitFor(() => expect(askedAgain).toHaveBeenCalledWith(expect.objectContaining({ chapterStart: 5, chapterEnd: null })))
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

export const ReaderAsksAgainAfterCancelling: Story = {
  parameters: { auth: 'reader', msw: [followed] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const open = async () => {
      await userEvent.click(await canvas.findByRole('button', { name: 'Ask for Paper Crane Cartel again' }))
      return within(await body.findByRole('dialog', { name: 'Ask for Paper Crane Cartel again' }))
    }
    const first = await open()
    const before = (first.getByRole('textbox', { name: 'From' }) as HTMLInputElement).value
    await userEvent.type(first.getByRole('textbox', { name: 'From' }), '7')
    await userEvent.type(first.getByRole('textbox', { name: 'Note (optional)' }), 'Never mind')
    await userEvent.click(first.getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
    const again = await open()
    await expect(again.getByRole('textbox', { name: 'From' })).toHaveValue(before)
    await expect(again.getByRole('textbox', { name: 'Note (optional)' })).toHaveValue('')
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
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText("Couldn't load requests", undefined, { timeout: 8000 })).toBeVisible()
    await expect(canvasElement.querySelector('.request-picks')).toBeNull()
  },
}
