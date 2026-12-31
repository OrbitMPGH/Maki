import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve, readerMe, signedInAs } from '../../../.storybook/mocks/api'
import {
  failedCause,
  failedCauses,
  needsYouWith,
  otherKinds,
  removeFailed,
  retryFailed,
  waitingCause,
} from '../../../.storybook/mocks/operations/needsYou'
import type { NeedsYouEntry } from '../../api/needsYou'
import { NeedsYouGroup } from './NeedsYouGroup'
import { NeedsYouPill } from './NeedsYouPill'

const meta = {
  component: NeedsYouGroup,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  args: { area: 'all' },
} satisfies Meta<typeof NeedsYouGroup>

export default meta
type Story = StoryObj<typeof meta>

const phone = { viewport: { value: 'mobile1', isRotated: false } }

const noPages = failedCause('notDelivered', 'error.download.noPages', 'mangadex', [retryFailed('error.download.noPages', 'mangadex')])
const purchase = failedCause('needsPurchase', 'error.download.sourceNeedsPurchase', 'asura', [
  removeFailed('error.download.sourceNeedsPurchase', 'asura'),
  retryFailed('error.download.sourceNeedsPurchase', 'asura'),
])
const rows = (root: HTMLElement) => root.querySelectorAll('.needs-row:not([aria-hidden])')

/** Every kind but a failed download, once. */
export const EveryKind: Story = {
  parameters: { msw: needsYouWith(otherKinds) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Needs you' })).toBeVisible()
    await expect(rows(canvasElement)).toHaveLength(3)
    await userEvent.click(canvas.getByRole('button', { name: 'Show all' }))
    await waitFor(() => expect(rows(canvasElement)).toHaveLength(otherKinds.length))
    await expect(canvas.queryByText('Something needs a look')).toBeNull()
    await expect(canvas.getByText('The folder /data/manga is offline')).toBeVisible()
  },
}

/** Notifications on a phone leaves the screen to the notifications: the worst one, and the rest on request. */
export const EveryKindOnAPhone: Story = {
  globals: phone,
  parameters: { msw: needsYouWith(otherKinds) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('heading', { level: 2, name: 'Needs you' })
    await expect(rows(canvasElement)).toHaveLength(1)
    await userEvent.click(canvas.getByRole('button', { name: 'Show all' }))
    await waitFor(() => expect(rows(canvasElement)).toHaveLength(otherKinds.length))
  },
}

/** Failed downloads, one row per cause. Two sources clear by themselves and stay folded under the rest. */
export const FailuresByCause: Story = {
  args: { area: 'activity' },
  parameters: { msw: needsYouWith([...failedCauses, waitingCause('weebcentral', 25), waitingCause('mangadex', 90)]) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Show 12 more' }))
    await waitFor(() => expect(rows(canvasElement)).toHaveLength(failedCauses.length))
    await expect(canvas.getByRole('link', { name: 'Set up FlareSolverr' })).toHaveAttribute('href', '/settings?tab=downloads&s=flaresolverr')
    await userEvent.click(canvas.getByRole('button', { name: '2 sources try again by themselves' }))
    await waitFor(() => expect(rows(canvasElement)).toHaveLength(failedCauses.length + 2))
  },
}

export const OneRow: Story = {
  args: { area: 'activity' },
  parameters: { msw: needsYouWith([noPages]) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Retry 12 chapters' })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Show/ })).toBeNull()
  },
}

export const EightRows: Story = {
  args: { area: 'activity' },
  parameters: { msw: needsYouWith(failedCauses.slice(0, 8)) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const more = await canvas.findByRole('button', { name: 'Show 3 more' })
    await expect(rows(canvasElement)).toHaveLength(5)
    await userEvent.click(more)
    await waitFor(() => expect(rows(canvasElement)).toHaveLength(8))
    await expect(canvas.getByRole('button', { name: 'Show fewer' })).toHaveFocus()
  },
}

export const Phone: Story = {
  args: { area: 'activity' },
  globals: phone,
  parameters: { msw: needsYouWith([...failedCauses.slice(0, 5), waitingCause('weebcentral', 25)]) },
  play: async ({ canvas }) => {
    const main = await canvas.findByRole('link', { name: 'Set up FlareSolverr' })
    await waitFor(() => expect(main.getBoundingClientRect().height).toBeGreaterThanOrEqual(44))
  },
}

export const RightToLeft: Story = {
  parameters: { msw: needsYouWith(otherKinds.slice(0, 5)) },
  beforeEach: () => {
    document.documentElement.dir = 'rtl'
    return () => {
      document.documentElement.removeAttribute('dir')
    }
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Needs you' })).toBeVisible()
  },
}

