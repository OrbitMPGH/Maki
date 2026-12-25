import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { libraryHandlers } from '../../.storybook/mocks/library'
import { settingsHandlers } from '../../.storybook/mocks/settings'
import SourceDiscoveryAnnouncementModal from './SourceDiscoveryAnnouncementModal'

const TITLE = 'Maki now finds new sources for your library'

const announce = (appearance: boolean, sourceDiscovery: boolean) =>
  http.get(api('/settings/announcements'), () =>
    HttpResponse.json({ language: false, appearance, sourceDiscovery }),
  )

const meta = {
  component: SourceDiscoveryAnnouncementModal,
  tags: ['ai-generated'],
  parameters: { msw: [announce(false, true), ...libraryHandlers, ...settingsHandlers] },
} satisfies Meta<typeof SourceDiscoveryAnnouncementModal>

export default meta
type Story = StoryObj<typeof meta>

export const Pending: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: TITLE })
    await waitFor(() => expect(dialog).toBeVisible())
    await expect(within(dialog).getByText('Found later')).toBeVisible()
    await waitFor(() => expect(within(dialog).getByRole('switch', { name: /^Look for new sources/ })).toBeChecked())
  },
}

export const SwitchOff: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: TITLE })
    const toggle = await within(dialog).findByRole('switch', { name: /^Look for new sources/ })
    await waitFor(() => expect(toggle).toBeEnabled())
    await userEvent.click(toggle)
    await waitFor(() => expect(toggle).not.toBeChecked())
    await expect(await within(dialog).findByText('Off. You can turn it back on in Settings, Downloads.')).toBeVisible()
  },
}

const seenPosts: string[] = []

export const GotItMarksItSeen: Story = {
  parameters: {
    msw: [
      announce(false, true),
      http.post(api('/settings/announcements/:key/seen'), ({ params }) => {
        seenPosts.push(String(params.key))
        return new HttpResponse(null, { status: 204 })
      }),
      ...libraryHandlers,
      ...settingsHandlers,
    ],
  },
  play: async ({ canvasElement, userEvent }) => {
    seenPosts.length = 0
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: TITLE })
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Got it' }))
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull())
    await waitFor(() => expect(seenPosts).toEqual(['sourceDiscovery']))
  },
}

export const StaysOpenWhenTheSwitchFailsToSave: Story = {
  parameters: {
    msw: [
      announce(false, true),
      http.put(api('/settings/download'), async () => {
        await delay(400)
        return new HttpResponse(null, { status: 500 })
      }),
      ...libraryHandlers,
      ...settingsHandlers,
    ],
  },
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: TITLE })
    const toggle = await within(dialog).findByRole('switch', { name: /^Look for new sources/ })
    await userEvent.click(toggle)
    await waitFor(() => expect(toggle).not.toBeChecked())
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(toggle).toBeChecked())
    await expect(dialog).toBeVisible()
  },
}

export const SettingFailsToLoad: Story = {
  parameters: {
    msw: [
      announce(false, true),
      http.get(api('/settings/download'), () => new HttpResponse(null, { status: 500 })),
      ...libraryHandlers,
      ...settingsHandlers,
    ],
  },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: TITLE })
    await expect(await within(dialog).findByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(within(dialog).queryByRole('switch')).toBeNull()
  },
}

export const WaitsForAppearanceNotice: Story = {
  parameters: { msw: [announce(true, true)] },
  play: async ({ canvasElement }) => {
    await new Promise((resolve) => setTimeout(resolve, 150))
    await expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull()
  },
}
