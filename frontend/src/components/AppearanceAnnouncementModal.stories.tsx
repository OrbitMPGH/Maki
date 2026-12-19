import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getJson } from '../../.storybook/mocks/api'
import { bodyOf, clickBtn, clickRole, dialogOf, noRole, seeText } from '../../.storybook/storyHelpers'
import AppearanceAnnouncementModal from './AppearanceAnnouncementModal'

const TITLE = 'More ways to make Maki yours'
const announce = (language: boolean, appearance: boolean) => [getJson('/settings/announcements', { language, appearance })]
const meta = { component: AppearanceAnnouncementModal, tags: ['ai-generated'], parameters: { msw: announce(false, true) } } satisfies Meta<typeof AppearanceAnnouncementModal>
export default meta
type Story = StoryObj<typeof meta>

export const Pending: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog', { name: TITLE })
    await waitFor(() => expect(dialog).toBeVisible())
    await seeText(within(dialog), 'New default', 'Previous default')
  },
}
export const PickBackground: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const night = await clickRole(await dialogOf(TITLE, canvasElement), userEvent, 'radio', /Night/)
    await waitFor(() => expect(night).toHaveAttribute('aria-checked', 'true'))
  },
}
export const DoneMarksItSeen: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await clickBtn(await dialogOf(TITLE, canvasElement), userEvent, 'Done')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
  },
}
export const WaitsForLanguageNotice: Story = {
  parameters: { msw: announce(true, true) },
  play: async ({ canvasElement }) => { await new Promise((r) => setTimeout(r, 150)); await noRole(bodyOf(canvasElement), 'dialog') },
}
