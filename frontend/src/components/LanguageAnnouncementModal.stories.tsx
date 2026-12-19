import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getJson } from '../../.storybook/mocks/api'
import { bodyOf, clickBtn, dialogOf, noRole, seeText } from '../../.storybook/storyHelpers'
import LanguageAnnouncementModal from './LanguageAnnouncementModal'

const TITLE = 'Maki speaks your language'
const announce = (language: boolean, appearance = false) => [getJson('/settings/announcements', { language, appearance })]
const meta = { component: LanguageAnnouncementModal, tags: ['ai-generated'], parameters: { msw: announce(true) } } satisfies Meta<typeof LanguageAnnouncementModal>
export default meta
type Story = StoryObj<typeof meta>

export const Pending: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: TITLE })
    await waitFor(() => expect(dialog).toBeVisible())
    const d = within(dialog)
    await seeText(d, /translated into \d+ languages/)
    await expect(await d.findByLabelText('Language')).toBeVisible()
  },
}
export const DoneMarksItSeen: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await clickBtn(await dialogOf(TITLE, canvasElement), userEvent, 'Done')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: TITLE })).toBeNull())
  },
}
export const AlreadySeen: Story = {
  parameters: { msw: announce(false) },
  play: async ({ canvasElement }) => { await new Promise((r) => setTimeout(r, 150)); await noRole(bodyOf(canvasElement), 'dialog') },
}
