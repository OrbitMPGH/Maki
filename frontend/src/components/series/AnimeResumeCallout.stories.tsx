import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { animeResume } from '../../../.storybook/mocks/series'
import { bodyOf, calledTimes, calledWith, clickBtn, noRole } from '../../../.storybook/storyHelpers'
import { AnimeResumeCallout } from './AnimeResumeCallout'

const meta = {
  component: AnimeResumeCallout, tags: ['ai-generated'],
  args: { resume: animeResume, variant: 'library', onMarkWatched: fn(), onRead: fn(), onDismiss: fn() },
} satisfies Meta<typeof AnimeResumeCallout>
export default meta
type Story = StoryObj<typeof meta>

export const Library: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, /read ch\. 39/i); await calledTimes(args.onRead, 1)
    await clickBtn(canvas, userEvent, /not this anime/i); await calledTimes(args.onDismiss, 1)
  },
}
export const MarkWatchedAsksFirst: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    await clickBtn(canvas, userEvent, /mark ch\. 1 to 38 watched/i)
    const dialog = await body.findByRole('dialog', { name: 'Mark ch. 1 to 38 watched?' })
    await expect(dialog.querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default')
    await clickBtn(within(dialog), userEvent, 'Cancel')
    await expect(args.onMarkWatched).not.toHaveBeenCalled()
    await clickBtn(canvas, userEvent, /mark ch\. 1 to 38 watched/i)
    await clickBtn(within(await body.findByRole('dialog', { name: 'Mark ch. 1 to 38 watched?' })), userEvent, 'Mark watched')
    await calledWith(args.onMarkWatched, 38)
  },
}
export const SeasonBasis: Story = { args: { resume: { ...animeResume, basis: 'seasonCount', coveredLabel: 'season 1', nextLabel: 'season 2', nextFrom: 39, nextTo: 76 } } }
export const AlreadyMarked: Story = { args: { resume: { ...animeResume, unmarkedCount: 0 } }, play: async ({ canvas }) => { await noRole(canvas, 'button', /mark ch\./i) } }
export const ActionRunning: Story = { args: { pending: 'read' } }
export const Catalogue: Story = {
  args: { variant: 'catalogue', inLibrarySeriesId: 1 },
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getByRole('link', { name: /open series/i })).toHaveAttribute('href', '/series/1')) },
}
export const CatalogueNotInLibrary: Story = { args: { variant: 'catalogue', inLibrarySeriesId: null } }
