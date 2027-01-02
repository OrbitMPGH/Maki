import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, type HttpHandler } from 'msw'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { needsYouWith, otherKinds } from '../../.storybook/mocks/operations/needsYou'
import { inboxHandlers, inboxItems, longInbox, newsItems } from '../../.storybook/mocks/shell/inbox'
import type { InboxItem } from '../api/inbox'
import { NotificationBell } from './NotificationBell'

const withInbox = (items: InboxItem[], extra: HttpHandler[] = []) =>
  layerHandlers(() => [...extra, ...inboxHandlers(items)])

const meta = {
  component: NotificationBell,
  tags: ['ai-generated'],
  parameters: { layout: 'centered' },
  decorators: [
    // The dropdown opens below and to the left of the bell, so leave it somewhere to go.
    (Story) => (
      <div style={{ minHeight: 560, minWidth: 420, display: 'flex', justifyContent: 'flex-end', alignItems: 'flex-start' }}>
        <Story />
      </div>
    ),
  ],
  beforeEach: withInbox(inboxItems),
} satisfies Meta<typeof NotificationBell>

export default meta
type Story = StoryObj<typeof meta>

export const Closed: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Notifications' })).toBeVisible()
    // Six of the fixture's rows are unread; the badge is its own query.
    await expect(await canvas.findByText('6')).toBeVisible()
  },
}

export const Open: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    // The popover renders in a portal on document.body.
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText('New chapters: Lanterns Over Kasumi')).toBeVisible())
    await expect(await body.findByText('Download failed: Iron Petal Academy')).toBeVisible()
    await expect(await body.findByRole('link', { name: 'Show all' })).toHaveAttribute('href', '/notifications')
  },
}

// An unlock carries its badge the way a chapter row carries its cover; a row without one keeps the trophy.
export const AchievementBadge: Story = {
  beforeEach: withInbox(
    inboxItems.filter((i) => i.type === 'achievementUnlocked').map((i) => ({ ...i, badge: { icon: 'owl', tier: 3 } })),
  ),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    const body = within(canvasElement.ownerDocument.body)
    const title = await body.findByText('Achievement unlocked: Night Owl')
    const row = title.closest('.inbox-row') as HTMLElement
    await expect(row.querySelector('.badge-filling')).not.toBeNull()
  },
}

const openBell = async ({ canvas, canvasElement, userEvent }: Parameters<NonNullable<Story['play']>>[0]) => {
  await userEvent.click(await canvas.findByRole('button', { name: /^Notifications/ }))
  return within(canvasElement.ownerDocument.body)
}

const folder = otherKinds.find((entry) => entry.kind === 'folder-offline')!

/** The number on the bell is the number of rows over "Earlier". What is stuck stands on Health and in the top bar. */
export const NewThenEarlier: Story = {
  beforeEach: withInbox(newsItems, needsYouWith([folder])),
  play: async (context) => {
    const body = await openBell(context)
    const fresh = within(await body.findByRole('region', { name: 'New' }))
    await expect(body.getByText('5 new')).toBeVisible()
    await expect(fresh.getAllByText('Unread')).toHaveLength(5)
    await expect(fresh.getByRole('link', { name: 'Read Lanterns Over Kasumi' })).toHaveAttribute('href', '/read/4201')
    await expect(fresh.getByText('Chapter 89: The source answered 403.')).toBeVisible()
    await expect(fresh.getByText('Download failed')).toBeVisible()
    const earlier = within(body.getByRole('region', { name: 'Earlier' }))
    await expect(earlier.queryByText('Unread')).toBeNull()
    await expect(earlier.getByText('Backup taken')).toBeVisible()
    await expect(body.queryByRole('region', { name: 'Needs you' })).toBeNull()
    await context.userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('region', { name: 'New' })).toBeNull())
    await expect(context.canvas.getByRole('button', { name: /^Notifications/ })).toHaveFocus()
  },
}

/** Read moves a row under "Earlier" and takes one off the bell. */
export const ReadingOne: Story = {
  beforeEach: withInbox(newsItems),
  play: async (context) => {
    const body = await openBell(context)
    const link = await body.findByRole('link', { name: 'Read Lanterns Over Kasumi' })
    link.addEventListener('click', (event) => event.preventDefault(), { once: true })
    await context.userEvent.click(link)
    await expect(await context.canvas.findByRole('button', { name: 'Notifications, 4 unread' })).toBeVisible()
  },
}

/** More unread than one page holds: the older ones come in place, and nothing read stands before them. */
export const MoreThanAPage: Story = {
  beforeEach: withInbox(longInbox.slice(0, 20).map((i) => ({ ...i, read: false }))),
  play: async (context) => {
    const body = await openBell(context)
    const fresh = within(await body.findByRole('region', { name: 'New' }))
    await expect(fresh.getAllByText('Unread')).toHaveLength(12)
    await context.userEvent.click(body.getByRole('button', { name: 'Show more' }))
    await waitFor(() => expect(fresh.getAllByText('Unread')).toHaveLength(20))
    await expect(body.queryByRole('button', { name: 'Show more' })).toBeNull()
  },
}

/** The read ones start past the first page, and still stand under "Earlier" once every unread one is there. */
export const EarlierBelowAPage: Story = {
  beforeEach: withInbox(longInbox.slice(0, 20).map((i, at) => ({ ...i, read: at >= 13 }))),
  play: async (context) => {
    const body = await openBell(context)
    await context.userEvent.click(await body.findByRole('button', { name: 'Show more' }))
    await expect(await body.findByRole('region', { name: 'Earlier' })).toBeInTheDocument()
  },
}

export const OnAPhone: Story = {
  ...NewThenEarlier,
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  decorators: [
    (Story) => (
      <div style={{ width: 'calc(100vw - 32px)', display: 'flex', justifyContent: 'flex-end' }}>
        <Story />
      </div>
    ),
  ],
}

export const ManyUnread: Story = {
  beforeEach: withInbox(longInbox.map((i) => ({ ...i, read: false }))),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('99+')).toBeVisible()
  },
}

export const Empty: Story = {
  beforeEach: withInbox([]),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText('No notifications yet')).toBeVisible())
  },
}

export const Loading: Story = {
  beforeEach: withInbox(inboxItems, [http.get(api('/inbox'), () => neverResolve())]),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByText('Loading…')).toBeInTheDocument())
  },
}

export const LoadFailed: Story = {
  beforeEach: withInbox(inboxItems, [http.get(api('/inbox'), () => failWith(500))]),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText("Couldn't load notifications")).toBeVisible()
    await expect(body.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(body.queryByText('No notifications yet')).toBeNull()
  },
}

export const MarkAllRead: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('button', { name: 'Mark all read' }))
    // Zero unread removes both the link and the badge.
    await waitFor(() => expect(body.queryByRole('button', { name: 'Mark all read' })).toBeNull())
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Notifications' })).toBeNull())
  },
}
