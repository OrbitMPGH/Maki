import { getJson } from '@sb/mocks/api'
import { bodyOf, clickBtn, dialogOf, expect, goneRole, noRole, seeText, wf, within, type Meta, type StoryObj } from '@sb/storyHelpers'
import LanguageAnnouncementModal from './LanguageAnnouncementModal'

const TITLE = 'Maki speaks your language'
const announce = (language: boolean, appearance = false) => [getJson('/settings/announcements', { language, appearance })]
const meta = { component: LanguageAnnouncementModal, tags: ['ai-generated'], parameters: { msw: announce(true) } } satisfies Meta<typeof LanguageAnnouncementModal>
export default meta
type Story = StoryObj<typeof meta>
export const Pending: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: TITLE })
    await wf(() => expect(dialog).toBeVisible())
    const d = within(dialog)
    await seeText(d, /translated into \d+ languages/)
    await expect(await d.findByLabelText('Language')).toBeVisible()
  },
}
export const DoneMarksItSeen: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await clickBtn(await dialogOf(TITLE, canvasElement), userEvent, 'Done')
    await goneRole(bodyOf(canvasElement), 'dialog', TITLE)
  },
}
export const AlreadySeen: Story = {
  parameters: { msw: announce(false) }, play: async ({ canvasElement }) => { await new Promise((r) => setTimeout(r, 150)); await noRole(bodyOf(canvasElement), 'dialog') },
}
