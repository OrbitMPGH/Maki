import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { useQueryClient } from '@tanstack/react-query'
import { api, failWith } from '../../.storybook/mocks/api'
import { failedCause, needsEntry, needsYouWith } from '../../.storybook/mocks/operations/needsYou'
import { noPause, pausedAll, queueEta, queueItems, queuePage } from '../../.storybook/mocks/operations/queue'
import type { NeedsYouEntry } from '../api/needsYou'
import type { QueueSummaryDto } from '../api/types'
import { ActivityButton } from './ActivityButton'

const IDLE: QueueSummaryDto = { active: 0, awaitingImport: 0, failed: 0, queued: 0, waitingSeries: 0 }
const BUSY: QueueSummaryDto = { ...IDLE, active: 500, queued: 496, waitingSeries: 5 }

const withQueue = (summary: QueueSummaryDto | (() => QueueSummaryDto), needs: NeedsYouEntry[] = [], pause = noPause) => [
  http.get(api('/queue/summary'), () => HttpResponse.json(typeof summary === 'function' ? summary() : summary)),
  http.get(api('/queue'), () => {
    const { active, queued = 0 } = typeof summary === 'function' ? summary() : summary
    return HttpResponse.json(queuePage(active > queued ? queueItems : []))
  }),
  http.get(api('/queue/eta'), () => HttpResponse.json({ ...queueEta, queueSeconds: 4.25 * 3600 })),
  http.get(api('/queue/pause'), () => HttpResponse.json(pause)),
  ...needsYouWith(needs),
]

const failures = failedCause(
  'challengeWanted',
  'error.download.challengeNotSolved',
  'comick',
  [{ code: 'open', args: { path: '/settings?tab=downloads&s=flaresolverr' }, permission: 'Admin' }],
  { count: 14 },
)
const decision = needsEntry({
  id: 'import-waiting',
  kind: 'import-waiting',
  area: 'activity',
  examples: [{ seriesId: 3, title: 'Paper Moon Ferry', coverUrl: '/api/v1/mediacover/3/cover.jpg' }],
  facts: { release: 'Paper Moon Ferry v03 (Digital)', reason: 'error.upgrades.volumeGuard' },
  actions: [{ code: 'queue.reviewImport', args: { queueItemId: 7 }, permission: 'ManageDownloadQueue' }],
})

const meta = {
  component: ActivityButton,
  tags: ['ai-generated'],
  parameters: { layout: 'centered', msw: withQueue(BUSY) },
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
type Play = Parameters<NonNullable<Story['play']>>[0]

const arc = (root: HTMLElement) => root.querySelector('.activity-arc')
const count = (root: HTMLElement) => root.querySelector<HTMLElement>('.mantine-Indicator-indicator')

const openPanel = async ({ canvas, canvasElement, userEvent }: Play, name: string) => {
  await userEvent.click(await canvas.findByRole('button', { name }))
  // The popover renders in a portal on document.body.
  return within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Activity' }))
}

/** Nothing runs and nothing needs you: a plain link, with no arc and no count. */
export const Idle: Story = {
  parameters: { msw: withQueue(IDLE) },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByRole('link', { name: 'Activity' })).toHaveAttribute('href', '/activity')
    await expect(arc(canvasElement)).toBeNull()
    await expect(count(canvasElement)).toBeNull()
  },
}

/** The arc turns and nothing is counted: a download that runs needs nobody. */
export const Working: Story = {
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, 4 downloads in progress')
    await expect(arc(context.canvasElement)).not.toBeNull()
    await expect(count(context.canvasElement)).toBeNull()
    await expect(await panel.findByText('4 downloading')).toBeVisible()
    await expect(await panel.findByText('About 4h 15m left')).toBeVisible()
    await expect(await panel.findByText('14/22')).toBeVisible()
    await expect(panel.getByText('Then 496 downloads from 5 series')).toBeVisible()
    await expect(panel.getByRole('button', { name: 'Pause downloads' })).toBeVisible()
    await context.userEvent.click(panel.getByRole('link', { name: 'Open Activity' }))
    await waitFor(() =>
      expect(within(context.canvasElement.ownerDocument.body).queryByRole('dialog', { name: 'Activity' })).toBeNull(),
    )
  },
}

/** Only waiting rows: nothing is downloading, so the arc stands off, and the name says they are queued. */
export const OnlyQueued: Story = {
  parameters: { msw: withQueue({ ...IDLE, active: 2, queued: 2, waitingSeries: 1 }) },
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, 2 downloads queued')
    await expect(arc(context.canvasElement)).toBeNull()
    await expect(await panel.findByText('2 downloads from 1 series waiting')).toBeVisible()
    const body = within(context.canvasElement.ownerDocument.body)
    await waitFor(() => expect(body.getByRole('dialog', { name: 'Activity' })).toContainElement(document.activeElement as HTMLElement))
    await context.userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Activity' })).toBeNull())
    await expect(context.canvas.getByRole('button', { name: 'Activity, 2 downloads queued' })).toHaveFocus()
  },
}

