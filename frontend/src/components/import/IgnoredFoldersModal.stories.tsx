import { getFail, getHang, getJson } from '@sb/mocks/api'
import { bodyOf, dialogOf, expect, fn, noText, seeRole, seeText, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { IgnoredFoldersModal } from './IgnoredFoldersModal'

const meta = { component: IgnoredFoldersModal, tags: ['ai-generated'], args: { rootFolderId: 1, onClose: fn() } } satisfies Meta<typeof IgnoredFoldersModal>
export default meta
type Story = StoryObj<typeof meta>
const dlg = (el: HTMLElement) => dialogOf('Ignored folders', el)
export const Default: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await dlg(canvasElement)
    await seeText(d, 'Extras and bonus pages')
    await userEvent.click((await d.findAllByRole('button', { name: 'Stop ignoring' }))[0])
    await seeText(d, 'Scan again to list the folders you brought back.')
  },
}
export const Empty: Story = {
  parameters: { msw: [getJson('/libraryimport/ignored', [])] }, play: async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), 'No folders are ignored in this root folder.') },
}
export const Loading: Story = {
  parameters: { msw: [getHang('/libraryimport/ignored')] },
  play: async ({ canvasElement }) => {
    const d = await dlg(canvasElement)
    await wf(() => expect(canvasElement.ownerDocument.querySelector('[role="dialog"] [aria-busy]')).not.toBeNull())
    await noText(d, 'No folders are ignored in this root folder.', /ignored$/)
  },
}
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/libraryimport/ignored', 500)] },
  play: async ({ canvasElement }) => { const d = await dlg(canvasElement); await seeText(d, "Couldn't load the ignored folders"); await seeRole(d, 'button', 'Retry') },
}
