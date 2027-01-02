import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith } from '../../../.storybook/mocks/api'
import { importListsSettings, scrobbleSettings, scrobbleStatus } from '../../../.storybook/mocks/settings/data'
import { needsEntry, needsYouWith } from '../../../.storybook/mocks/operations/needsYou'
import { expectSavedAtOnce, recordServer } from '../../../.storybook/mocks/record'
import type { ImportListSettings, ScrobbleSettings } from '../../api/hooks'
import { ImportListSettingsSection, KavitaCard, ScrobbleSection } from './IntegrationCards'

const meta = {
  component: ScrobbleSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ScrobbleSection>

export default meta
type Story = StoryObj<typeof meta>

async function openSendUpdates(canvas: ReturnType<typeof within>, userEvent: { click: (element: Element) => Promise<void> }) {
  const row = await canvas.findByRole('button', { name: /^Send updates/ })
  await waitFor(() => expect(row).toBeEnabled())
  await userEvent.click(row)
}

// Away from every default the server falls back to, so a save that drops a field is caught.
const trackers = recordServer<ScrobbleSettings>('/settings/scrobble', {
  ...scrobbleSettings,
  malClientId: '7731',
  intervalMinutes: 45,
  planToRead: true,
  libraryIds: '1,4',
})
const onTrackers = { parameters: { msw: settingsMsw(...trackers.handlers) }, beforeEach: trackers.reset }

/** The answer waits until it is let go, so there is time to type on. */
let letGo = () => {}

export const TypedOnWhileItSaves: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/scrobble'), () => HttpResponse.json({ ...scrobbleSettings, intervalMinutes: 45 })),
      http.put(api('/settings/scrobble'), async ({ request }) => {
        const body = await request.json()
        await new Promise<void>((resolve) => (letGo = resolve))
        return HttpResponse.json(body as object)
      }),
    ),
  },
  beforeEach: () => {
    letGo = () => {}
  },
  play: async ({ canvas, userEvent }) => {
    await openSendUpdates(canvas, userEvent)
    const interval = await canvas.findByRole('textbox', { name: 'Sync interval (minutes)' })
    await waitFor(() => expect(interval).toHaveValue('45'))
    await userEvent.clear(interval)
    await userEvent.type(interval, '60')
    const save = canvas.getByRole('button', { name: 'Save' })
    await userEvent.click(save)
    await waitFor(() => expect(save).toHaveAttribute('data-loading', 'true'))
    await userEvent.type(interval, '0')
    letGo()
    await waitFor(() => expect(save).not.toHaveAttribute('data-loading'))
    await expect(interval).toHaveValue('600')
    await expect(canvas.getByText('Sync interval (minutes) is not saved')).toBeVisible()
  },
}

const lists = recordServer<ImportListSettings>('/settings/importlists', { enabled: false, intervalMinutes: 90 })
const onLists = { parameters: { msw: settingsMsw(...lists.handlers) }, beforeEach: lists.reset }

export const TrackersAdmin: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    const clientId = await canvas.findAllByRole('textbox', { name: 'Client ID' })
    await waitFor(() => expect(clientId[0]).toHaveValue('48211'))
    await expect(canvas.getByRole('button', { name: 'Send updates Every 30 minutes' })).toBeVisible()
    await openSendUpdates(canvas, userEvent)
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Sync interval (minutes)' })).toHaveValue('30'))
  },
}

export const TrackersSecretSaved: Story = {
  play: async ({ canvas, userEvent }) => {
    // The server never sends a client secret back; a stored one shows as a placeholder only.
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    const [anilistSecret] = await canvas.findAllByLabelText('Client secret')
    await expect(anilistSecret).toHaveValue('')
    await expect(anilistSecret).toHaveAttribute('placeholder', 'Saved')
    // Typing and deleting again leaves the stored secret alone: nothing to save.
    await userEvent.type(anilistSecret, 'x')
    await expect(await canvas.findByText('AniList is not saved')).toBeVisible()
    await userEvent.clear(anilistSecret)
    await waitFor(() => expect(canvas.queryByText('AniList is not saved')).toBeNull())
    await userEvent.click(canvas.getByRole('button', { name: /^MyAnimeList/ }))
    // MAL has none stored, so its field has no placeholder.
    await waitFor(() =>
      expect(canvas.getAllByLabelText('Client secret').some((field) => !field.hasAttribute('placeholder'))).toBe(true),
    )
  },
}

