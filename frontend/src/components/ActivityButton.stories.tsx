import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { awaitingImportItem, queueItems, queuePage } from '../../.storybook/mocks/operations/queue'
import type { QueueSummaryDto } from '../api/types'
import { ActivityButton } from './ActivityButton'

const withQueue = (summary: QueueSummaryDto, items = queueItems) => [
  http.get(api('/queue/summary'), () => HttpResponse.json(summary)),
  http.get(api('/queue'), () => HttpResponse.json(queuePage(items))),
]

const meta = {
  component: ActivityButton,
  tags: ['ai-generated'],
  parameters: { layout: 'centered', msw: withQueue({ active: 9, awaitingImport: 0, failed: 2 }) },
  decorators: [
    // The dropdown opens below and to the left of the icon, so leave it somewhere to go.
    (Story) => (
      <div style={{ minHeight: 560, minWidth: 400, display: 'flex', justifyContent: 'flex-end', alignItems: 'flex-start' }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ActivityButton>

export default meta
type Story = StoryObj<typeof meta>

export const Downloading: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Activity, 9 downloads in progress' }))
    // The popover renders in a portal on document.body.
    const body = within(canvasElement.ownerDocument.body)
    const dropdown = await body.findByRole('dialog', { name: 'Activity' })
    await waitFor(() => expect(within(dropdown).getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0))
    await expect(await within(dropdown).findByText('14/22')).toBeVisible()
    await expect(await within(dropdown).findByText(/^and \d+ more$/)).toBeVisible()

    await userEvent.click(await within(dropdown).findByRole('button', { name: 'Open Activity' }))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Activity' })).toBeNull())
  },
}

/** Only waiting rows: nothing is downloading, so there is no number, and the name says they are queued. */
export const OnlyQueued: Story = {
  parameters: {
    msw: withQueue({ active: 2, queued: 2, awaitingImport: 0, failed: 0 }, queueItems.filter((q) => q.status === 'Queued')),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Activity, 2 downloads queued' }))
    const dropdown = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Activity' })
    await expect(within(dropdown).queryByText(/in progress/)).toBeNull()
  },
}

export const WaitingForImport: Story = {
  parameters: { msw: withQueue({ active: 0, awaitingImport: 1, failed: 0 }, [awaitingImportItem]) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(
      await canvas.findByRole('button', { name: 'Activity, 1 download waiting for an import decision' }),
    )
    const dropdown = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Activity' })
    await expect(await within(dropdown).findByText('Needs review')).toBeVisible()
  },
}

/** The last download settles while the dropdown is open: failures are counted in the danger tone. */
export const SettledWithFailures: Story = {
  parameters: { msw: withQueue({ active: 1, awaitingImport: 0, failed: 2 }, []) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Activity, 1 download in progress' }))
    const dropdown = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Activity' })
    const line = await within(dropdown).findByText('2 downloads failed')
    const probe = canvasElement.ownerDocument.createElement('span')
    probe.style.color = 'var(--danger)'
    dropdown.append(probe)
    await expect(getComputedStyle(line).color).toBe(getComputedStyle(probe).color)
    probe.remove()
  },
}

/** The queue fails to load: the dropdown says so with Retry instead of claiming every download finished. */
export const QueueLoadFailed: Story = {
  parameters: {
    msw: [
      http.get(api('/queue/summary'), () => HttpResponse.json({ active: 1, awaitingImport: 0, failed: 0 })),
      http.get(api('/queue'), () => failWith(500, 'The queue is not available')),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Activity, 1 download in progress' }))
    const dropdown = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Activity' })
    const alert = await within(dropdown).findByRole('alert', {}, { timeout: 5000 })
    await expect(within(alert).getByText("Couldn't load the queue")).toBeVisible()
    await expect(within(alert).getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(within(dropdown).queryByText('All downloads finished')).toBeNull()
  },
}

export const Idle: Story = {
  parameters: { msw: withQueue({ active: 0, awaitingImport: 0, failed: 3 }, []) },
  play: async ({ canvas }) => {
    // Nothing in flight: the icon is the old plain link and opens no dropdown.
    await waitFor(async () =>
      expect(await canvas.findByRole('link', { name: 'Activity' })).toHaveAttribute('href', '/activity'),
    )
    await expect(canvas.queryByRole('button', { name: /activity/i })).toBeNull()
  },
}
