import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { onPhone } from '../../../.storybook/phone'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import SettingsPage from '../../pages/SettingsPage'

const at = (address: string) => ({ router: { path: '/settings', initialEntries: [address] } })

const meta = {
  component: SettingsPage,
  parameters: { layout: 'fullscreen', msw: settingsMsw(), ...at('/settings?find=text') },
} satisfies Meta<typeof SettingsPage>

export default meta
type Story = StoryObj<typeof meta>

/** The settings that match, on their real card, and nothing else of it. */
export const Text: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'Accessibility' })).toBeVisible()
    // Everything it found is on one page of the card, so that page is open.
    await expect(await canvas.findByRole('button', { name: /^Back.*Text/ })).toBeVisible()
    await expect(await canvas.findByText(/size$/)).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Controls/ })).toBeNull()
    await expect(await canvas.findByRole('tab', { name: /Preferences\s*2/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Show all of Accessibility' }))
    await expect(await canvas.findByRole('button', { name: /^Controls/ })).toBeVisible()
  },
}

export const NothingFound: Story = {
  parameters: at('/settings?find=qwertz'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No setting called “qwertz”')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Search everything' })).toBeVisible()
  },
}

/** A member doesn't learn that the admins have a setting for it. */
export const Member: Story = {
  parameters: { auth: 'reader', ...at('/settings?find=cloudflare') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No setting called “cloudflare”')).toBeVisible()
    await expect(canvas.queryByText(/FlareSolverr/)).toBeNull()
  },
}

export const UnsavedWhileSearching: Story = {
  parameters: at('/settings?find=flaresolverr'),
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).not.toHaveValue(''))
    await userEvent.clear(url)
    await userEvent.type(url, 'http://other:8191')
    const search = canvas.getByRole('textbox', { name: 'Find a setting' })
    await userEvent.clear(search)
    await userEvent.type(search, 'naming')
    await expect(await canvas.findByRole('heading', { name: 'Not saved yet' })).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Naming' })).toBeVisible()
    await expect(url).toHaveValue('http://other:8191')
  },
}

/** A setting that stands on a page of its card: the row, and the whole page behind it. */
export const OnAnInnerPage: Story = {
  parameters: at('/settings?find=smart%20download'),
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Smart download/ }))
    await expect(await canvas.findByRole('textbox', { name: 'Chapters to fetch each time' })).toBeVisible()
  },
}

export const Phone: Story = {
  ...onPhone(),
  parameters: { ...onPhone().parameters, ...at('/settings?find=text') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Accessibility' })).toBeVisible()
    await expect(canvas.getByRole('textbox', { name: 'Find a setting' })).toHaveValue('text')
  },
}
