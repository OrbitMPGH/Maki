import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { getFail, getHang } from '../../.storybook/mocks/api'
import { inboxHandlers, inboxItems, longInbox, readerInboxItems } from '../../.storybook/mocks/shell/inbox'
import { clickBtn, clickRole, isDisabled, isEnabled, noRole, noText, openDialog, route, seeRole, seeText } from '../../.storybook/storyHelpers'
import type { InboxItem } from '../api/inbox'
import NotificationsPage from './NotificationsPage'

const FIRST = 'New chapters: Lanterns Over Kasumi'
const withInbox = (items: InboxItem[], options?: { pageSize?: number }) => layerHandlers(() => inboxHandlers(items, options))
const inbox = (items: InboxItem[], play?: Story['play'], options?: { pageSize?: number }, parameters?: Story['parameters']): Story => ({
  ...(parameters ? { parameters } : {}),
  beforeEach: withInbox(items, options),
  ...(play ? { play } : {}),
})

const meta = {
  component: NotificationsPage, tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/notifications', ['/notifications']) },
  beforeEach: withInbox(inboxItems),
} satisfies Meta<typeof NotificationsPage>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, FIRST, 'Download failed: Iron Petal Academy')
    await seeRole(canvas, 'heading', 'Today')
    await expect(await canvas.findByText('Happened 3 times')).toBeInTheDocument()
  },
}
export const LoadMore: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText(FIRST)
    await noText(canvas, 'Import list finished')
    await clickBtn(canvas, userEvent, 'Load more')
    await seeText(canvas, 'Import list finished')
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Load more' })).toBeNull())
  },
}
export const UnreadOnly: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('You reached level 12')
    await clickRole(canvas, userEvent, 'switch', 'Unread only')
    await seeText(canvas, 'Download failed: Iron Petal Academy')
    await noText(canvas, 'You reached level 12')
  },
}
export const DownloadsFilter: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText(FIRST)
    await clickRole(canvas, userEvent, 'tab', 'Downloads')
    await waitFor(() => expect(canvas.queryByText(FIRST)).toBeNull())
    await seeText(canvas, 'Download failed: Iron Petal Academy', 'Downloaded: Summer at Shiokaze Station')
    await noText(canvas, FIRST)
  },
}
export const FilterWithNoMatches = inbox(inboxItems.slice(0, 3), async ({ canvas, userEvent }) => {
  await canvas.findByText(FIRST)
  await clickRole(canvas, userEvent, 'tab', 'Requests')
  await seeText(canvas, 'Nothing matches')
})
export const OlderMayMatch = inbox(
  [...inboxItems.slice(0, 3), ...inboxItems.filter((i) => i.type === 'requestSubmitted')],
  async ({ canvas, userEvent }) => {
    await canvas.findByText(FIRST)
    await clickRole(canvas, userEvent, 'tab', 'Requests')
    await seeText(canvas, 'None in the latest notifications')
    await clickBtn(canvas, userEvent, 'Load more')
    await seeText(canvas, 'New request from Rin')
  },
  { pageSize: 3 },
)
export const Empty = inbox([], async ({ canvas }) => {
  await seeText(canvas, 'No notifications yet')
  await isDisabled(canvas, 'button', 'Mark all read')
})
export const AllRead = inbox(inboxItems.map((i) => ({ ...i, read: true })), async ({ canvas, userEvent }) => {
  await canvas.findByText(FIRST)
  await isDisabled(canvas, 'button', 'Mark all read')
  await clickRole(canvas, userEvent, 'switch', 'Unread only')
  await seeText(canvas, 'Nothing matches')
})
export const LongBacklog = inbox(longInbox, undefined, { pageSize: 25 })
export const LongText = inbox([
  {
    ...inboxItems[0],
    title: 'New chapters: Grave Robber of the Seventh Hall and the Lanterns Over Kasumi crossover special edition volume',
    body: 'Chapters 142, 143, 144, 145, 146 and 147 are available from three sources, and two of them replaced files that were already downloaded in a lower quality tier.',
  },
  { ...inboxItems[1], coverUrl: null },
  { ...inboxItems[2], url: null },
])
export const Loading: Story = { beforeEach: layerHandlers(() => [getHang('/inbox')]) }
export const LoadError: Story = {
  beforeEach: layerHandlers(() => [getFail('/inbox', 500)]),
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load your notifications"); await seeRole(canvas, 'button', 'Retry') },
}
export const Reader = inbox(readerInboxItems, async ({ canvas }) => {
  await canvas.findByText(FIRST)
  await seeRole(canvas, 'tab', 'Downloads')
  await noRole(canvas, 'tab', 'System')
}, undefined, { auth: 'reader' })
export const MarkAllRead: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText(FIRST)
    const button = await canvas.findByRole('button', { name: 'Mark all read' })
    await isEnabled(canvas, 'button', 'Mark all read')
    await userEvent.click(button)
    await isDisabled(canvas, 'button', 'Mark all read')
  },
}
export const DismissOne: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText(FIRST)
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Dismiss notification' }))[0])
    await waitFor(() => expect(canvas.queryByText(FIRST)).toBeNull())
    await seeText(canvas, 'Downloaded: Summer at Shiokaze Station')
  },
}
export const ClearAll: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText(FIRST)
    await clickBtn(await openDialog(canvas, userEvent, 'Clear all', 'Clear all notifications?', canvasElement), userEvent, 'Clear all')
    await seeText(canvas, 'No notifications yet')
  },
}
