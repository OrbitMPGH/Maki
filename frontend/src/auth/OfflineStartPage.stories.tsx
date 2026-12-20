import { expect, seeRole, seeText, wf, type Meta, type StoryObj } from '@sb/storyHelpers'
import { http, HttpResponse } from 'msw'
import { api } from '@sb/mocks/api'
import { OfflineStartPage } from './OfflineStartPage'

const meta = { component: OfflineStartPage, tags: ['ai-generated'], parameters: { layout: 'fullscreen', auth: 'signedOut' } } satisfies Meta<typeof OfflineStartPage>

export default meta
type Story = StoryObj<typeof meta>
export const Default: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', "You're offline")
    await seeText(canvas, /Nothing is saved on this device yet/)
  },
}
let asked = 0
export const TryAgain: Story = {
  parameters: {
    auth: 'admin',
    msw: [
      http.get(api('/auth/me'), () => { asked += 1; return HttpResponse.error() }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Try again' })
    await wf(() => expect(asked).toBeGreaterThan(0))
    await new Promise((resolve) => setTimeout(resolve, 300))
    const before = asked
    await userEvent.click(button)
    await wf(() => expect(asked).toBeGreaterThan(before))
    await seeRole(canvas, 'heading', "You're offline")
    await seeText(canvas, "Still can't reach the server.")
  },
}
export const Mobile: Story = { parameters: { viewport: { defaultViewport: 'mobile1' } }, globals: { viewport: { value: 'mobile1', isRotated: false } } }
