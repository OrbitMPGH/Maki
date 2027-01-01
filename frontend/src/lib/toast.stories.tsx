import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button, Group } from '@mantine/core'
import { expect, fn, userEvent, waitFor, within } from 'storybook/test'
import { cover } from '../../.storybook/mocks/api'
import { IconBookmark, IconThumbDown, IconThumbUp } from './icons'
import { notifications } from './toast'
import { setA11yPref, toastDuration } from './a11yPrefs'

/** Every toast in the app goes through lib/toast: Sonner's behaviour, Mantine's Notification look. */
const meta: Meta = {
  title: 'Lib/Toasts',
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  render: () => (
    <Group gap="xs">
      <Button variant="default" onClick={() => notifications.show({ message: 'Saved', color: 'var(--ok)' })}>
        Success
      </Button>
      <Button
        variant="default"
        onClick={() => notifications.show({ message: 'Could not reach the server.', color: 'var(--danger)' })}
      >
        Error
      </Button>
      <Button
        variant="default"
        onClick={() => notifications.show({ message: 'MangaDex is rate limiting requests.', color: 'var(--warn)' })}
      >
        Warning
      </Button>
      <Button variant="default" onClick={() => notifications.show({ message: 'Library scan started.' })}>
        Info
      </Button>
    </Group>
  ),
}

export default meta
type Story = StoryObj

const body = () => within(document.body)

export const Tones: Story = {
  play: async ({ canvas }) => {
    for (const name of ['Success', 'Error', 'Warning', 'Info']) {
      await userEvent.click(await canvas.findByRole('button', { name }))
    }
    await body().findByText('Library scan started.')
    await waitFor(() => expect(document.querySelectorAll('.maki-toast')).toHaveLength(4))
    // Sonner's list is the live region; only the error interrupts.
    await waitFor(() => expect(body().getAllByRole('alert')).toHaveLength(1))
  },
}

export const WithTitle: Story = {
  play: async () => {
    notifications.show({
      title: 'First chapter ready',
      message: 'Chapter 1 of Kitchen Witch Diaries is ready to read.',
      color: 'var(--ok)',
      autoClose: false,
    })
    await body().findByText('First chapter ready')
  },
}

const read = fn()

/** News of a series: Read goes to the chapter, and the toast is there as long as one with Undo. */
export const SeriesNews: Story = {
  beforeEach: () => {
    read.mockClear()
  },
  play: async () => {
    notifications.news({
      id: 'news',
      title: 'Iron Petal Academy',
      news: 'Chapter 90 is ready to read',
      cover: cover(3),
      read: { label: 'Iron Petal Academy', chapterId: 1132, onClick: () => read() },
    })
    await body().findByText('Chapter 90 is ready to read')
    await userEvent.click(body().getByRole('button', { name: 'Read Iron Petal Academy' }))
    await expect(read).toHaveBeenCalledOnce()
    await waitFor(() => expect(body().queryByText('Chapter 90 is ready to read')).toBeNull())
  },
}

export const SeriesNewsWithoutAChapter: Story = {
  play: async () => {
    notifications.news({
      id: 'news',
      title: 'Iron Petal Academy',
      news: 'Chapter 89: The source answered 403.',
      cover: cover(3),
      color: 'var(--danger)',
    })
    const toast = await body().findByRole('alert')
    await expect(within(toast).getAllByRole('button')).toHaveLength(1)
  },
}

const undone = fn()

const dismissed = (name: string, id: number, onUndo: () => unknown = () => undone(name)) =>
  notifications.undo({
    name,
    cover: cover(id),
    did: 'Dismissed for 30 days',
    join: { action: 'story-dismiss', did: (count) => `${count} dismissed for 30 days` },
    onUndo,
  })

export const UndoOne: Story = {
  beforeEach: () => {
    undone.mockClear()
  },
  play: async () => {
    dismissed('Pick Me Up', 1)
    await body().findByText('Pick Me Up', { selector: '.maki-undo-title' })
    await userEvent.click(await body().findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(undone).toHaveBeenCalledOnce())
    await waitFor(() => expect(body().queryByRole('button', { name: 'Undo' })).toBeNull())
  },
}

/** The same action again joins the open toast, and Undo takes them back newest first. */
export const UndoThree: Story = {
  beforeEach: () => {
    undone.mockClear()
  },
  play: async () => {
    dismissed('Pick Me Up', 1)
    dismissed('Iron Petal Academy', 3)
    dismissed('Clockwork Tea House', 7)
    await body().findByText('3 dismissed for 30 days')
    await expect(await body().findByText('Pick Me Up and 2 more')).toBeVisible()
    await waitFor(() => expect(body().getAllByRole('button', { name: 'Undo' })).toHaveLength(1))
    await userEvent.click(body().getByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(undone.mock.calls.flat()).toEqual(['Clockwork Tea House', 'Iron Petal Academy', 'Pick Me Up']))
  },
}

const answered = fn()

export const UndoWithOtherAnswers: Story = {
  beforeEach: () => {
    answered.mockClear()
  },
  play: async () => {
    notifications.undo({
      name: 'Lanterns Over Kasumi',
      cover: cover(1),
      did: 'Marked as seen',
      onUndo: undone,
      also: [
        { label: 'Liked it', icon: IconThumbUp, onClick: () => answered('liked') },
        { label: 'Disliked it', icon: IconThumbDown, onClick: () => answered('disliked') },
      ],
    })
    await body().findByRole('button', { name: 'Disliked it' })
    await userEvent.click(await body().findByRole('button', { name: 'Liked it' }))
    await waitFor(() => expect(answered).toHaveBeenCalledWith('liked'))
    await waitFor(() => expect(body().queryByRole('button', { name: 'Undo' })).toBeNull())
  },
}

