import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { librarySeriesList } from '../../../.storybook/mocks/entry/fixtures'
import { allRequests, pendingRequests } from '../../../.storybook/mocks/operations/requests'
import { forgetAll } from '../../lib/reflow'
import { RequestsAdmin } from './RequestsAdmin'

const meta = {
  component: RequestsAdmin,
  parameters: { layout: 'fullscreen', router: { path: '/requests', initialEntries: ['/requests'] } },
  beforeEach: forgetAll,
} satisfies Meta<typeof RequestsAdmin>

export default meta
type Story = StoryObj<typeof meta>
type Canvas = Parameters<NonNullable<Story['play']>>[0]['canvas']

const FERRY = 'Starlit Ferry'
const CROWN = 'Ashen Crown Regression'
const routed = http.get(api('/rootfolder/route'), () => HttpResponse.json({ rootFolderId: 2, ruleId: 1 }))
const requests = (list: unknown[]) => http.get(api('/requests'), () => HttpResponse.json(list))
const cardOf = async (canvas: Canvas, title: string) =>
  within((await canvas.findByRole('heading', { name: title })).closest<HTMLElement>('.requests-card')!)

/** A rule has filled in the folder, so one press is enough. */
export const OnePress: Story = {
  parameters: { msw: [routed] },
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, FERRY)
    await expect(await card.findByText(/, by your rule$/)).toBeVisible()
    await expect(card.getByText('All 220')).toBeVisible()
    const yes = card.getByRole('button', { name: `Add and download: ${FERRY}` })
    await waitFor(() => expect(yes).toBeEnabled())
    await userEvent.click(yes)
    await expect(await canvas.findByText('Added, 24 chapters are downloading')).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('heading', { name: FERRY })).toBeNull())
    // On the next card, not lost with the button that was pressed.
    await waitFor(() => expect(document.activeElement?.closest('.requests-card')).not.toBeNull())
  },
}

const phone = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}

/** On a phone what is filled in is one line, and a press opens it to change it. */
export const OneLineOnAPhone: Story = {
  ...phone,
  parameters: { ...phone.parameters, msw: [routed] },
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, FERRY)
    const line = await card.findByRole('button', { name: /^All 220 chapters/ })
    await expect(line).toHaveAttribute('aria-expanded', 'false')
    await expect(card.getByText('Your note')).not.toBeVisible()
    await userEvent.click(line)
    await waitFor(() => expect(card.getByText('Your note')).toBeVisible())
    await userEvent.click(card.getByText('Your note'))
    await userEvent.type(await card.findByRole('textbox', { name: 'Your note' }), 'Enjoy')
    await userEvent.click(card.getByRole('button', { name: /Your note/ }))
    await expect(await card.findByRole('button', { name: /^All 220 chapters.*Enjoy/ })).toBeVisible()
  },
}

/** A folder nobody has chosen yet stands open. */
export const FolderWaitsOnAPhone: Story = {
  ...phone,
  play: async ({ canvas }) => {
    const card = await cardOf(canvas, FERRY)
    await expect(await card.findByText('Choose a folder')).toBeVisible()
    await expect(card.queryByRole('button', { name: /^All 220 chapters/ })).toBeNull()
  },
}

export const FolderWaits: Story = {
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, FERRY)
    const yes = card.getByRole('button', { name: `Add and download: ${FERRY}` })
    await userEvent.click(await card.findByText('Choose a folder'))
    await expect(yes).not.toBeInTheDocument()
    await userEvent.click((await card.findAllByRole('radio'))[0])
    await waitFor(() => expect(card.getByRole('button', { name: `Add and download: ${FERRY}` })).toBeEnabled())
  },
}

/** Chapters of a series in the library: no folder, and the button counts what is missing. */
export const Chapters: Story = {
  play: async ({ canvas }) => {
    const card = await cardOf(canvas, CROWN)
    await expect(await card.findByRole('button', { name: `Download 18: ${CROWN}` })).toBeEnabled()
    await expect(card.queryByText('Folder')).toBeNull()
    await expect(card.queryByText('New chapters')).toBeNull()
  },
}

export const NoWithAReason: Story = {
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(card.getByRole('button', { name: `Not this one: ${CROWN}` }))
    await expect(await card.findByRole('button', { name: 'Say no' })).toBeDisabled()
    await userEvent.click(card.getByRole('button', { name: 'No room right now' }))
    await waitFor(() => expect(card.getByRole('textbox', { name: 'Reason' })).toHaveValue('There is no room for it right now.'))
    await userEvent.type(card.getByRole('textbox', { name: 'Reason' }), ' Sorry.')
    // Another reason and back keeps what was typed.
    await userEvent.click(card.getByRole('button', { name: 'No reason' }))
    await expect(card.queryByRole('textbox', { name: 'Reason' })).toBeNull()
    await userEvent.click(card.getByRole('button', { name: 'No room right now' }))
    await expect(card.getByRole('textbox', { name: 'Reason' })).toHaveValue('There is no room for it right now. Sorry.')
    await userEvent.click(card.getByRole('button', { name: 'Say no' }))
    await expect(await canvas.findByText('You said no')).toBeVisible()
  },
}

export const KeptForLaterAndBack: Story = {
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(card.getByRole('button', { name: `Not this one: ${CROWN}` }))
    await userEvent.click(await card.findByRole('button', { name: /^Keep it for later/ }))
    await expect(await canvas.findByText('Kept for later')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: `Undo: ${CROWN}` }))
    await expect(await canvas.findByRole('heading', { name: CROWN })).toBeVisible()
  },
}

