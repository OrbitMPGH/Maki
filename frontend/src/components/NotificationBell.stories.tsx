import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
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
    await expect(await body.findByRole('button', { name: 'Show all' })).toBeVisible()
  },
}

// An unlock carries its badge the way a chapter row carries its cover; a row without one keeps the trophy.
export const AchievementBadge: Story = {
  beforeEach: withInbox(
    inboxItems.map((i) =>
      i.type === 'achievementUnlocked' ? { ...i, badge: { icon: 'owl', tier: 3 } } : i,
    ),
  ),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Notifications' }))
    const body = within(canvasElement.ownerDocument.body)
    const title = await body.findByText('Achievement unlocked: Night Owl')
    const row = title.closest('.inbox-row') as HTMLElement
    await expect(row.querySelector('.mantine-ThemeIcon-root')).not.toBeNull()
  },
}

const openBell = async ({ canvas, canvasElement, userEvent }: Parameters<NonNullable<Story['play']>>[0]) => {
  await userEvent.click(await canvas.findByRole('button', { name: /^Notifications/ }))
  return within(canvasElement.ownerDocument.body)
}

export const Chips: Story = {
  beforeEach: withInbox(newsItems),
  play: async (context) => {
    const body = await openBell(context)
    const chips = within(await body.findByRole('group', { name: 'Filter notifications' }))
    await expect(chips.getAllByRole('button').map((chip) => chip.textContent)).toEqual(['All', 'To read3', 'Library5', 'Server1'])
    await context.userEvent.click(chips.getByRole('button', { name: /^To read/ }))
    await waitFor(() => expect(body.queryByText('Backup taken')).toBeNull())
    await expect(body.getAllByRole('link', { name: /^Read / })).toHaveLength(3)
  },
}

/** Filters with nothing in them aren't there. */
export const OnlyServerNews: Story = {
  beforeEach: withInbox(newsItems.filter((i) => i.type === 'backupFinished')),
  play: async (context) => {
    const body = await openBell(context)
    const chips = within(await body.findByRole('group', { name: 'Filter notifications' }))
    await expect(chips.getAllByRole('button').map((chip) => chip.textContent)).toEqual(['All', 'Server1'])
  },
}

export const NothingToFilter: Story = {
  beforeEach: withInbox(newsItems.filter((i) => i.type === 'achievementUnlocked')),
  play: async (context) => {
    const body = await openBell(context)
    await expect(await body.findByText('Achievement unlocked')).toBeVisible()
    await expect(body.queryByRole('group', { name: 'Filter notifications' })).toBeNull()
  },
}

/** The only chapter to read was read in another tab: its filter goes, and the bell shows everything. */
export const ReadMeanwhile: Story = {
  beforeEach: layerHandlers(() => {
    const [first, ...others] = newsItems.filter((i) => i.id === 220 || i.readChapterId == null)
    let asked = 0
    return [
      http.get(api('/inbox'), () =>
        HttpResponse.json({
          items: [{ ...first, readChapterId: asked++ === 0 ? first.readChapterId : null, read: asked > 1 }, ...others],
          unread: 3,
          nextCursor: null,
        }),
      ),
      ...inboxHandlers(newsItems),
    ]
  }),
  play: async (context) => {
    const body = await openBell(context)
    await context.userEvent.click(await body.findByRole('button', { name: /^To read/ }))
    await waitFor(() => expect(body.queryByText('Backup taken')).toBeNull())
    // Closed and opened again, which asks again.
    await context.userEvent.click(context.canvas.getByRole('button', { name: /^Notifications/ }))
    await waitFor(() => expect(body.queryByRole('group', { name: 'Filter notifications' })).toBeNull())
    await context.userEvent.click(context.canvas.getByRole('button', { name: /^Notifications/ }))
    await expect(await body.findByText('Backup taken')).toBeVisible()
    await expect(body.queryByRole('link', { name: /^Read / })).toBeNull()
    await expect(body.queryByRole('button', { name: /^To read/ })).toBeNull()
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
