import { failApi } from '@sb/mocks/api'
import { seriesMsw } from '@sb/mocks/series'
import { bodyOf, called, clickBtn, expect, fn, isEnabled, seeText, type Meta, type StoryObj } from '@sb/storyHelpers'
import { RestoreArchivedButton } from './ArchivedRestore'

const meta = { component: RestoreArchivedButton, tags: ['ai-generated'], args: { seriesId: 1, onRestored: fn() }, parameters: { layout: 'centered', msw: seriesMsw() } } satisfies Meta<typeof RestoreArchivedButton>
export default meta
type Story = StoryObj<typeof meta>
export const Restores: Story = {
  play: async ({ canvas, args, userEvent }) => { await clickBtn(canvas, userEvent, 'Restore'); await called(args.onRestored) },
}
export const RestoreFails: Story = {
  parameters: { msw: seriesMsw(failApi('post', '/series/:id/restore', 500, 'The series could not be restored')) },
  play: async ({ canvas, canvasElement, args, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Restore')
    await seeText(bodyOf(canvasElement), 'The series could not be restored')
    await isEnabled(canvas, 'button', 'Restore')
    expect(args.onRestored).not.toHaveBeenCalled()
  },
}
