import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang } from '../../.storybook/mocks/api'
import { inboxHandlers, inboxItems, longInbox } from '../../.storybook/mocks/shell/inbox'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { bodyOf, clickBtn, noText, seeRole, seeText, textPlay, withBox, type Scope } from '../../.storybook/storyHelpers'
import type { InboxItem } from '../api/inbox'
import { NotificationBell } from './NotificationBell'

const withInbox = (items: InboxItem[], extra: HttpHandler[] = []) => layerHandlers(() => [...extra, ...inboxHandlers(items)])
const visible = (s: Scope, text: string) => waitFor(async () => expect(await s.findByText(text)).toBeVisible())
const meta = {
  component: NotificationBell, tags: ['ai-generated'], parameters: { layout: 'centered' },
  decorators: [withBox({ minHeight: 560, minWidth: 420, display: 'flex', justifyContent: 'flex-end', alignItems: 'flex-start' })],
  beforeEach: withInbox(inboxItems),
} satisfies Meta<typeof NotificationBell>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const bell = (run: (b: Scope, u: PlayCtx['userEvent']) => Promise<unknown>, items = inboxItems, extra: HttpHandler[] = []): Story => ({
  ...(items !== inboxItems || extra.length ? { beforeEach: withInbox(items, extra) } : {}),
  play: async ({ canvas, canvasElement, userEvent }) => { await clickBtn(canvas, userEvent, 'Notifications'); await run(bodyOf(canvasElement), userEvent) },
})

export const Closed: Story = { play: async ({ canvas }) => { await seeRole(canvas, 'button', 'Notifications'); await seeText(canvas, '6') } }
export const Open = bell(async (b) => {
  await visible(b, 'New chapters: Lanterns Over Kasumi')
  await seeText(b, 'Download failed: Iron Petal Academy')
  await seeRole(b, 'button', 'See all notifications')
})
export const AchievementBadge = bell(async (b) => {
  const row = (await b.findByText('Achievement unlocked: Night Owl')).closest('.inbox-row') as HTMLElement
  await expect(row.querySelector('.mantine-ThemeIcon-root')).not.toBeNull()
}, inboxItems.map((i) => (i.type === 'achievementUnlocked' ? { ...i, badge: { icon: 'owl', tier: 3 } } : i)))
export const ManyUnread: Story = { beforeEach: withInbox(longInbox.map((i) => ({ ...i, read: false }))), play: textPlay('99+') }
export const Empty = bell((b) => visible(b, 'No notifications yet'), [])
export const Loading = bell((b) => waitFor(async () => expect(await b.findByText('Loading…')).toBeInTheDocument()), inboxItems, [getHang('/inbox')])
export const LoadFailed = bell(async (b) => {
  await seeText(b, "Couldn't load notifications"); await seeRole(b, 'button', 'Retry'); await noText(b, 'No notifications yet')
}, inboxItems, [getFail('/inbox')])
export const MarkAllRead = bell(async (b, u) => {
  await clickBtn(b, u, 'Mark all read')
  await waitFor(() => expect(b.queryByRole('button', { name: 'Mark all read' })).toBeNull())
})
