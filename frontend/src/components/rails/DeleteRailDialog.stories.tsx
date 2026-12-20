import { bodyOf, called, calledTimes, clickBtn, dialogOf, expect, fn, seeText, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { DeleteRailDialog } from './DeleteRailDialog'

const meta = { component: DeleteRailDialog, tags: ['ai-generated'], args: { opened: true, onClose: fn(), onDeleted: fn(), railId: 3, railName: 'Top rated romance' } } satisfies Meta<typeof DeleteRailDialog>
export default meta
type Story = StoryObj<typeof meta>
const modal = (el: HTMLElement) => dialogOf('Delete the rail Top rated romance?', el)
export const Default: Story = { play: async ({ canvasElement }) => { await seeText(await modal(canvasElement), "Its filters go with it. This can't be undone.") } }
export const ConfirmDeletes: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    await clickBtn(await modal(canvasElement), userEvent, 'Delete rail')
    await calledTimes(args.onDeleted, 1)
    await called(args.onClose)
    await seeText(bodyOf(canvasElement), 'Rail deleted')
  },
}
export const Cancel: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    await clickBtn(await modal(canvasElement), userEvent, 'Cancel')
    await expect(args.onClose).toHaveBeenCalledOnce()
    await wf(() => expect(args.onDeleted).not.toHaveBeenCalled())
  },
}
export const Closed: Story = { args: { opened: false } }
