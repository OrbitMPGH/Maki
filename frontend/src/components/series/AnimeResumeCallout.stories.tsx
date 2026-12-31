import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { animeResume } from '../../../.storybook/mocks/series'
import { onPhone } from '../../../.storybook/phone'
import { AnimeResumeCallout } from './AnimeResumeCallout'

const meta = {
  component: AnimeResumeCallout,
  tags: ['ai-generated'],
  args: {
    resume: animeResume,
    variant: 'library',
    onMarkWatched: fn(),
    onRead: fn(),
    onDismiss: fn(),
  },
} satisfies Meta<typeof AnimeResumeCallout>

export default meta
type Story = StoryObj<typeof meta>

export const Library: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /read ch\. 39/i }))
    await expect(args.onRead).toHaveBeenCalledOnce()
    await userEvent.click(await canvas.findByRole('button', { name: /not this anime/i }))
    await expect(args.onDismiss).toHaveBeenCalledOnce()
  },
}

export const MarkWatchedAsksFirst: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /mark ch\. 1 to 38 watched/i }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Mark ch. 1 to 38 watched?' })
    // Marking removes nothing, so the step takes the accent, not the destructive red.
    await expect(dialog.querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Cancel' }))
    await expect(args.onMarkWatched).not.toHaveBeenCalled()
    await userEvent.click(await canvas.findByRole('button', { name: /mark ch\. 1 to 38 watched/i }))
    const again = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Mark ch. 1 to 38 watched?' })
    await userEvent.click(await within(again).findByRole('button', { name: 'Mark watched' }))
    await waitFor(() => expect(args.onMarkWatched).toHaveBeenCalledWith(38))
  },
}

export const SeasonBasis: Story = {
  args: {
    resume: { ...animeResume, basis: 'seasonCount', coveredLabel: 'season 1', nextLabel: 'season 2', nextFrom: 39, nextTo: 76 },
  },
}

export const AlreadyMarked: Story = {
  args: { resume: { ...animeResume, unmarkedCount: 0 } },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('button', { name: /mark ch\./i })).toBeNull()
  },
}

export const ActionRunning: Story = {
  args: { pending: 'read' },
}

/** Two short lines on a phone, with the whole of it and the other two actions in its menu. */
export const Phone: Story = {
  ...onPhone(),
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const reach = await canvas.findByText('The anime covers up to ch. 38')
    await expect(reach.scrollWidth).toBeLessThanOrEqual(reach.clientWidth)
    await userEvent.click(await canvas.findByRole('button', { name: /read ch\. 39/i }))
    await expect(args.onRead).toHaveBeenCalledOnce()
    await userEvent.click(canvas.getByRole('button', { name: /more|actions/i }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: /mark ch\. 1 to 38 watched/i })).toBeVisible()
    await userEvent.click(body.getByRole('menuitem', { name: /not this anime/i }))
    await expect(args.onDismiss).toHaveBeenCalledOnce()
  },
}

export const Catalogue: Story = {
  args: { variant: 'catalogue', inLibrarySeriesId: 1 },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('link', { name: /open series/i })).toHaveAttribute('href', '/series/1'))
  },
}

export const CatalogueNotInLibrary: Story = {
  args: { variant: 'catalogue', inLibrarySeriesId: null },
}
