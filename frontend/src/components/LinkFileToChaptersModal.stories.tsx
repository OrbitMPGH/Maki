import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { chaptersFor, filesFor, seriesMsw } from '../../.storybook/mocks/series'
import { LinkFileToChaptersModal } from './LinkFileToChaptersModal'

const files = filesFor(1, chaptersFor(1, { missing: [17, 18] }))
const unlinkedVolume = files.find((f) => f.status === 'unlinked')!
const linkedFile = files.find((f) => f.status === 'linked')!

const meta = {
  component: LinkFileToChaptersModal,
  tags: ['ai-generated'],
  args: { seriesId: 1, file: unlinkedVolume, onClose: fn() },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof LinkFileToChaptersModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Link chapters to this file' })

export const UnlinkedVolume: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect((within(dialog).getAllByRole('button', { pressed: false })).length).toBeGreaterThan(5))
  },
}

export const PickChapters: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const rows = await within(dialog).findAllByRole('button', { pressed: false })
    await userEvent.click(rows[0])
    await waitFor(() => expect(rows[0]).toHaveAttribute('aria-pressed', 'true'))
  },
}

export const SelectMissing: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('button', { name: /select missing/i }))
  },
}

export const AlreadyLinkedFile: Story = {
  args: { file: linkedFile },
}

export const Closed: Story = {
  args: { file: null },
}

export const NoChapters: Story = {
  parameters: { msw: seriesMsw(http.get(api('/chapter'), () => HttpResponse.json([]))) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    const submit = await within(dialog).findByRole('button', { name: 'Add and link' })
    await expect(submit.closest('.modal-footer')).not.toBeNull()
  },
}

export const LoadingChapters: Story = {
  parameters: { msw: seriesMsw(http.get(api('/chapter'), () => neverResolve())) },
}

export const LoadFailed: Story = {
  parameters: { msw: seriesMsw(http.get(api('/chapter'), () => failWith(500))) },
  play: async ({ canvasElement }) => {
    const dialog = within(await dialogOf(canvasElement))
    await expect(await dialog.findByText("Couldn't load this series' chapters")).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const NewChapter: Story = {
  parameters: {
    msw: seriesMsw(http.post(api('/chapter'), () => HttpResponse.json({ id: 999 }))),
  },
  play: async ({ canvasElement, args, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('button', { name: 'New chapter' }))
    await userEvent.type(await within(dialog).findByRole('textbox', { name: 'Title' }), 'Bonus art')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Add and link' }))
    await waitFor(() => {
      expect(within(dialog).queryByRole('button', { name: 'Add and link' })).toBeNull()
      expect(args.onClose).not.toHaveBeenCalled()
    })
  },
}