export const DecisionWaits: Story = {
  parameters: { msw: withQueue({ ...BUSY, awaitingImport: 1 }, [decision]) },
  play: async (context) => {
    await openPanel(context, 'Activity, 1 waits for a decision')
    await expect(arc(context.canvasElement)).not.toBeNull()
    await expect(count(context.canvasElement)?.textContent).toBe('1')
  },
}

/** Red wins over amber, the name says both, and it shows with nothing running. */
export const Failed: Story = {
  parameters: { msw: withQueue({ ...IDLE, awaitingImport: 1, failed: 14 }, [failures, decision]) },
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, 14 failed, 1 waits for a decision')
    await expect(count(context.canvasElement)?.textContent).toBe('14')
    await expect(context.canvasElement.querySelector('.count-indicator')).toHaveAttribute('data-tone', 'danger')
    const pill = context.canvasElement.querySelector('.count-indicator > .mantine-Indicator-indicator')!
    // Mantine paints the pill in a ::before; the accent there would hide the red.
    await expect(getComputedStyle(pill, '::before').backgroundColor).toBe(getComputedStyle(pill).backgroundColor)
    await expect(getComputedStyle(pill).getPropertyValue('--indicator-color')).toBe(getComputedStyle(pill).getPropertyValue('--danger'))
    await expect(panel.getAllByRole('listitem')).toHaveLength(2)
    await expect(panel.queryByText('All downloads finished')).toBeNull()
  },
}

const resumed = fn()

export const Paused: Story = {
  beforeEach: () => {
    resumed.mockClear()
  },
  parameters: {
    msw: [
      http.delete(api('/queue/pause'), () => {
        resumed()
        return HttpResponse.json(noPause)
      }),
      ...withQueue({ ...IDLE, active: 12, queued: 12, waitingSeries: 3 }, [], pausedAll),
    ],
  },
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, Downloads paused')
    await expect(arc(context.canvasElement)).toBeNull()
    await context.userEvent.click(panel.getByRole('button', { name: 'Resume downloads' }))
    await waitFor(() => expect(resumed).toHaveBeenCalledOnce())
    await expect(await panel.findByRole('button', { name: 'Pause downloads' })).toBeVisible()
  },
}

/** What already runs finishes, and the pause is still the first thing said. */
export const PausedWhileSomeFinish: Story = {
  parameters: { msw: withQueue(BUSY, [], pausedAll) },
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, Downloads paused')
    await expect(await panel.findByText('Downloads paused')).toBeVisible()
    await expect(await panel.findByText('4 still finishing')).toBeVisible()
    await expect(panel.queryByText(/downloading$/)).toBeNull()
    await expect(panel.queryByText(/left$/)).toBeNull()
    await expect(panel.getByRole('button', { name: 'Resume downloads' })).toBeVisible()
  },
}

export const WorkingOnPaper: Story = { ...DecisionWaits, globals: { background: 'paper' } }

export const WorkingRightToLeft: Story = {
  ...DecisionWaits,
  decorators: [
    (Story) => (
      <div dir="rtl">
        <Story />
      </div>
    ),
  ],
}

let left = 1

function Refresh() {
  const queryClient = useQueryClient()
  return (
    <button type="button" onClick={() => void queryClient.invalidateQueries()}>
      refresh
    </button>
  )
}

/** The last download ends: the arc stops, and the open panel settles instead of slamming shut. */
export const LastDownloadEnds: Story = {
  beforeEach: () => {
    left = 1
  },
  parameters: { msw: withQueue(() => ({ ...IDLE, active: left })) },
  render: (args) => (
    <>
      <ActivityButton {...args} />
      <Refresh />
    </>
  ),
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, 1 download in progress')
    await expect(arc(context.canvasElement)).not.toBeNull()
    left = 0
    context.canvas.getByRole('button', { name: 'refresh' }).click()
    await waitFor(() => expect(arc(context.canvasElement)).toBeNull())
    await expect(await panel.findByText('All downloads finished')).toBeVisible()
  },
}

/** What failed is somebody else's to fix: the icon counts nothing, and the panel has no button for it. */
export const ReaderView: Story = {
  parameters: { auth: 'reader', msw: withQueue({ ...BUSY, failed: 14 }) },
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, 4 downloads in progress')
    await expect(count(context.canvasElement)).toBeNull()
    await expect(panel.queryByRole('button', { name: 'Pause downloads' })).toBeNull()
  },
}

/** The queue fails to load: the dropdown says so with Retry instead of claiming every download finished. */
export const QueueLoadFailed: Story = {
  parameters: {
    msw: [http.get(api('/queue'), () => failWith(500, 'The queue is not available')), ...withQueue({ ...IDLE, active: 1 })],
  },
  play: async (context) => {
    const panel = await openPanel(context, 'Activity, 1 download in progress')
    const alert = await panel.findByRole('alert', {}, { timeout: 5000 })
    await expect(within(alert).getByText("Couldn't load the queue")).toBeVisible()
    await expect(within(alert).getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(panel.queryByText('All downloads finished')).toBeNull()
  },
}
