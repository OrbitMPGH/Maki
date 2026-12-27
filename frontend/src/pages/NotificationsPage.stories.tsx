import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fireEvent, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { useLocation } from 'react-router-dom'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { api, daysAgo, failWith, neverResolve } from '../../.storybook/mocks/api'
import { inboxHandlers, inboxItems, longInbox, newsItems, readerInboxItems, statusChange } from '../../.storybook/mocks/shell/inbox'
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

/** The series first, one filled Read, and three status changes behind one line. */
export const News: Story = {
  beforeEach: withInbox(newsItems),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'Read Lanterns Over Kasumi' })).toHaveAttribute('data-variant', 'filled')
    await expect(canvas.getByRole('link', { name: 'Read Summer at Shiokaze Station' })).toHaveAttribute('data-variant', 'default')
    await expect(canvas.getByText('Chapter 142 is ready to read')).toBeVisible()
    await expect(canvas.getByRole('button', { name: /3 series changed status/ })).toHaveAttribute('aria-expanded', 'false')
    // One on its own stands as itself.
    await expect(canvas.getByText('Clockwork Tea House')).toBeVisible()
    await expect(canvas.queryByText('Ashen Crown Regression')).toBeNull()
  },
}

const markedRead: number[] = []

function LocationProbe() {
  const { pathname, search } = useLocation()
  return (
    <output data-testid="location" hidden>
      {pathname + search}
    </output>
  )
}

export const ReadTheSecondRow: Story = {
  parameters: { router: { path: '*', initialEntries: ['/notifications'] } },
  decorators: [
    (Story) => (
      <>
        <LocationProbe />
        <Story />
      </>
    ),
  ],
  beforeEach: layerHandlers(() => {
    markedRead.length = 0
    return [
      http.post(api('/inbox/:id/read'), ({ params }) => {
        markedRead.push(Number(params.id))
        // Nothing returned: the inbox's own handler answers.
      }),
      ...inboxHandlers(newsItems),
    ]
  }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('link', { name: 'Read Summer at Shiokaze Station' }))
    await expect(canvas.getByTestId('location')).toHaveTextContent('/read/4310')
    await waitFor(() => expect(markedRead).toEqual([219]))
    const row = (name: string) => canvas.getByText(name).closest('.inbox-record')
    await waitFor(() => expect(row('Summer at Shiokaze Station')).toHaveAttribute('data-read', 'true'))
    await expect(row('Lanterns Over Kasumi')).toHaveAttribute('data-read', 'false')
  },
}

/** Where the bell's "Show all" leads with its own To read on. */
export const ToRead: Story = {
  parameters: { router: { path: '/notifications', initialEntries: ['/notifications?show=to-read'] } },
  beforeEach: withInbox(newsItems),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('tab', { name: /^To read\s*3$/ })).toHaveAttribute('aria-selected', 'true')
    await expect(await canvas.findAllByRole('link', { name: /^Read / })).toHaveLength(3)
    await expect(canvas.queryByText('Backup taken')).toBeNull()
    await userEvent.click(canvas.getByRole('tab', { name: 'All' }))
    await expect(await canvas.findByText('Backup taken')).toBeVisible()
  },
}

export const FoldOpen: Story = {
  beforeEach: withInbox(newsItems),
  play: async ({ canvas, userEvent }) => {
    const fold = await canvas.findByRole('button', { name: /3 series changed status/ })
    await userEvent.click(fold)
    await expect(fold).toHaveAttribute('aria-expanded', 'true')
    await expect(await canvas.findByText('Ashen Crown Regression')).toBeVisible()
    // Opening is not reading.
    await expect(canvas.getByRole('button', { name: /^Unread.*3 series changed status/ })).toBeVisible()
    await userEvent.click(fold)
    await waitFor(() => expect(canvas.queryByText('Ashen Crown Regression')).toBeNull())
  },
}

export const FoldRightToLeft: Story = {
  beforeEach: (context) => {
    withInbox(newsItems)(context)
    document.documentElement.dir = 'rtl'
    return () => {
      document.documentElement.removeAttribute('dir')
    }
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /3 series changed status/ }))
    await expect(await canvas.findByText('Ashen Crown Regression')).toBeVisible()
  },
}

/** A fold goes as one and comes back as one. */
export const FoldDismissAndUndo: Story = {
  beforeEach: withInbox(newsItems),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    await canvas.findByRole('button', { name: /3 series changed status/ })
    await userEvent.click(canvas.getByRole('button', { name: 'Dismiss 3 notifications' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: /series changed status/ })).toBeNull())
    await expect(await page.findByText('3 notifications removed')).toBeVisible()
    await userEvent.click(await page.findByRole('button', { name: 'Undo' }))
    await expect(await canvas.findByRole('button', { name: /3 series changed status/ })).toBeVisible()
  },
}

const longRun = [2, 4, 6, 7, 8, 10].map((seriesId, n) => statusChange(300 - n, seriesId, daysAgo(1), 'ongoing', 'completed', true))

/** An open fold stays open when the next page adds to it. */
export const FoldGrowsWithTheNextPage: Story = {
  beforeEach: withInbox(longRun, { pageSize: 4 }),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /4 series changed status/ }))
    await expect(await canvas.findByText('Ashen Crown Regression')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Load more' }))
    const fold = await canvas.findByRole('button', { name: /6 series changed status/ })
    await expect(fold).toHaveAttribute('aria-expanded', 'true')
    await expect(await canvas.findByText('Bluefin Boys')).toBeVisible()
  },
}

/** Two rows in sight don't close into a fold when the next page brings the third. */
export const LooseRowsStayOpenWhenTheyFold: Story = {
  beforeEach: withInbox(longRun, { pageSize: 2 }),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Paper Moon Detective')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Load more' }))
    await expect(await canvas.findByRole('button', { name: /4 series changed status/ })).toHaveAttribute('aria-expanded', 'true')
  },
}

const phone = { viewport: { value: 'mobile2', isRotated: false } }

export const PhoneNews: Story = {
  globals: phone,
  beforeEach: withInbox(newsItems),
  play: async ({ canvas, userEvent }) => {
    const read = await canvas.findByRole('link', { name: 'Read Lanterns Over Kasumi' })
    await expect(read.getBoundingClientRect().height).toBe(44)
    const chips = within(await canvas.findByRole('group', { name: 'Filter notifications' }))
    await expect(chips.getAllByRole('button').slice(0, 3).map((chip) => chip.textContent)).toEqual(['All', 'Unread5', 'To read3'])
    await userEvent.click(canvas.getByRole('button', { name: /3 series changed status/ }))
    await expect(await canvas.findByText('Ashen Crown Regression')).toBeVisible()
  },
}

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