export const TrackersReader: Story = {
  parameters: {
    auth: 'reader',
    msw: settingsMsw(http.get(api('/settings/scrobble'), () => HttpResponse.json({ ...scrobbleSettings, isAdmin: false }))),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByLabelText('Personal Access Token')).toBeInTheDocument()
    await expect(canvas.queryByRole('textbox', { name: 'Client ID' })).toBeNull()
    await openSendUpdates(canvas, userEvent)
    await expect(await canvas.findByRole('switch', { name: 'Add unread series as plan-to-read' })).toBeInTheDocument()
    await expect(canvas.queryByRole('textbox', { name: 'Sync interval (minutes)' })).toBeNull()
  },
}

/** Not connected yet, and a sign-in that stopped working: both are put right on the Scrobble page. */
export const TrackersConnectedElsewhere: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/scrobble/status'), () =>
        HttpResponse.json({
          ...scrobbleStatus,
          connections: scrobbleStatus.connections.map((c) =>
            c.oAuth ? { ...c, configured: true, connected: false, savedDetails: c.service === 'mal' } : c,
          ),
        }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^AniList.*Not connected/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^MyAnimeList.*Not connected/ })).toBeVisible()
    await expect(canvas.getAllByText('Connect your account on the Scrobble page.')).toHaveLength(2)
  },
}

/** The server says which sign-in ended; a tracker it holds back for says until when. */
export const TrackersSignInEnded: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/scrobble/status'), () =>
        HttpResponse.json({
          ...scrobbleStatus,
          connections: scrobbleStatus.connections.map((c) =>
            c.service === 'anilist'
              ? { ...c, connected: false }
              : c.service === 'kitsu'
                ? { ...c, backOffUntil: new Date(Date.now() + 3_600_000).toISOString() }
                : c,
          ),
        }),
      ),
      ...needsYouWith([
        needsEntry({
          id: 'tracker-signed-out:anilist',
          kind: 'tracker-signed-out',
          area: 'scrobble',
          severity: 'blocked',
          facts: { tracker: 'anilist', name: 'AniList' },
          actions: [],
        }),
      ]),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^AniList.*Sign in again/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Kitsu.*Waits until.*Paused/ })).toBeVisible()
  },
}

export const TrackersEditShowsSave: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Kitsu/ }))
    const email = await canvas.findByRole('textbox', { name: 'Email' })
    await waitFor(() => expect(email).toHaveValue('rin@example.test'))
    await userEvent.type(email, '.au')
    await expect(await canvas.findByText('Kitsu is not saved')).toBeVisible()
  },
}

/** Plan to read saves by itself. A tracker's typed details keep waiting, and go out with Save. */
export const TrackersPlanToReadSavesAtOnce: Story = {
  ...onTrackers,
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Kitsu/ }))
    const email = await canvas.findByRole('textbox', { name: 'Email' })
    await waitFor(() => expect(email).toHaveValue('rin@example.test'))
    await userEvent.type(email, '.au')
    await openSendUpdates(canvas, userEvent)
    await expectSavedAtOnce(
      { canvas, userEvent },
      trackers,
      async () => userEvent.click(await canvas.findByRole('switch', { name: 'Add unread series as plan-to-read' })),
      { planToRead: false },
    )
    await expect(canvas.getByText('Kitsu is not saved')).toBeVisible()
    const before = trackers.stored()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(trackers.sent[2]).toEqual({ ...before, kitsuEmail: 'rin@example.test.au' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}

export const TrackersPlanToReadNotSaved: Story = {
  ...onTrackers,
  play: async ({ canvas, userEvent }) => {
    await openSendUpdates(canvas, userEvent)
    const toggle = await canvas.findByRole('switch', { name: 'Add unread series as plan-to-read' })
    await waitFor(() => expect(toggle).toBeChecked())
    trackers.fail()
    await userEvent.click(toggle)
    await expect(await canvas.findByText('Not saved. The disk is full')).toBeVisible()
    await expect(toggle).toBeChecked()
  },
}

export const TrackersPlanToRead: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/settings/scrobble'), () => HttpResponse.json({ ...scrobbleSettings, planToRead: true }))),
  },
  play: async ({ canvas, userEvent }) => {
    await openSendUpdates(canvas, userEvent)
    const toggle = await canvas.findByRole('switch', { name: /^Add unread series as plan-to-read/ })
    await waitFor(() => expect(toggle).toBeChecked())
  },
}

