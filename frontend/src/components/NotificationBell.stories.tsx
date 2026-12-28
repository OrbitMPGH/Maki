import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { failedCause, needsYouWith, otherKinds, retryFailed } from '../../.storybook/mocks/operations/needsYou'
import { inboxHandlers, inboxItems, longInbox, newsItems, toRead } from '../../.storybook/mocks/shell/inbox'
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
    const row = title.closest('.bell-event') as HTMLElement
    await expect(row.querySelector('.mantine-ThemeIcon-root')).not.toBeNull()
  },
}

const openBell = async ({ canvas, canvasElement, userEvent }: Parameters<NonNullable<Story['play']>>[0]) => {
  await userEvent.click(await canvas.findByRole('button', { name: /^Notifications/ }))
  return within(canvasElement.ownerDocument.body)
}

const failed = failedCause('notDelivered', 'error.download.noPages', 'mangadex', [retryFailed('error.download.noPages', 'mangadex')])
const signedOut = otherKinds.find((entry) => entry.kind === 'tracker-signed-out')!
const requests = otherKinds.find((entry) => entry.kind === 'series-request')!
const folder = otherKinds.find((entry) => entry.kind === 'folder-offline')!

/** What waits for you, then the chapters that arrived, then the rest. A stuck download stands under the download icon. */
export const ThreeGroups: Story = {
  beforeEach: withInbox(newsItems, needsYouWith([folder, failed, signedOut, requests])),
  play: async (context) => {
    const body = await openBell(context)
    const needs = within(await body.findByRole('region', { name: 'Needs you' }))
    await expect(needs.getAllByRole('listitem')).toHaveLength(2)
    const chapters = within(body.getByRole('region', { name: 'New to read' }))
    await expect(chapters.getAllByRole('link', { name: /^Read / })).toHaveLength(2)
    await expect(chapters.getByRole('link', { name: 'Read Lanterns Over Kasumi, Ch.141' })).toHaveAttribute('href', '/read/4201')
    const rest = within(body.getByRole('region', { name: 'Also happened' }))
    await expect(rest.getByText('Achievement unlocked')).toBeVisible()
    await expect(rest.getAllByText(/^Went from /)).toHaveLength(2)
    await expect(body.queryByText('Chapter 89: The source answered 403.')).toBeNull()
  },
}

/** Nobody else shows this person a failed download, so the bell does. */
export const ReaderHearsOfAFailure: Story = {
  parameters: { auth: 'reader' },
  beforeEach: withInbox(newsItems.filter((i) => i.type === 'downloadFailed')),
  play: async (context) => {
    const body = await openBell(context)
    await expect(await body.findByText('Chapter 89: The source answered 403.')).toBeVisible()
    await expect(body.queryByRole('region', { name: 'New to read' })).toBeNull()
    await expect(body.queryByRole('region', { name: 'Needs you' })).toBeNull()
  },
}

/** What is stuck couldn't be asked for: the panel says so instead of "Nothing new here". */
export const NeedsYouFails: Story = {
  beforeEach: withInbox([], [
    http.get(api('/inbox/to-read'), () => HttpResponse.json({ items: [], total: 0 })),
    http.get(api('/needs-you'), () => new HttpResponse(null, { status: 500 })),
  ]),
  play: async (context) => {
    const body = await openBell(context)
    await expect(await body.findByText("Couldn't load what needs you")).toBeVisible()
    await expect(body.queryByText('Nothing new here')).toBeNull()
  },
}

const read = fn()

/** More than five series: the last place leads to the page. A cover marks its own messages read. */
export const ManyToRead: Story = {
  beforeEach: (context) => {
    read.mockClear()
    withInbox([], [
      http.get(api('/inbox/to-read'), () =>
        HttpResponse.json({ items: [toRead(1, 1, [31]), toRead(5, 4, [30, 28]), toRead(3, 9), toRead(9, 1), toRead(2, 1)], total: 8 }),
      ),
      http.post(api('/inbox/:id/read'), ({ params }) => {
        read(Number(params.id))
        return new HttpResponse(null, { status: 204 })
      }),
    ])(context)
  },
  play: async (context) => {
    const body = await openBell(context)
    const chapters = within(await body.findByRole('region', { name: 'New to read' }))
    await expect(chapters.getAllByRole('link', { name: /^Read / })).toHaveLength(4)
    await expect(chapters.getByRole('link', { name: '+4 more' })).toHaveAttribute('href', '/notifications?show=to-read')
    await context.userEvent.click(chapters.getByRole('link', { name: /, 4 new$/ }))
    await waitFor(() => expect(read.mock.calls.map(([id]) => id as number)).toEqual([30, 28]))
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Notifications' })).toBeNull())
  },
}

export const OnAPhone: Story = {
  ...ThreeGroups,
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  decorators: [
    (Story) => (
      <div style={{ width: 'calc(100vw - 32px)', display: 'flex', justifyContent: 'flex-end' }}>
        <Story />
      </div>
    ),
  ],
}

export const ToReadFailed: Story = {
  beforeEach: withInbox(newsItems, [http.get(api('/inbox/to-read'), () => failWith(500))]),
  play: async (context) => {
    const body = await openBell(context)
    await expect(await body.findByText("Couldn't load what is new to read", {}, { timeout: 5000 })).toBeVisible()
    await expect(body.getByRole('region', { name: 'Also happened' })).toBeVisible()
  },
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
  },
}
