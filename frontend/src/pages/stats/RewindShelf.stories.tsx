import type { Meta, StoryObj } from '@storybook/react-vite'
import { http, HttpResponse } from 'msw'
import { expect, waitFor, within } from 'storybook/test'
import { api } from '../../../.storybook/mocks/api'
import { rewindHandler, rewindShelfHandlers } from '../../../.storybook/mocks/insights'
import { rewindShelf, smallYear } from '../../../.storybook/mocks/rewind'
import { RewindShelf } from './RewindShelf'

const SLOW = { timeout: 8000 }

const meta = {
  component: RewindShelf,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: [rewindHandler(), ...rewindShelfHandlers()] },
} satisfies Meta<typeof RewindShelf>

export default meta
type Story = StoryObj<typeof meta>

/** The running year first, then the months, then the years before. Playing one takes its "New" off. */
export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const month = await canvas.findByRole('button', { name: /September/ })
    await expect(canvas.getAllByRole('button', { name: /chapters/ })).toHaveLength(rewindShelf.length)
    await expect(canvas.getByRole('button', { name: /675 chapters so far/ })).toBeVisible()
    await expect(within(month).getByText('New')).toBeVisible()
    await userEvent.click(month)
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'September 2026 Rewind' }, SLOW)
    await waitFor(() => expect(dialog).toHaveAttribute('data-open'), SLOW)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull(), SLOW)
    await waitFor(() => expect(within(month).queryByText('New')).toBeNull())
    await waitFor(() => expect(month).toHaveFocus())
  },
}

/** Somebody else's: nothing is new, because it is not theirs to say. */
export const AnotherReader: Story = {
  args: { userId: 2 },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /September/ })).toBeVisible()
    await expect(canvas.queryByText('New')).toBeNull()
  },
}

/** A message in the inbox opens its month through the address. */
export const FromTheInbox: Story = {
  parameters: { router: { initialEntries: ['/stats?rewind=2026-04'] } },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name: 'April 2026 Rewind' }, SLOW)).toBeInTheDocument()
  },
}

/** Marked unread again since the message came. */
export const TooLittleLeft: Story = {
  parameters: {
    router: { initialEntries: ['/stats?rewind=2026-04'] },
    msw: [http.get(api('/stats/rewind'), () => HttpResponse.json({ ...smallYear(), month: 4 })), ...rewindShelfHandlers()],
  },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText("You didn't read enough in April for a Rewind")).toBeVisible()
    await expect(body.queryByRole('dialog')).toBeNull()
  },
}

export const Nothing: Story = {
  parameters: { msw: rewindShelfHandlers([]) },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.queryByText('Rewinds')).toBeNull())
  },
}