export const KavitaConnected: Story = {
  render: () => <KavitaCard />,
  play: async ({ canvas }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:5000'))
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Path as Maki sees it' })).toHaveValue('/library'))
    await waitFor(() => expect(canvas.getByLabelText("Attribute Kavita's reading to")).toHaveValue('Maki'))
  },
}

export const KavitaLibraryFilter: Story = {
  render: () => <KavitaCard />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Manga')).toBeVisible()
  },
}

export const KavitaNotSetUp: Story = {
  render: () => <KavitaCard />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/kavita'), () =>
        HttpResponse.json({ url: null, apiKey: null, pathMapFrom: null, pathMapTo: null, userId: null }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Set up the Kavita connection above to pick libraries.')).toBeVisible()
  },
}

export const KavitaLibrariesUnavailable: Story = {
  render: () => <KavitaCard />,
  parameters: {
    msw: settingsMsw(http.get(api('/settings/kavita/libraries'), () => failWith(502, 'Kavita did not answer.'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Could not load libraries from Kavita/)).toBeVisible()
    // The picked library keeps the name Kavita last gave it.
    await expect(await canvas.findByText('Manga')).toBeVisible()
  },
}

export const KavitaTestConnection: Story = {
  render: () => <KavitaCard />,
  play: async ({ canvas, userEvent }) => {
    const url = await canvas.findByRole('textbox', { name: 'URL' })
    await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:5000'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Test' }))
    await expect(await within(document.body).findByText('Kavita is reachable')).toBeVisible()
  },
}

export const ImportListsAdmin: Story = {
  render: () => <ImportListSettingsSection />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('switch', { name: 'Enable import lists for everyone' })).toBeInTheDocument()
    await expect(await canvas.findByText(/could not be matched and (was|were) not added/)).toBeVisible()
  },
}

export const ImportListsReader: Story = {
  render: () => <ImportListSettingsSection />,
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/could not be matched and (was|were) not added/)).toBeVisible()
    await expect(canvas.queryByRole('switch', { name: 'Enable import lists for everyone' })).toBeNull()
  },
}

export const ImportListsDisabledInstanceWide: Story = {
  render: () => <ImportListSettingsSection />,
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/importlists'), () => HttpResponse.json({ ...importListsSettings, enabled: false })),
    ),
  },
  play: async ({ canvas }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Enable import lists for everyone' })
    await waitFor(() => expect(toggle).not.toBeChecked())
  },
}

/** The switch saves by itself; the interval waits for Save. */
export const ImportListsSave: Story = {
  ...onLists,
  render: () => <ImportListSettingsSection />,
  play: async ({ canvas, userEvent }) => {
    const interval = await canvas.findByRole('textbox', { name: 'Sync interval (minutes)' })
    await waitFor(() => expect(interval).toHaveValue('90'))
    await userEvent.clear(interval)
    await userEvent.type(interval, '120')
    const toggle = canvas.getByRole('switch', { name: 'Enable import lists for everyone' })
    await expectSavedAtOnce({ canvas, userEvent }, lists, () => userEvent.click(toggle), { enabled: true })
    await expect(canvas.getByText('Sync interval (minutes) is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(lists.sent[2]).toEqual({ enabled: false, intervalMinutes: 120 }))
  },
}
