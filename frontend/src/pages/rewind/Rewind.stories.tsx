import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { fullYear, oneMonth, smallYear } from '../../../.storybook/mocks/rewind'
import { Rewind } from './Rewind'

const SLOW = { timeout: 8000 }

const meta = {
  component: Rewind,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    data: fullYear(),
    back: 'stats',
    origin: { rect: () => new DOMRect(40, 40, 160, 40), radius: 6 },
    onReady: fn(),
    onLeave: fn(),
    onClosed: fn(),
  },
} satisfies Meta<typeof Rewind>

export default meta
type Story = StoryObj<typeof meta>

/** The player, once it is open and takes keys. */
async function opened(canvasElement: HTMLElement, name = '2026 Rewind') {
  const body = within(canvasElement.ownerDocument.body)
  const dialog = await body.findByRole('dialog', { name }, SLOW)
  await waitFor(() => expect(dialog).toHaveAttribute('data-open'), SLOW)
  return { body, dialog }
}

export const Default: Story = {
  play: async ({ canvasElement, args }) => {
    const { body, dialog } = await opened(canvasElement)
    await expect(args.onReady).toHaveBeenCalledOnce()
    await waitFor(() => expect(body.getByRole('heading', { name: 'Welcome to your year' })).toBeVisible(), SLOW)
    await expect(dialog.contains(dialog.ownerDocument.activeElement)).toBe(true)
  },
}

/** What a screen reader was told last. */
const said = (dialog: HTMLElement) => dialog.ownerDocument.querySelector('.rw-live')?.textContent ?? ''

/** Goes on with the arrow key until `last`, and says which pages it came past. Each is reached once, and says something. */
async function walk(dialog: HTMLElement, last: string, press: (keys: string) => Promise<void>) {
  const seen = [dialog.dataset.page]
  while (dialog.dataset.page !== last && seen.length < 25) {
    const before = said(dialog)
    await expect(before).not.toBe('')
    await press('{ArrowRight}')
    await waitFor(() => expect(dialog.dataset.page).not.toBe(seen[seen.length - 1]), SLOW)
    await waitFor(() => expect(said(dialog)).not.toBe(before), SLOW)
    seen.push(dialog.dataset.page)
  }
  await expect(new Set(seen).size).toBe(seen.length)
  await expect(said(dialog)).not.toBe('')
  return seen
}

export const FirstHalf: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const { dialog } = await opened(canvasElement)
    const seen = await walk(dialog, 'days', (keys) => userEvent.keyboard(keys))
    await expect(seen.slice(0, 2)).toEqual(['hello', 'open'])
    await expect(seen[seen.length - 1]).toBe('days')
  },
}

/** The last page leads back to where it was opened from. */
export const SecondHalf: Story = {
  args: { startAt: 'days' },
  play: async ({ canvasElement, userEvent, args }) => {
    const { body, dialog } = await opened(canvasElement)
    await waitFor(() => expect(dialog.dataset.page).toBe('days'), SLOW)
    const seen = await walk(dialog, 'bye', (keys) => userEvent.keyboard(keys))
    await expect(seen.slice(-2)).toEqual(['keep', 'bye'])
    const [back] = await body.findAllByRole('button', { name: 'Back to Stats' }, SLOW)
    await waitFor(() => expect(back).toBeVisible(), SLOW)
    await userEvent.click(back)
    await waitFor(() => expect(args.onClosed).toHaveBeenCalledOnce(), SLOW)
    await expect(args.onLeave).toHaveBeenCalledWith('bye', true)
  },
}

/** A click on a poster goes on to the race, and the guess is told apart there. */
export const Guess: Story = {
  args: { startAt: 'guess' },
  play: async ({ canvasElement, userEvent }) => {
    const { body, dialog } = await opened(canvasElement)
    await waitFor(() => expect(dialog.dataset.page).toBe('guess'), SLOW)
    const posters = within(await body.findByRole('group', { name: 'Which one did you read most?' }, SLOW))
    const [first, ...others] = posters.getAllByRole('button')
    await expect(others).toHaveLength(3)
    const title = first.textContent!
    await userEvent.click(first)
    await expect(first).toHaveAttribute('aria-pressed', 'true')
    await waitFor(() => expect(dialog.dataset.page).toBe('race'), SLOW)
    const tag = await body.findByText('Your guess', { selector: 'em' }, SLOW)
    await expect(tag.parentElement).toHaveTextContent(title)
  },
}

