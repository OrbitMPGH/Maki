import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getJson } from '../../.storybook/mocks/api'
import { progressSummary } from '../../.storybook/mocks/shell'
import { bodyOf, clickBtn, clickRole, noText, seeRole, seeText, textPlay, withBox } from '../../.storybook/storyHelpers'
import { UserMenu } from './UserMenu'

const meta = { component: UserMenu, tags: ['ai-generated'], parameters: { layout: 'centered' }, decorators: [withBox({ width: 260, paddingTop: 220 })] } satisfies Meta<typeof UserMenu>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('Maki', 'Level 12') }
export const Reader: Story = { parameters: { auth: 'reader' }, play: textPlay('Rin') }
export const ProgressDisabled: Story = {
  parameters: { msw: [getJson('/progress/summary', { ...progressSummary, enabled: false })] },
  play: async ({ canvas }) => { await seeText(canvas, 'Maki'); await noText(canvas, /^Level/) },
}
export const MenuOpen: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /Maki/)
    const body = bodyOf(canvasElement)
    await waitFor(async () => expect(await body.findByRole('menuitem', { name: 'My account' })).toBeVisible())
    await seeText(body, 'Administrator')
    await seeRole(body, 'menuitem', 'Sign out')
  },
}
export const MenuOpenAsReader: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /Rin/)
    const body = bodyOf(canvasElement)
    await waitFor(async () => expect(await body.findByRole('menuitem', { name: 'My account' })).toBeVisible())
    await noText(body, 'Administrator')
  },
}
export const SignOut: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, /Maki/)
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Sign out')
    await waitFor(() => expect(canvas.queryByText('Maki')).toBeNull())
  },
}
