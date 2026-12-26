import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fireEvent, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { inboxHandlers, inboxItems, longInbox, readerInboxItems } from '../../.storybook/mocks/shell/inbox'
import type { InboxItem } from '../api/inbox'
import NotificationsPage from './NotificationsPage'

// The mutations in these stories change what the next GET returns, so each run builds its own inbox.
const withInbox = (items: InboxItem[], options?: { pageSize?: number }) =>
  layerHandlers(() => inboxHandlers(items, options))

const meta = {
  component: NotificationsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { path: '/notifications', initialEntries: ['/notifications'] } },
  beforeEach: withInbox(inboxItems),
} satisfies Meta<typeof NotificationsPage>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('New chapters: Lanterns Over Kasumi')).toBeVisible()
    await expect(await canvas.findByText('Download failed: Iron Petal Academy')).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Today' })).toBeVisible()
    await expect(await canvas.findByText('Happened 3 times')).toBeInTheDocument()
  },
}

export const LoadMore: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await expect(canvas.queryByText('Import list finished')).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Load more' }))
    await expect(await canvas.findByText('Import list finished')).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Load more' })).toBeNull())
  },
}

export const UnreadOnly: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('You reached level 12')
    await userEvent.click(await canvas.findByRole('switch', { name: 'Unread only' }))
    // The new filter is a new query, so the list is a skeleton for a moment before the unread rows arrive.
    await expect(await canvas.findByText('Download failed: Iron Petal Academy')).toBeVisible()
    await expect(canvas.queryByText('You reached level 12')).toBeNull()
  },
}

export const DownloadsFilter: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await userEvent.click(await canvas.findByRole('tab', { name: 'Downloads' }))
    await waitFor(() => expect(canvas.queryByText('New chapters: Lanterns Over Kasumi')).toBeNull())
    await expect(await canvas.findByText('Download failed: Iron Petal Academy')).toBeVisible()
    await expect(await canvas.findByText('Downloaded: Summer at Shiokaze Station')).toBeVisible()
    await expect(canvas.queryByText('New chapters: Lanterns Over Kasumi')).toBeNull()
  },
}

export const FilterWithNoMatches: Story = {
  beforeEach: withInbox(inboxItems.slice(0, 3)),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await userEvent.click(await canvas.findByRole('tab', { name: 'Requests' }))
    await expect(await canvas.findByText('Nothing matches')).toBeVisible()
  },
}

// A category only narrows the pages already loaded, so with more to fetch the empty state says so.
export const OlderMayMatch: Story = {
  beforeEach: withInbox([...inboxItems.slice(0, 3), ...inboxItems.filter((i) => i.type === 'requestSubmitted')], {
    pageSize: 3,
  }),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await userEvent.click(await canvas.findByRole('tab', { name: 'Requests' }))
    await expect(await canvas.findByText('None in the latest notifications')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Load more' }))
    await expect(await canvas.findByText('New request from Rin')).toBeVisible()
  },
}

export const Empty: Story = {
  beforeEach: withInbox([]),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No notifications yet')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Mark all read' })).toBeDisabled())
  },
}

export const AllRead: Story = {
  beforeEach: withInbox(inboxItems.map((i) => ({ ...i, read: true }))),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Mark all read' })).toBeDisabled())
    await userEvent.click(await canvas.findByRole('switch', { name: 'Unread only' }))
    await expect(await canvas.findByText('Nothing matches')).toBeVisible()
  },
}

export const LongBacklog: Story = {
  beforeEach: withInbox(longInbox, { pageSize: 25 }),
}

export const LongText: Story = {
  beforeEach: withInbox([
    {
      ...inboxItems[0],
      title: 'New chapters: Grave Robber of the Seventh Hall and the Lanterns Over Kasumi crossover special edition volume',
      body: 'Chapters 142, 143, 144, 145, 146 and 147 are available from three sources, and two of them replaced files that were already downloaded in a lower quality tier.',
    },
    { ...inboxItems[1], coverUrl: null },
    { ...inboxItems[2], url: null },
  ]),
}

export const Loading: Story = {
  beforeEach: layerHandlers(() => [http.get(api('/inbox'), () => neverResolve())]),
}

export const LoadError: Story = {
  beforeEach: layerHandlers(() => [http.get(api('/inbox'), () => failWith(500))]),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load your notifications")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const Reader: Story = {
  parameters: { auth: 'reader' },
  beforeEach: withInbox(readerInboxItems),
  play: async ({ canvas }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await expect(await canvas.findByRole('tab', { name: 'Downloads' })).toBeVisible()
    await expect(canvas.queryByRole('tab', { name: 'System' })).toBeNull()
  },
}

export const MarkAllRead: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    const button = await canvas.findByRole('button', { name: 'Mark all read' })
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Mark all read' })).toBeDisabled())
  },
}

export const DismissOne: Story = {
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    const [first] = await canvas.findAllByRole('button', { name: 'Dismiss notification' })
    await userEvent.click(first)
    await waitFor(() => expect(canvas.queryByText('New chapters: Lanterns Over Kasumi')).toBeNull())
    await expect(await canvas.findByText('Downloaded: Summer at Shiokaze Station')).toBeVisible()
  },
}

