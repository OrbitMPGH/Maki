import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getJson } from '../../.storybook/mocks/api'
import { updateAvailable } from '../../.storybook/mocks/shell'
import { bodyOf, clickBtn, noText, seeRoles, seeText, textPlay, withBox } from '../../.storybook/storyHelpers'
import SidebarFooter from './layout/SidebarFooter'

function resetStorage() {
  try { for (const k of ['star-nudge-dismissed', 'update-skipped-version', 'update-banner-dismissed']) localStorage.removeItem(k) } catch { /* blocked */ }
}
const meta = {
  component: SidebarFooter, tags: ['ai-generated'], parameters: { layout: 'centered' },
  decorators: [withBox({ width: 260, paddingTop: 280 })], beforeEach: () => { resetStorage() },
} satisfies Meta<typeof SidebarFooter>
export default meta
type Story = StoryObj<typeof meta>
const withUpdate = getJson('/system/update', updateAvailable)

export const Default: Story = { play: textPlay('Star on GitHub', 'v0.32.0') }
export const StarDismissed: Story = {
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Dismiss'); await noText(canvas, 'Star on GitHub'); await seeText(canvas, 'Help & feedback') },
}
export const UpdateAvailable: Story = {
  parameters: { msw: [withUpdate] },
  play: async ({ canvas }) => { await seeText(canvas, 'Update 0.33.0 available'); await noText(canvas, 'Star on GitHub') },
}
export const UpdateSkipped: Story = {
  parameters: { msw: [withUpdate] },
  play: async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Skip 0.33.0'); await seeText(canvas, 'Star on GitHub'); await noText(canvas, 'Update 0.33.0 available') },
}
export const UpdateHiddenFromReaders: Story = {
  parameters: { auth: 'reader', msw: [withUpdate] },
  play: async ({ canvas }) => { await seeText(canvas, 'Star on GitHub'); await noText(canvas, 'Update 0.33.0 available') },
}
export const DevBuild: Story = { parameters: { msw: [getJson('/system/status', { version: '0.33.0-dev.14' })] }, play: textPlay('v0.33.0-dev.14') }
export const HelpMenuOpen: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /Help & feedback/)
    const body = bodyOf(canvasElement)
    await waitFor(async () => expect(await body.findByRole('menuitem', { name: /Report a bug/ })).toBeVisible())
    await seeRoles(body, 'menuitem', /Documentation/, /What's new in v0\.32\.0/)
  },
}