/** The button shows that it is at work, and can't be pressed twice. */
export const RunningFix: Story = {
  args: { area: 'activity' },
  parameters: { msw: [...needsYouWith([noPages]), http.post(api('/queue/retry-failed'), neverResolve)] },
  play: async ({ canvas, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Retry 12 chapters' })
    await userEvent.click(button)
    await waitFor(() => expect(button).toHaveAttribute('data-loading'))
    await expect(button).toBeDisabled()
  },
}

/** The row stays, its button comes back and the reason is said. */
export const FailingFix: Story = {
  args: { area: 'activity' },
  parameters: {
    msw: [...needsYouWith([noPages]), http.post(api('/queue/retry-failed'), () => failWith(500, 'The queue is busy'))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Retry 12 chapters' })
    await userEvent.click(button)
    await expect(await within(canvasElement.ownerDocument.body).findByText('The queue is busy')).toBeInTheDocument()
    await waitFor(() => expect(button).toBeEnabled())
  },
}

let left: NeedsYouEntry[] = []
const retried = fn()

/** With the last row the whole group goes. */
export const LastRowLeaves: Story = {
  args: { area: 'activity' },
  beforeEach: () => {
    left = [noPages]
    retried.mockClear()
  },
  parameters: {
    msw: [
      ...needsYouWith(() => left),
      http.post(api('/queue/retry-failed'), async ({ request }) => {
        retried(await request.json())
        left = []
        return HttpResponse.json({ affected: 12 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Retry 12 chapters' }))
    await waitFor(() => expect(canvas.queryByRole('heading', { name: 'Needs you' })).toBeNull())
    await expect(retried).toHaveBeenCalledTimes(1)
    await expect(retried).toHaveBeenCalledWith({ reason: 'error.download.noPages', source: 'mangadex' })
    await expect(await within(canvasElement.ownerDocument.body).findByText('12 chapters are queued again')).toBeInTheDocument()
  },
}

const removed = fn()

/** Remove sends the row's own reason and source, after a question with the number it counted itself. */
export const RemoveSendsBoth: Story = {
  args: { area: 'activity' },
  beforeEach: () => {
    removed.mockClear()
  },
  parameters: {
    msw: [
      ...needsYouWith([purchase]),
      http.get(api('/queue/failed'), () =>
        HttpResponse.json([
          { reasonKey: 'error.download.sourceNeedsPurchase', sourceName: 'asura', count: 14, idSum: 91 },
          { reasonKey: 'error.download.sourceNeedsPurchase', sourceName: 'mangadex', count: 5 },
          { reasonKey: 'error.download.noPages', sourceName: 'asura', count: 9 },
        ]),
      ),
      http.post(api('/queue/remove-failed'), async ({ request }) => {
        removed(await request.json())
        return HttpResponse.json({ affected: 14 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove from queue' }))
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: /Remove 14 failed downloads\?/ })
    await expect(removed).not.toHaveBeenCalled()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Remove 14 downloads' }))
    await waitFor(() => expect(removed).toHaveBeenCalledTimes(1))
    await expect(removed).toHaveBeenCalledWith({
      reason: 'error.download.sourceNeedsPurchase',
      source: 'asura',
      expected: { count: 14, idSum: 91 },
    })
  },
}

/** Nothing is drawn and no toast comes up: the group is an extra. */
export const RequestFails: Story = {
  args: { area: 'activity' },
  parameters: { msw: [http.get(api('/needs-you'), () => failWith(500, 'No list today'))] },
  play: async ({ canvas, canvasElement }) => {
    await new Promise((done) => setTimeout(done, 300))
    await expect(canvas.queryByRole('heading', { name: 'Needs you' })).toBeNull()
    await expect(within(canvasElement.ownerDocument.body).queryByText('No list today')).toBeNull()
  },
}

const inTheBar = () => (
  <div className="app-header-actions">
    <NeedsYouPill />
  </div>
)

const waiting = otherKinds.filter((entry) => !entry.retryAt).length

export const Pill: Story = {
  render: inTheBar,
  parameters: { msw: needsYouWith(otherKinds) },
  play: async ({ canvas, canvasElement }) => {
    const pill = await canvas.findByRole('link', {
      name: `Library folder offline: The folder /data/manga is offline. ${waiting} things need you`,
    })
    await expect(pill).toHaveAttribute('href', '/health')
    await expect(canvasElement.querySelector('.count-indicator')).toHaveTextContent(String(waiting))
  },
}

/** The icon keeps its place, so nothing beside it moves. */
export const PillWithNothingWaiting: Story = {
  render: inTheBar,
  parameters: { msw: needsYouWith([]) },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('link', { name: 'Nothing needs you' })).toHaveAttribute('href', '/notifications')
    await expect(canvasElement.querySelector('.count-indicator')).toHaveTextContent('')
  },
}

/** Whoever manages sources can't open Health, where this one belongs. */
export const PillForAPageTheyCannotOpen: Story = {
  render: inTheBar,
  parameters: {
    msw: [
      signedInAs({ ...readerMe, permissionNames: ['ManageSources'] }),
      ...needsYouWith(otherKinds.filter((entry) => entry.kind === 'series-no-source')),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: /source/ })).toHaveAttribute('href', '/notifications')
  },
}

export const PillOnAPhone: Story = {
  ...Pill,
  globals: phone,
  play: async ({ canvas }) => {
    const pill = await canvas.findByRole('link', { name: /The folder \/data\/manga is offline/ })
    await waitFor(() => expect(pill.getBoundingClientRect().width).toBe(44))
    await expect(pill.getBoundingClientRect().height).toBe(44)
  },
}

const asked = fn()

/** Someone nothing can wait for never asks. */
export const PillWithoutPermission: Story = {
  render: inTheBar,
  beforeEach: () => {
    asked.mockClear()
  },
  parameters: {
    msw: [
      signedInAs({ ...readerMe, permissionNames: ['AddSeries'] }),
      http.get(api('/needs-you/summary'), () => {
        asked()
        return HttpResponse.json({ count: 0, worst: null })
      }),
    ],
  },
  play: async ({ canvas }) => {
    await new Promise((done) => setTimeout(done, 300))
    await expect(asked).not.toHaveBeenCalled()
    await expect(canvas.queryByRole('link')).toBeNull()
  },
}
