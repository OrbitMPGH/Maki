import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { chaptersFor, seriesMsw } from '../../.storybook/mocks/series'
import { EditChaptersModal } from './EditChaptersModal'

const chapters = chaptersFor(1, { limit: 12 })
const secondVolume = chapters.slice(0, 4).map((c, i) => ({ ...c, number: i + 1, volume: 2 }))
const volumeEntries = [
  { ...chapters[10], number: null, volume: 3, title: null },
  { ...chapters[11], number: null, volume: 4, title: null },
]
const mixed = [...secondVolume, { ...chapters[10], number: null, volume: null, isOneShot: true, title: 'Bonus art' }]

const saved = [
  http.put(api('/chapter/renumber'), () => HttpResponse.json({ edited: 4 })),
  http.put(api('/chapter/:id'), () => HttpResponse.json({ edited: 1 })),
]

const meta = {
  component: EditChaptersModal,
  tags: ['ai-generated'],
  args: { chapters: [chapters[4]], seriesChapters: chapters, opened: true, onClose: fn() },
  parameters: { msw: seriesMsw(...saved) },
} satisfies Meta<typeof EditChaptersModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement, name: string) =>
  within(canvasElement.ownerDocument.body).findByRole('dialog', { name })

export const OneChapter: Story = {
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Edit chapter')
    const number = await within(dialog).findByRole('textbox', { name: 'Chapter' })
    await userEvent.clear(number)
    await userEvent.type(number, '41')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const NothingChangedYet: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement, 'Edit chapter')
    const save = await within(dialog).findByRole('button', { name: 'Save' })
    await waitFor(() => expect(save).toBeDisabled())
  },
}

/** Chapter 12 has no file yet, so it can merge into chapter 11, which has one. */
export const MergesIntoAnotherChapter: Story = {
  args: { chapters: [chapters[11]] },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Edit chapter')
    const number = await within(dialog).findByRole('textbox', { name: 'Chapter' })
    await userEvent.clear(number)
    await userEvent.type(number, '11')
    await within(dialog).findByText('Vol. 2 Ch. 11 is already a chapter. Saving merges the two.')
  },
}

export const CannotMergeIntoAnEditedChapter: Story = {
  args: {
    seriesChapters: chapters.map((c) => (c.number === 6 ? { ...c, editedAt: '2026-10-18T12:00:00Z' } : c)),
  },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Edit chapter')
    const number = await within(dialog).findByRole('textbox', { name: 'Chapter' })
    await userEvent.clear(number)
    await userEvent.type(number, '6')
    await within(dialog).findByText("Vol. 1 Ch. 6 is already a chapter, and this one can't be merged into it.")
    const save = await within(dialog).findByRole('button', { name: 'Save' })
    await waitFor(() => expect(save).toBeDisabled())
  },
}

export const RestartedVolume: Story = {
  args: { chapters: secondVolume },
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Renumber chapters')
    await userEvent.type(await within(dialog).findByRole('textbox', { name: 'Start numbering at' }), '41')
    await within(dialog).findByText('Ch. 1–4 becomes Ch. 41–44')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const SetTheVolume: Story = {
  args: { chapters: secondVolume },
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Renumber chapters')
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Set the volume' }))
    await userEvent.type(await within(dialog).findByRole('textbox', { name: 'Volume' }), '5')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

export const MixedSelection: Story = {
  args: { chapters: mixed },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Renumber chapters')
    await userEvent.type(await within(dialog).findByRole('textbox', { name: 'Start numbering at' }), '41')
    await within(dialog).findByText('1 chapter has no number to move.')
  },
}

export const VolumeEntriesOnly: Story = {
  args: { chapters: volumeEntries },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Set volume')
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Set the volume' }))
    await within(dialog).findByText('A chapter with no number or title needs a volume.')
    await userEvent.type(await within(dialog).findByRole('textbox', { name: 'Volume' }), '5')
    await within(dialog).findByText('Two of these chapters would end up as the same chapter.')
    const save = await within(dialog).findByRole('button', { name: 'Save' })
    await waitFor(() => expect(save).toBeDisabled())
  },
}

export const NumberTaken: Story = {
  args: { chapters: secondVolume },
  parameters: {
    msw: seriesMsw(
      http.put(api('/chapter/renumber'), () =>
        HttpResponse.json(
          { code: 'error.chapter.numberTaken', error: 'Ch. 41 is already a chapter of this series' },
          { status: 409 },
        ),
      ),
    ),
  },
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Renumber chapters')
    await userEvent.type(await within(dialog).findByRole('textbox', { name: 'Start numbering at' }), '41')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save' }))
    // Said in the dialog beside the fields to change, not in a toast.
    await expect(await within(dialog).findByText('Ch. 41 is already a chapter of this series')).toBeVisible()
    await new Promise((resolve) => setTimeout(resolve, 400))
    const toasts = [...document.querySelectorAll('.maki-toast')]
    await expect(toasts.filter((toast) => toast.textContent?.includes('Ch. 41 is already'))).toHaveLength(0)
    const save = await within(dialog).findByRole('button', { name: 'Save' })
    await waitFor(() => {
      expect(save).toBeEnabled()
      expect(args.onClose).not.toHaveBeenCalled()
    })
  },
}

export const NoNumberNeedsATitle: Story = {
  args: { chapters: [{ ...chapters[4], number: null, volume: null, title: 'Extra' }] },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement, 'Edit chapter')
    await userEvent.clear(await within(dialog).findByRole('textbox', { name: 'Title' }))
    await within(dialog).findByText('A chapter with no number or volume needs a title.')
    const save = await within(dialog).findByRole('button', { name: 'Save' })
    await waitFor(() => expect(save).toBeDisabled())
  },
}
