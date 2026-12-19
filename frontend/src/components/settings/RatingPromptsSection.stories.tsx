import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getFail, getHang } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import { isEnabled, noRole, seeRole, seeText, withMaxWidth } from '../../../.storybook/storyHelpers'
import { RatingPromptsSection } from './RatingPromptsSection'

const meta = {
  component: RatingPromptsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(760)],
} satisfies Meta<typeof RatingPromptsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    const ask = await canvas.findByRole('switch', { name: 'Ask how a series is going while I read it' })
    await expect(ask).toBeChecked()
    await expect(ask).toBeEnabled()
    await isEnabled(canvas, 'switch', 'Also ask at the end of each volume')
  },
}

export const Loading: Story = {
  parameters: { msw: [getHang('/settings/rating-prompts'), ...settingsMsw()] },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('[aria-busy]')).not.toBeNull())
    await noRole(canvas, 'switch')
  },
}

export const LoadFailed: Story = {
  parameters: { msw: [getFail('/settings/rating-prompts', 500, 'Settings store is offline'), ...settingsMsw()] },
  play: async ({ canvas }) => {
    await seeText(canvas, "Couldn't load your rating prompt settings")
    await seeRole(canvas, 'button', 'Retry')
    await pastTheClaimWindow()
    await expect(toastsSaying('Settings store is offline')).toHaveLength(0)
  },
}