/** Two dismissed in a row share one toast, and its Undo brings back both. */
export const DismissTwoAndUndo: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    for (const title of ['New chapters: Lanterns Over Kasumi', 'Downloaded: Summer at Shiokaze Station']) {
      const row = (await canvas.findByText(title)).closest<HTMLElement>('.inbox-record')!
      await userEvent.click(within(row).getByRole('button', { name: 'Dismiss notification' }))
      await waitFor(() => expect(canvas.queryByText(title)).toBeNull())
    }
    await expect(await page.findByText('2 notifications removed')).toBeVisible()
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await expect(await canvas.findByText('New chapters: Lanterns Over Kasumi')).toBeVisible()
    await expect(await canvas.findByText('Downloaded: Summer at Shiokaze Station')).toBeVisible()
    await waitFor(() => expect(page.queryByRole('button', { name: 'Undo' })).toBeNull())
  },
}

export const ClearAll: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    await userEvent.click(await canvas.findByRole('button', { name: 'Clear all' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', {
      name: 'Clear all notifications?',
    })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Clear all' }))
    await expect(await canvas.findByText('No notifications yet')).toBeVisible()
  },
}

const phone = { viewport: { value: 'mobile2', isRotated: false } }

/** On a phone Unread is a filter of its own, on top of a category. */
export const PhoneFilters: Story = {
  globals: phone,
  play: async ({ canvas, userEvent }) => {
    await canvas.findByText('New chapters: Lanterns Over Kasumi')
    const chips = within(await canvas.findByRole('group', { name: 'Filter notifications' }))
    await expect(chips.getByRole('button', { name: 'All' })).toHaveAttribute('aria-pressed', 'true')
    await userEvent.click(chips.getByRole('button', { name: 'Progress' }))
    await waitFor(() => expect(canvas.queryByText('New chapters: Lanterns Over Kasumi')).toBeNull())
    await expect(await canvas.findByText('You reached level 12')).toBeVisible()
    await userEvent.click(chips.getByRole('button', { name: /^Unread/ }))
    await waitFor(() => expect(canvas.queryByText('You reached level 12')).toBeNull())
    await expect(await canvas.findByText('Achievement unlocked: Night Owl')).toBeVisible()
    await userEvent.click(chips.getByRole('button', { name: 'All' }))
    await expect(await canvas.findByText('New chapters: Lanterns Over Kasumi')).toBeVisible()
    await expect(chips.getByRole('button', { name: /^Unread/ })).toHaveAttribute('aria-pressed', 'false')
  },
}

/** Dismissing through the row's menu. The last one of a day takes its heading along, and Undo brings both back. */
export const PhoneDismissLastOfADay: Story = {
  globals: phone,
  beforeEach: withInbox([...inboxItems.slice(0, 2), ...inboxItems.filter((i) => i.id === 110)]),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    const title = `${inboxItems.find((i) => i.id === 110)!.title}`
    await canvas.findByText(title)
    await expect(canvas.getAllByRole('heading', { level: 2 })).toHaveLength(2)
    await expect(canvas.queryByRole('button', { name: 'Dismiss notification' })).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: `More actions for ${title}` }))
    await userEvent.click(await page.findByRole('menuitem', { name: 'Dismiss' }))
    await waitFor(() => expect(canvas.queryByText(title)).toBeNull())
    await waitFor(() => expect(canvas.getAllByRole('heading', { level: 2 })).toHaveLength(1))
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await expect(await canvas.findByText(title)).toBeVisible()
    await expect(canvas.getAllByRole('heading', { level: 2 })).toHaveLength(2)
  },
}

/** The same with a finger: past 40% of the row it goes, short of that it comes back. */
export const PhoneSwipe: Story = {
  globals: phone,
  play: async ({ canvas }) => {
    const title = 'New chapters: Lanterns Over Kasumi'
    const row = (await canvas.findByText(title)).closest<HTMLElement>('.inbox-record')!
    row.setPointerCapture = () => {}
    const box = row.getBoundingClientRect()
    const y = box.top + box.height / 2
    const swipe = async (distance: number) => {
      const at = (type: string, x: number) =>
        fireEvent(row, new PointerEvent(type, { pointerType: 'touch', isPrimary: true, pointerId: 7, bubbles: true, clientX: x, clientY: y }))
      const from = box.right - 40
      await at('pointerdown', from)
      await at('pointermove', from - 14)
      await at('pointermove', from - distance)
      // Held still before it lets go, so this is a drag and not a flick.
      await new Promise((resolve) => setTimeout(resolve, 150))
      await at('pointermove', from - distance)
      await at('pointerup', from - distance)
    }
    await swipe(80)
    await waitFor(() => expect(row).not.toHaveAttribute('data-swiping'))
    await expect(canvas.getByText(title)).toBeVisible()
    await swipe(box.width * 0.6)
    await waitFor(() => expect(canvas.queryByText(title)).toBeNull())
  },
}
