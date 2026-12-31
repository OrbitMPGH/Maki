import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { AfterSignIn } from '../../../../.storybook/AfterSignIn'
import { api } from '../../../../.storybook/mocks/api'
import { settingsMsw } from '../../../../.storybook/mocks/settings'
import { scrobbleSettings, scrobbleStatus, sources } from '../../../../.storybook/mocks/settings/data'
import { onPhone } from '../../../../.storybook/phone'
import SettingsPage from '../../SettingsPage'
import { NewSettingsContext } from '../newSettings'
import { Layout } from './IntegrationsTabLayout'

const at = (address: string) => ({ router: { path: '/settings', initialEntries: [address] } })

const meta = {
  title: 'pages/settings/tabs/IntegrationsTab',
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at('/settings?tab=integrations'), msw: settingsMsw() },
  render: () => (
    <AfterSignIn>
      <SettingsPage />
    </AfterSignIn>
  ),
} satisfies Meta

export default meta
type Story = StoryObj<typeof meta>
type Canvas = ReturnType<typeof within>

/** A row of a section. The list of cards beside them has buttons with the same names. */
const rowOf = (canvas: Canvas, name: RegExp) =>
  waitFor(() => {
    const row = canvas.queryAllByRole('button', { name }).find((button: HTMLElement) => button.closest('.settings-group'))
    if (!row || row.matches(':disabled')) throw new Error(`No row ${name}`)
    return row
  })
/** What stands out past the right edge of the screen. */
const tooWide = (canvasElement: HTMLElement) =>
  [...canvasElement.querySelectorAll('.settings-group *')]
    .filter((el) => el.getBoundingClientRect().right > window.innerWidth)
    .map((el) => el.className)

export const AllSetUp: Story = {
  play: async ({ canvas, canvasElement }) => {
    for (const name of ['Reading apps', 'Trackers', 'Notifications']) {
      await expect(await canvas.findByRole('heading', { name })).toBeVisible()
    }
    await rowOf(canvas, /^Kavita.*Connected/)
    await rowOf(canvas, /^Suwayomi.*Connected/)
    await rowOf(canvas, /^AniList Signed in as rin_reads.*Last sync.*Connected/)
    await rowOf(canvas, /^Send updates Every 30 minutes/)
    await rowOf(canvas, /^Import lists 1 waits for a decision ?On, every hour/)
    await rowOf(canvas, /^Phone alerts.*Couldn't send/)
    // No address or key on a closed row.
    await expect(canvasElement.innerText).not.toMatch(/192\.168|suwayomi:4567|kavita-example-key/)
  },
}

export const NothingSetUp: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/connection-tests'), () => HttpResponse.json([])),
      http.get(api('/settings/kavita'), () =>
        HttpResponse.json({ url: null, apiKey: null, pathMapFrom: null, pathMapTo: null, userId: null }),
      ),
      http.get(api('/settings/suwayomi'), () =>
        HttpResponse.json({ url: null, authMode: 'none', username: null, passwordSet: false }),
      ),
      http.get(api('/search/sources'), () => HttpResponse.json(sources.filter((s) => s.provider !== 'suwayomi'))),
      http.get(api('/scrobble/status'), () =>
        HttpResponse.json({
          ...scrobbleStatus,
          lastSyncAt: null,
          connections: scrobbleStatus.connections.map((c) => ({ ...c, configured: false, connected: false, username: null })),
        }),
      ),
      http.get(api('/settings/importlists'), () => HttpResponse.json({ enabled: false, intervalMinutes: 60 })),
      http.get(api('/notifications'), () => HttpResponse.json([])),
    ),
  },
  play: async ({ canvas }) => {
    await rowOf(canvas, /^Kavita.*Not set up/)
    await rowOf(canvas, /^Suwayomi.*Not set up/)
    await rowOf(canvas, /^AniList.*Needs a client ID/)
    await rowOf(canvas, /^Import lists 1 waits for a decision ?Off/)
    await expect(await canvas.findByText('No connections yet')).toBeVisible()
  },
}

/** A key typed into a service that is closed again is still there, and so is one typed into a tracker. */
export const TypedInClosedRows: Story = {
  play: async ({ canvas, userEvent }) => {
    const kavita = await rowOf(canvas, /^Kavita/)
    await userEvent.click(kavita)
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:5000'))
    await userEvent.type(url, '/k')
    await userEvent.click(kavita)
    await rowOf(canvas, /^Kavita.*Not saved/)

    const kitsu = await rowOf(canvas, /^Kitsu/)
    await userEvent.click(kitsu)
    const email = await canvas.findByRole('textbox', { name: 'Email' })
    await userEvent.type(email, '.au')
    await userEvent.click(kitsu)
    await expect(canvas.getByText('Kitsu is not saved')).toBeVisible()

    await userEvent.click(kavita)
    await expect(await canvas.findByRole('textbox', { name: 'URL' })).toHaveValue('http://192.168.1.20:5000/k')
    await userEvent.click(kitsu)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Email' })).toHaveValue('rin@example.test.au'))
  },
}

export const LinkToImportLists: Story = {
  parameters: at('/settings?tab=integrations&s=import-lists'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Back Import lists' })).toBeVisible()
    await expect(await canvas.findByRole('switch', { name: 'Enable import lists for everyone' })).toBeInTheDocument()
  },
}

/** One new control in each card that has a page. */
export const NewInside: Story = {
  parameters: at('/settings'),
  render: () => (
    <div style={{ display: 'grid', gap: 32, maxWidth: 1000, padding: 24 }}>
      <NewSettingsContext value={new Set(['import-lists', 'suwayomi'])}>
        <Layout />
      </NewSettingsContext>
    </div>
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, /^Import lists New/)).toBeVisible()
    await expect(await rowOf(canvas, /^Suwayomi New/)).toBeVisible()
  },
}

export const Phone: Story = {
  ...onPhone(),
  play: async ({ canvas, canvasElement }) => {
    await rowOf(canvas, /^Kavita.*Connected/)
    await expect(tooWide(canvasElement)).toEqual([])
  },
}

/** A member has the trackers and import lists, without what belongs to the server. */
export const Member: Story = {
  parameters: {
    auth: 'reader',
    msw: settingsMsw(http.get(api('/settings/scrobble'), () => HttpResponse.json({ ...scrobbleSettings, isAdmin: false }))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Trackers' })).toBeVisible()
    await rowOf(canvas, /^Send updates Only series you have read/)
    await rowOf(canvas, /^Import lists 1 waits for a decision ?From 1 tracker/)
    await expect(canvas.queryByRole('heading', { name: 'Reading apps' })).toBeNull()
  },
}
