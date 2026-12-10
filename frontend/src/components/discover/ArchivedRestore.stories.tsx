import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { api, failWith } from '../../../.storybook/mocks/api'
import { seriesMsw } from '../../../.storybook/mocks/series'
import { RestoreArchivedButton } from './ArchivedRestore'

const meta = {
  component: RestoreArchivedButton,
  tags: ['ai-generated'],
  args: { seriesId: 1, onRestored: fn() },
  parameters: { layout: 'centered', msw: seriesMsw() },
} satisfies Meta<typeof RestoreArchivedButton>

export default meta
type Story = StoryObj<typeof meta>

export const Restores: Story = {
  play: async ({ canvas, args, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Restore' }))
    await waitFor(() => expect(args.onRestored).toHaveBeenCalled())
  },
}

export const RestoreFails: Story = {
  parameters: {
    msw: seriesMsw(http.post(api('/series/:id/restore'), () => failWith(500, 'The series could not be restored'))),
  },
  play: async ({ canvas, canvasElement, args, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Restore' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText('The series could not be restored')).toBeVisible()
    // Still archived, so the button is there to try again.
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Restore' })).toBeEnabled())
    expect(args.onRestored).not.toHaveBeenCalled()
  },
}
