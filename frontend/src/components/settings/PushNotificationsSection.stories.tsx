import { getJson } from '@sb/mocks/api'
import { settingsMsw } from '@sb/mocks/settings'
import { noRole, rolePlay, seeRole, withMaxWidth, type Meta, type StoryObj } from '@sb/storyHelpers'
import { PushNotificationsSection } from './PushNotificationsSection'

const meta = { component: PushNotificationsSection, tags: ['ai-generated'], parameters: { layout: 'padded', msw: settingsMsw() }, decorators: [withMaxWidth(760)] } satisfies Meta<typeof PushNotificationsSection>

export default meta
type Story = StoryObj<typeof meta>
export const Admin: Story = { play: rolePlay('heading', 'Push notifications') }
export const Reader: Story = {
  parameters: { auth: 'reader' }, play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Push notifications'); await noRole(canvas, 'checkbox') },
}
export const NothingPushed: Story = { parameters: { msw: settingsMsw(getJson('/push/prefs', { types: [] })) }, play: rolePlay('heading', 'Push notifications') }