/** Two came back, one did not: the toast stays for that one, with no time limit. */
export const UndoPartlyFails: Story = {
  play: async () => {
    let reachable = false
    dismissed('Pick Me Up', 1)
    dismissed('Iron Petal Academy', 3, () => {
      if (!reachable) throw new Error('Could not reach the server.')
    })
    dismissed('Clockwork Tea House', 7)
    await userEvent.click(await body().findByRole('button', { name: 'Undo' }))
    await body().findByText('2 came back, 1 did not')
    await expect(await body().findByText('Iron Petal Academy: Could not reach the server.')).toBeVisible()
    reachable = true
    await userEvent.click(await body().findByRole('button', { name: 'Try again' }))
    await waitFor(() => expect(body().queryByRole('button', { name: 'Try again' })).toBeNull())
  },
}

export const UndoWithoutCover: Story = {
  play: async () => {
    notifications.undo({ name: 'Ongoing and behind', icon: IconBookmark, did: 'Saved filter deleted', onUndo: undone })
    await body().findByText('Saved filter deleted')
    await expect(document.querySelector('.maki-undo-icon svg')).toBeVisible()
  },
}

/** Longer words, on a title that needs both its lines. */
export const UndoGerman: Story = {
  globals: { locale: 'de' },
  play: async () => {
    notifications.undo({
      name: 'Die unglaublich lange Geschichte vom Grabräuber der siebten Halle und seinen Laternen',
      cover: cover(1),
      did: 'Aus der Warteschlange entfernt, bis du wieder weiterliest',
      onUndo: undone,
    })
    await expect(await body().findByRole('button', { name: 'Rückgängig' })).toBeVisible()
  },
}

export const UndoRightToLeft: Story = {
  beforeEach: () => {
    document.documentElement.dir = 'rtl'
    return () => {
      document.documentElement.removeAttribute('dir')
    }
  },
  play: async () => {
    dismissed('Pick Me Up', 1)
    dismissed('Iron Petal Academy', 3)
    dismissed('Clockwork Tea House', 7)
    await body().findByText('3 dismissed for 30 days')
  },
}

/** A loading toast updated in place by id, as the metadata download and long jobs do. */
export const LoadingThenDone: Story = {
  play: async () => {
    notifications.show({ id: 'job', loading: true, autoClose: false, message: 'Rebuilding missing images…' })
    await body().findByText('Rebuilding missing images…')
    notifications.update({ id: 'job', color: 'var(--ok)', message: 'Rebuilt 12 images.' })
    await body().findByText('Rebuilt 12 images.')
    await waitFor(() => expect(body().queryByText('Rebuilding missing images…')).toBeNull())
  },
}

export const ClosedByButton: Story = {
  play: async () => {
    let closed = false
    notifications.show({ message: 'Close me', autoClose: false, onClose: () => { closed = true } })
    const toast = (await body().findByText('Close me')).closest<HTMLElement>('.maki-toast')!
    await userEvent.click(within(toast).getByRole('button'))
    await waitFor(() => expect(body().queryByText('Close me')).toBeNull())
    await waitFor(() => expect(closed).toBe(true))
  },
}

/** Settings > Accessibility > Notification timing "Until dismissed": a timed toast stays. */
export const UntilDismissed: Story = {
  beforeEach: () => setA11yPref('toastTiming', 'persist'),
  play: async () => {
    notifications.show({ message: 'Copied link.', color: 'var(--ok)', autoClose: 100 })
    await body().findByText('Copied link.')
    await new Promise((resolve) => setTimeout(resolve, 300))
    await expect(body().getByText('Copied link.')).toBeInTheDocument()
  },
}

/** Longer stretches every toast, an Undo toast's 30-second minimum included. */
export const LongerTiming: Story = {
  beforeEach: () => setA11yPref('toastTiming', 'longer'),
  play: async () => {
    await expect(toastDuration(6000)).toBe(15_000)
    await expect(toastDuration(6000, 30_000)).toBe(75_000)
    setA11yPref('toastTiming', 'standard')
    await expect(toastDuration(6000, 30_000)).toBe(30_000)
  },
}

/** Four at once collapse into a deck; hovering the stack spreads it out. */
export const Stacked: Story = {
  play: async () => {
    notifications.show({ message: 'Added Kitchen Witch Diaries.', color: 'var(--ok)', autoClose: false })
    notifications.show({ message: 'Searching 4 sources…', loading: true, autoClose: false })
    notifications.show({ message: 'Could not reach WeebCentral.', color: 'var(--danger)', autoClose: false })
    notifications.show({ message: 'Queued 12 chapters.', color: 'var(--ok)', autoClose: false })
    await body().findByText('Queued 12 chapters.')
  },
}

/** A tall toast behind a short one shrinks to it, whichever kind it is, and has its own height again once alone. */
export const TallBehindShort: Story = {
  play: async () => {
    notifications.undo({ name: 'Pick Me Up', cover: cover(1), did: 'Dismissed for 30 days', onUndo: undone })
    const tall = (await body().findByText('Pick Me Up')).closest<HTMLElement>('.maki-toast')!
    const alone = tall.offsetHeight
    const id = notifications.show({ message: 'Queued Vol. 1 Ch. 11', color: 'var(--ok)', autoClose: false })
    const short = (await body().findByText('Queued Vol. 1 Ch. 11')).closest<HTMLElement>('.maki-toast')!
    await expect(alone).toBeGreaterThan(short.offsetHeight)
    await waitFor(() => expect(tall.offsetHeight).toBe(short.offsetHeight))
    await waitFor(() => expect(tall.querySelector('.maki-undo-text')).not.toBeVisible())
    notifications.hide(id)
    await waitFor(() => expect(tall.offsetHeight).toBe(alone))
  },
}
