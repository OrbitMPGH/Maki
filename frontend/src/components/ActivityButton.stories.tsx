import { getFail, getJson } from '@sb/mocks/api'
import { awaitingImportItem, queueItems, queuePage } from '@sb/mocks/operations/queue'
import { bodyOf, clickBtn, expect, goneRole, noRole, noText, openDialog, seeAll, seeText, wf, withBox, within, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import type { QueueSummaryDto } from '@/api/types'
import { ActivityButton } from './ActivityButton'

const withQueue = (summary: QueueSummaryDto, items = queueItems) => [getJson('/queue/summary', summary), getJson('/queue', queuePage(items))]
const meta = {
  component: ActivityButton, tags: ['ai-generated'], parameters: { layout: 'centered', msw: withQueue({ active: 9, awaitingImport: 0, failed: 2 }) },
  decorators: [withBox({ minHeight: 560, minWidth: 400, display: 'flex', justifyContent: 'flex-end', alignItems: 'flex-start' })],
} satisfies Meta<typeof ActivityButton>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const popover = (btn: string, run: (d: Scope, ctx: PlayCtx) => Promise<void>, msw?: ReturnType<typeof withQueue>): Story => ({
  ...(msw ? { parameters: { msw } } : {}), play: async (ctx) => run(await openDialog(ctx.canvas, ctx.userEvent, btn, 'Activity', ctx.canvasElement), ctx),
})
export const Downloading = popover('Activity, 9 downloads in progress', async (d, { canvasElement, userEvent }) => {
  await seeAll(d, 'Lanterns Over Kasumi')
  await seeText(d, '14/22', /^and \d+ more$/)
  await clickBtn(d, userEvent, 'Open Activity')
  await goneRole(bodyOf(canvasElement), 'dialog', 'Activity')
})
export const WaitingForImport = popover('Activity, 1 download waiting for an import decision', async (d) => { await seeText(d, 'Needs review') }, withQueue({ active: 0, awaitingImport: 1, failed: 0 }, [awaitingImportItem]))
export const SettledWithFailures = popover('Activity, 1 download in progress', async (d, { canvasElement }) => {
  const dropdown = await bodyOf(canvasElement).findByRole('dialog', { name: 'Activity' })
  const line = await d.findByText('2 downloads failed')
  const probe = canvasElement.ownerDocument.createElement('span')
  probe.style.color = 'var(--danger)'
  dropdown.append(probe)
  await expect(getComputedStyle(line).color).toBe(getComputedStyle(probe).color)
  probe.remove()
}, withQueue({ active: 1, awaitingImport: 0, failed: 2 }, []))
export const QueueLoadFailed = popover('Activity, 1 download in progress', async (d) => {
  const alert = within(await d.findByRole('alert', {}, { timeout: 5000 }))
  await expect(alert.getByText("Couldn't load the queue")).toBeVisible()
  await expect(alert.getByRole('button', { name: 'Retry' })).toBeVisible()
  await noText(d, 'All downloads finished')
}, [getJson('/queue/summary', { active: 1, awaitingImport: 0, failed: 0 }), getFail('/queue', 500, 'The queue is not available')])
export const Idle: Story = {
  parameters: { msw: withQueue({ active: 0, awaitingImport: 0, failed: 3 }, []) },
  play: async ({ canvas }) => {
    await wf(async () => expect(await canvas.findByRole('link', { name: 'Activity' })).toHaveAttribute('href', '/activity'))
    await noRole(canvas, 'button', /activity/i)
  },
}
