import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { PushNotificationsSection } from './PushNotificationsSection'

// Whether the card shows its controls or a fallback depends on the browser the story runs in, so
// the stories assert on what is stable: the heading. Which events push is the Notifications table.
const meta = {
  component: PushNotificationsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 760 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof PushNotificationsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Admin: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Push notifications' })).toBeVisible()
  },
}