export const AnotherAdminWasFirst: Story = {
  parameters: {
    msw: [
      http.post(api('/requests/:id/approve'), () =>
        HttpResponse.json({ code: 'error.requests.alreadyResolved', error: 'Already handled' }, { status: 409 }),
      ),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(await card.findByRole('button', { name: `Download 18: ${CROWN}` }))
    await expect(await canvas.findByText('Somebody else was first')).toBeVisible()
  },
}

export const RangeChangedMeanwhile: Story = {
  parameters: {
    msw: [
      http.post(api('/requests/:id/approve'), async ({ request }) => {
        const { seen } = (await request.json()) as { seen?: { chapterStart: number | null; chapterEnd: number | null } }
        return seen?.chapterStart === 151 && seen.chapterEnd === 203
          ? HttpResponse.json({ code: 'error.requests.changedMeanwhile', error: 'The chapters were changed' }, { status: 409 })
          : failWith(500, 'No range was sent')
      }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(await card.findByRole('button', { name: `Download 18: ${CROWN}` }))
    await expect(await card.findByText('The chapters were changed')).toBeVisible()
    await expect(card.getByRole('button', { name: `Download 18: ${CROWN}` })).toBeEnabled()
  },
}

export const ApproveFails: Story = {
  parameters: { msw: [http.post(api('/requests/:id/approve'), () => failWith(500, 'The disk is full'))] },
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(await card.findByRole('button', { name: `Download 18: ${CROWN}` }))
    await expect(await card.findByText('The disk is full')).toBeVisible()
    await expect(card.getByRole('button', { name: `Download 18: ${CROWN}` })).toBeEnabled()
  },
}

export const ArchivedSeries: Story = {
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
  play: async ({ canvas, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(await card.findByRole('button', { name: `Download 18: ${CROWN}` }))
    await expect(await card.findByText('This series is archived. Restore it instead.')).toBeVisible()
    await userEvent.click(card.getByRole('button', { name: 'Restore' }))
    await waitFor(() => expect(card.queryByText('This series is archived. Restore it instead.')).toBeNull())
  },
}

export const ChangeTheRange: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const card = await cardOf(canvas, CROWN)
    await userEvent.click(card.getByRole('button', { name: `More actions for ${CROWN}` }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Change the chapter range' }))
    const to = await card.findByLabelText('To')
    await userEvent.clear(to)
    await userEvent.type(to, '180')
    await userEvent.click(card.getByRole('button', { name: 'Save range' }))
    await expect(await card.findByRole('button', { name: `Download 18: ${CROWN}` })).toBeVisible()
  },
}

export const DeleteConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: `More actions for ${FERRY}` }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Delete request' }))
    const dialog = await body.findByRole('dialog', { name: 'Delete this request?' })
    await waitFor(() => expect(within(dialog).getByText(`The request for ${FERRY} is removed. This can't be undone.`)).toBeVisible())
  },
}

export const OnTheirWay: Story = {
  parameters: {
    msw: [requests(allRequests.map((r) => (r.id === 6 ? { ...r, wanted: 11, have: 4, waiting: 7 } : { ...r, wanted: 5, have: 5, waiting: 0 })))],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: /^On their way/ }))
    await expect(await canvas.findByText('4 of 11 chapters here')).toBeVisible()
  },
}

export const DoneTab: Story = {
  parameters: {
    msw: [
      requests([
        ...allRequests.map((r) => ({ ...r, wanted: 5, have: 5, waiting: 0 })),
        { ...pendingRequests[0], id: 60, title: 'Kept Lantern', returnsAt: new Date(Date.now() + 864_000_000).toISOString() },
      ]),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('tab', { name: /^Done/ }))
    await expect(await canvas.findByText('Kept Lantern')).toBeVisible()
    await expect(canvas.getByText('Not available from any enabled source')).toBeVisible()
    await expect(canvas.getAllByText('Approved')[0]).toBeVisible()
    await expect(canvas.getAllByText('Rejected')[0]).toBeVisible()
    await expect(canvas.queryByText(/^Rejected by/)).toBeNull()
  },
}

/** The address a notification opens, for a request that isn't in the first tab. */
export const FromANotification: Story = {
  parameters: { router: { path: '/requests', initialEntries: ['/requests?request=8'] } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Paper Crane Cartel')).toBeVisible()
    await waitFor(() => expect(document.activeElement).toHaveAttribute('data-request', '8'))
  },
}

export const WithoutRootFolders: Story = {
  parameters: { msw: [http.get(api('/rootfolder'), () => HttpResponse.json([]))] },
  play: async ({ canvas }) => {
    const card = await cardOf(canvas, FERRY)
    await expect(await card.findByText(/^Add a root folder first/)).toBeVisible()
    await expect(card.getByRole('button', { name: `Add and download: ${FERRY}` })).toBeDisabled()
  },
}

export const NothingToDecide: Story = {
  parameters: { msw: [requests([])] },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Nothing to decide')).toBeVisible()
    await userEvent.click(canvas.getByRole('tab', { name: 'On their way' }))
    await expect(await canvas.findByText('Nothing is on its way')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/requests'), () => neverResolve())] },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelectorAll('.requests-card .requests-card-cover')).toHaveLength(2))
  },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/requests'), () => failWith(500, 'The requests could not be loaded'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load requests")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