/** Closed halfway, it says which page to go on with. */
export const EscapeCloses: Story = {
  args: { startAt: 'days' },
  play: async ({ canvasElement, userEvent, args }) => {
    const { dialog } = await opened(canvasElement)
    await waitFor(() => expect(dialog.dataset.page).toBe('days'), SLOW)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onClosed).toHaveBeenCalledOnce(), SLOW)
    await expect(args.onLeave).toHaveBeenCalledWith('days', false)
  },
}

export const BackCloses: Story = {
  play: async ({ canvasElement, args }) => {
    await opened(canvasElement)
    const win = canvasElement.ownerDocument.defaultView!
    await waitFor(() => expect(win.history.state?.modal).toBeTruthy())
    win.history.back()
    await waitFor(() => expect(args.onClosed).toHaveBeenCalledOnce(), SLOW)
    await expect(args.onLeave).toHaveBeenCalledWith(null, false)
  },
}

/** Back while the covers still load gives up, instead of opening after all. */
export const BackWhileLoading: Story = {
  beforeEach: () => {
    const { decode } = HTMLImageElement.prototype
    HTMLImageElement.prototype.decode = () => new Promise(() => {})
    return () => {
      HTMLImageElement.prototype.decode = decode
    }
  },
  play: async ({ canvasElement, args }) => {
    const win = canvasElement.ownerDocument.defaultView!
    await waitFor(() => expect(win.history.state?.modal).toBeTruthy())
    win.history.back()
    await waitFor(() => expect(args.onClosed).toHaveBeenCalledOnce(), SLOW)
    await expect(args.onReady).not.toHaveBeenCalled()
    await expect(args.onLeave).not.toHaveBeenCalled()
  },
}

/** What a pointer drags in the picture has a control for the keyboard, which keeps the arrows to itself. */
export const LineByKeyboard: Story = {
  args: { startAt: 'hours' },
  play: async ({ canvasElement, userEvent }) => {
    const { body, dialog } = await opened(canvasElement)
    await waitFor(() => expect(dialog.dataset.page).toBe('hours'), SLOW)
    const line = await body.findByRole('slider', { name: 'Move the line to another hour' }, SLOW)
    const was = Number(line.getAttribute('aria-valuenow'))
    line.focus()
    await userEvent.keyboard('{End}')
    await waitFor(() => expect(Number(line.getAttribute('aria-valuenow'))).toBeGreaterThan(was))
    await userEvent.keyboard('{ArrowLeft}')
    await expect(dialog.dataset.page).toBe('hours')
  },
}

export const StickersByKeyboard: Story = {
  args: { startAt: 'keep' },
  play: async ({ canvasElement, userEvent }) => {
    const { body, dialog } = await opened(canvasElement)
    await waitFor(() => expect(dialog.dataset.page).toBe('keep'), SLOW)
    const [sticker] = within(await body.findByRole('group', { name: 'Stickers' }, SLOW)).getAllByRole('button')
    sticker.focus()
    const was = parseFloat(sticker.style.left)
    await userEvent.keyboard('{ArrowRight}{ArrowRight}')
    await waitFor(() => expect(parseFloat(sticker.style.left)).toBeGreaterThan(was))
    await expect(dialog.dataset.page).toBe('keep')
  },
}

/** A year with six chapters has fewer pages, and still a card to keep. */
export const SmallYear: Story = {
  args: { data: smallYear(), startAt: 'keep' },
  play: async ({ canvasElement }) => {
    const { body, dialog } = await opened(canvasElement)
    await waitFor(() => expect(dialog.dataset.page).toBe('keep'), SLOW)
    await waitFor(() => expect(body.getByRole('button', { name: 'Save picture' })).toBeVisible(), SLOW)
  },
}

/** A month: at most six pages, which all say its name instead of the year's. */
export const Month: Story = {
  args: { data: oneMonth() },
  play: async ({ canvasElement, userEvent, args }) => {
    const { body, dialog } = await opened(canvasElement, 'April 2026 Rewind')
    await expect(body.getByRole('heading', { name: 'Your April' })).toBeInTheDocument()
    const seen = await walk(dialog, 'bye', (keys) => userEvent.keyboard(keys))
    await expect(seen).toEqual(['hello', 'hours', 'days', 'tower', 'win', 'bye'])
    await waitFor(() => expect(body.getByRole('heading', { name: 'That was April' })).toBeVisible(), SLOW)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onLeave).toHaveBeenCalledWith('bye', true), SLOW)
  },
}
