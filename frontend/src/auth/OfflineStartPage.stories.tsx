import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { OfflineStartPage } from './OfflineStartPage'

const meta = {
  component: OfflineStartPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', auth: 'signedOut' },
} satisfies Meta<typeof OfflineStartPage>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: "You're offline" })).toBeVisible()
    await expect(await canvas.findByText(/Nothing is saved on this device yet/)).toBeVisible()
  },
}

let asked = 0

export const TryAgain: Story = {
  // Unreachable, as this page is in the app (a 401 would show the sign-in form), and counted.
  parameters: {
    auth: 'admin',
    msw: [
      http.get(api('/auth/me'), () => {
        asked += 1
        return HttpResponse.error()
      }),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    const button = await canvas.findByRole('button', { name: 'Try again' })
    // Let the first load and the page's own try on mount reach the server before counting.
    await waitFor(() => expect(asked).toBeGreaterThan(0))
    await new Promise((resolve) => setTimeout(resolve, 300))
    const before = asked
    // Retrying re-asks the server who is signed in; the page stays up while it answers.
    await userEvent.click(button)
    await waitFor(() => expect(asked).toBeGreaterThan(before))
    await expect(await canvas.findByRole('heading', { name: "You're offline" })).toBeVisible()
    // The server was still out of reach, so the page says the try did not get through.
    await expect(await canvas.findByText("Still can't reach the server.")).toBeVisible()
  },
}

export const Mobile: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}
