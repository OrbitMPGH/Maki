import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { chaptersFor, seriesMsw } from '../../.storybook/mocks/series'
import { EditChaptersModal } from './EditChaptersModal'

const chapters = chaptersFor(1, { limit: 12 })
const secondVolume = chapters.slice(0, 4).map((c, i) => ({ ...c, number: i + 1, volume: 2 }))

const meta = {
  component: EditChaptersModal,
  tags: ['ai-generated'],
  args: { chapters: [chapters[4]], opened: true, onClose: fn() },
  parameters: {
    msw: seriesMsw(
      http.put(api('/chapter/renumber'), () => HttpResponse.json({ edited: 4 })),
      http.put(api('/chapter/:id'), () => HttpResponse.json({ edited: 1 })),
    ),
  },
} satisfies Meta<typeof EditChaptersModal>

export default meta
type Story = StoryObj<typeof meta>

const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

export const OneChapter: Story = {
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Edit chapter' })
    const number = within(dialog).getByRole('textbox', { name: 'Chapter' })
    await userEvent.clear(number)
    await userEvent.type(number, '41')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const RestartedVolume: Story = {
  args: { chapters: secondVolume },
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Renumber chapters' })
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Start numbering at' }), '41')
    await within(dialog).findByText('Ch. 1–4 becomes Ch. 41–44')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const NoNumberNeedsATitle: Story = {
  args: { chapters: [{ ...chapters[4], number: null, volume: null, title: null }] },
  play: async ({ canvasElement }) => {
    const dialog = await body(canvasElement).findByRole('dialog', { name: 'Edit chapter' })
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled())
  },
}
