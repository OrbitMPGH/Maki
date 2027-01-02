import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, minutesAgo, neverResolve } from '../../.storybook/mocks/api'
import {
  scrobbleStanding,
  scrobbleStandingEmpty,
  scrobbleStatus,
  scrobbleStatusBackedOff,
  scrobbleStatusDisconnected,
  scrobbleHandlers,
  scrobbleStatusMixed,
  scrobbleStatusQuiet,
} from '../../.storybook/mocks/insights'
import ScrobblePage from './ScrobblePage'

const meta = {
  component: ScrobblePage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { initialEntries: ['/scrobble'] }, msw: scrobbleHandlers() },
} satisfies Meta<typeof ScrobblePage>

export default meta
type Story = StoryObj<typeof meta>

const card = async (canvas: Parameters<NonNullable<Story['play']>>[0]['canvas'], name: string) =>
  within(await canvas.findByRole('listitem', { name }))

export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'Scrobble' })).toBeVisible()
    const anilist = await card(canvas, 'AniList')
    await expect(await anilist.findByText('In step')).toBeVisible()
    await expect(anilist.getByText('86 of 86')).toBeVisible()
    await expect(anilist.getByText('maki_reads')).toBeVisible()
    await expect(await (await card(canvas, 'MyAnimeList')).findByText('2 not found')).toBeVisible()
    await expect(await (await card(canvas, 'Kitsu')).findByText('1 not updated')).toBeVisible()
    await expect(await (await card(canvas, 'MangaBaka')).findByText('3 to send')).toBeVisible()
    const off = await card(canvas, 'MangaUpdates')
    await expect(await off.findByText('Reading sync is off')).toBeVisible()
    await expect(off.queryByText(/ of /)).toBeNull()
    await expect(await (await card(canvas, 'Kavita')).findByText('69 series you read there go to your trackers')).toBeVisible()
    await expect(canvas.getByRole('heading', { name: 'Needs review' })).toBeVisible()
    await expect(canvas.getByRole('heading', { name: 'Lately sent' })).toBeVisible()
    await expect(canvas.getByRole('heading', { name: 'Syncs' })).toBeVisible()
    // Every tracker is connected.
    await expect(canvas.queryByRole('list', { name: 'Also works with' })).toBeNull()

    await userEvent.click(anilist.getByRole('button', { name: 'Actions for AniList' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Open tracker settings' })).toBeVisible()
    await expect(body.getByRole('menuitem', { name: 'Disconnect' })).toBeVisible()
  },
}

/**
 * A row carries the icons of the trackers in step, and pale ones where nothing went. One that lags or failed
 * stands only on its own line under the row, with what differs.
 */
export const LatelySent: Story = {
  play: async ({ canvas, userEvent }) => {
    const table = (await canvas.findByRole('columnheader', { name: /^Sent/ })).closest('table')!
    await waitFor(() => expect(within(table).getAllByRole('row')).toHaveLength(6))
    const [lanterns, summer, ironPetal, clockwork] = within(table).getAllByRole('row').slice(1).map((r) => within(r))
    await expect(lanterns.getByRole('img', { name: 'MangaUpdates' })).toBeVisible()
    await expect(lanterns.getAllByRole('img', { name: /Kitsu/ })).toHaveLength(1)
    await expect(lanterns.getByText('Not updated')).toBeVisible()
    await expect(lanterns.queryByText(/Kitsu answered 429: slow down./)).toBeNull()
    await userEvent.click(lanterns.getByRole('button', { name: 'Details' }))
    await expect(await lanterns.findByText(/Kitsu answered 429: slow down./)).toBeVisible()
    await expect(summer.getAllByRole('img')).toHaveLength(5)
    await expect(summer.queryByRole('img', { name: /^Not sent to/ })).toBeNull()
    await expect(summer.queryByRole('listitem')).toBeNull()
    await expect(ironPetal.getByText('2 behind')).toBeVisible()
    await expect(ironPetal.getAllByRole('listitem')).toHaveLength(1)
    await expect(clockwork.getAllByRole('img', { name: /^Not sent to/ })).toHaveLength(4)
  },
}

/** On a phone a tracker is one line, and its account, count and last send open under it. */
export const Phone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, userEvent }) => {
    const anilist = await card(canvas, 'AniList')
    const line = await anilist.findByRole('button', { name: /AniList.*In step/ })
    await expect(line).toHaveAttribute('aria-expanded', 'false')
    await expect(await anilist.findByText('86 of 86')).not.toBeVisible()
    await userEvent.click(line)
    await waitFor(() => expect(anilist.getByText('86 of 86')).toBeVisible())
    await expect(anilist.getByText('maki_reads')).toBeVisible()
  },
}

/** One tracker connected, one never signed in, one refusing the saved details, two not set up. */
export const MixedConnections: Story = {
  parameters: { msw: scrobbleHandlers(scrobbleStatusMixed) },
  play: async ({ canvas }) => {
    await expect(await (await card(canvas, 'Kitsu')).findByText("Can't sign in")).toBeVisible()
    const others = within(await canvas.findByRole('list', { name: 'Also works with' }))
    await expect(others.getAllByRole('listitem')).toHaveLength(3)
    await expect(others.getByRole('button', { name: 'Connect MyAnimeList' })).toBeVisible()
    await expect(others.getByRole('link', { name: 'Connect MangaBaka' })).toHaveAttribute('href', '/settings?tab=integrations&s=scrobbling')
    await expect(others.getByRole('link', { name: 'Connect Kavita' })).toHaveAttribute('href', '/settings?tab=integrations&s=kavita')
  },
}

const disconnected = fn()

/** A sign-in the site let go of can be renewed or given up. */
export const SignedOutTracker: Story = {
  beforeEach: () => {
    disconnected.mockClear()
  },
  parameters: {
    msw: [
      http.post(api('/scrobble/auth/mal/disconnect'), () => {
        disconnected()
        return HttpResponse.json({ message: 'Disconnected.' })
      }),
      ...scrobbleHandlers({
        ...scrobbleStatusMixed,
        connections: scrobbleStatusMixed.connections.map((c) => (c.service === 'mal' ? { ...c, savedDetails: true } : c)),
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const mal = await card(canvas, 'MyAnimeList')
    await expect(await mal.findByText('Signed out')).toBeVisible()
    await expect(await mal.findByText('2 series wait')).toBeVisible()
    await userEvent.click(mal.getByRole('button', { name: 'Actions for MyAnimeList' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Sign in again' })).toBeVisible()
    await userEvent.click(body.getByRole('menuitem', { name: 'Disconnect' }))
    await waitFor(() => expect(disconnected).toHaveBeenCalledOnce())
  },
}

/** A rate limited tracker says until when, measured from the instant the server sent. */
export const TrackerBackedOff: Story = {
  parameters: {
    msw: scrobbleHandlers(scrobbleStatusBackedOff, {
      ...scrobbleStanding,
      trackers: scrobbleStanding.trackers.map((s) => (s.service === 'kitsu' ? { ...s, failed: 0, toSend: 1 } : s)),
    }),
  },
  play: async ({ canvas }) => {
    await expect(await (await card(canvas, 'Kitsu')).findByText(/^Busy until \d+:\d+/)).toBeVisible()
  },
}

/** Without a tracker the page starts with what there is to connect, and has no empty lists under it. */
export const NothingConnected: Story = {
  parameters: { msw: scrobbleHandlers(scrobbleStatusDisconnected, scrobbleStandingEmpty) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Connect a tracker and Maki sends it what you read' })).toBeVisible()
    await expect(canvas.getAllByRole('link', { name: /^Connect / })).toHaveLength(6)
    await expect(canvas.queryByRole('button', { name: 'Sync now' })).toBeNull()
    await expect(canvas.queryByRole('heading', { name: 'Needs review' })).toBeNull()
    await expect(canvas.queryByRole('heading', { name: 'Lately sent' })).toBeNull()
  },
}

export const Quiet: Story = {
  parameters: { msw: scrobbleHandlers(scrobbleStatusQuiet, scrobbleStandingEmpty) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No syncs yet.')).toBeVisible()
    await expect(await (await card(canvas, 'AniList')).findByText('Nothing to send yet')).toBeVisible()
    await expect(canvas.getAllByText('Nothing sent yet').at(-1)).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Needs review' })).toBeNull()
  },
}

/** What the last syncs sent, and today's log behind a button. */
export const SyncsAndTheLog: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('img', { name: '24 syncs sent 27 updates.' })).toBeVisible()
    await expect(canvas.getByText('Every 30 minutes')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Open the log' }))
    const log = within(await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Sync log' }))
    await expect(await log.findByText('Sync started.')).toBeVisible()
  },
}

/** The counts fail: the cards still say who is connected, and claim nothing more. */
export const CountsFailed: Story = {
  parameters: { msw: [http.get(api('/scrobble/standing'), () => failWith(500)), ...scrobbleHandlers()] },
  play: async ({ canvas }) => {
    await expect(await (await card(canvas, 'AniList')).findByText('maki_reads')).toBeVisible()
    await expect(await canvas.findByText("Couldn't load what was sent", {}, { timeout: 5000 })).toBeVisible()
    await expect(canvas.queryByText('In step')).toBeNull()
  },
}

export const SyncRunning: Story = {
  parameters: {
    msw: [...scrobbleHandlers({ ...scrobbleStatus, running: true, lastSyncAt: minutesAgo(31), nextSyncAt: null })],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Syncing now')).toBeVisible()
  },
}

/** A running sync hides the next one, which is what it is doing. */
export const SyncRunningHidesNext: Story = {
  parameters: {
    msw: [...scrobbleHandlers({ ...scrobbleStatus, running: true, lastSyncAt: minutesAgo(31), nextSyncAt: minutesAgo(1) })],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Syncing now')).toBeVisible()
    await expect(canvas.queryByText(/^Next /)).toBeNull()
    await expect(canvas.queryByText('Due now')).toBeNull()
  },
}

/** A sync whose time has passed reads "Due now", not "Next in under a minute". */
export const SyncOverdue: Story = {
  parameters: {
    msw: [...scrobbleHandlers({ ...scrobbleStatus, running: false, lastSyncAt: minutesAgo(120), nextSyncAt: minutesAgo(90) })],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Due now')).toBeVisible()
    await expect(canvas.queryByText(/under a minute/)).toBeNull()
  },
}

export const SyncNow: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const sync = await canvas.findByRole('button', { name: 'Sync now' })
    await waitFor(() => expect(sync).toBeEnabled())
    await userEvent.click(sync)
    await waitFor(() => expect((within(canvasElement.ownerDocument.body).getAllByText('Sync started.')).length).toBeGreaterThan(0))
  },
}

export const AssigningAMatch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const [firstUse] = await canvas.findAllByRole('button', { name: 'Use' })
    await userEvent.click(firstUse)
    // Notifications outlive a story, so an earlier run's toast can still be on screen.
    await waitFor(() => expect(
      (within(canvasElement.ownerDocument.body).getAllByText('Matched and queued for the next sync.')).length,
    ).toBeGreaterThan(0))
  },
}

export const AssigningByPastedId: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const [field] = await canvas.findAllByRole('textbox', { name: 'Paste series URL or id…' })
    await userEvent.type(field, '118201{Enter}')
    // Notifications outlive a story, so an earlier run's toast can still be on screen.
    await waitFor(() => expect(
      (within(canvasElement.ownerDocument.body).getAllByText('Matched and queued for the next sync.')).length,
    ).toBeGreaterThan(0))
    await waitFor(() => expect(field).toHaveValue(''))
  },
}

export const IgnoringAMatch: Story = {
  play: async ({ canvas, userEvent }) => {
    const [ignore] = await canvas.findAllByRole('button', { name: 'Ignore' })
    await userEvent.click(ignore)
    await waitFor(() => expect(ignore).toBeEnabled())
  },
}

/** The OAuth round trip lands back here with the result in the query string, shown once and then cleared. */
export const OAuthConnected: Story = {
  parameters: { router: { initialEntries: ['/scrobble?connected=anilist'] }, msw: scrobbleHandlers() },
  play: async ({ canvasElement }) => {
    await expect(await within(canvasElement.ownerDocument.body).findByText('AniList connected')).toBeVisible()
  },
}

export const OAuthFailed: Story = {
  parameters: { router: { initialEntries: ['/scrobble?error=stateMismatch'] }, msw: scrobbleHandlers() },
  play: async ({ canvasElement }) => {
    await expect(await within(canvasElement.ownerDocument.body).findByText('The tracker sign-in expired. Connect again.')).toBeVisible()
  },
}

/** The OAuth redirect carries a code; text put in the URL never reaches the toast. */
export const OAuthErrorShowsOnlyKnownWording: Story = {
  parameters: { router: { initialEntries: ['/scrobble?error=Your%20account%20is%20locked'] } },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('heading', { name: 'Scrobble' })
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByText('Could not connect the tracker')).toBeVisible()
    await expect(body.queryByText(/account is locked/)).toBeNull()
  },
}

export const OAuthConnectedIgnoresUnknownText: Story = {
  parameters: { router: { initialEntries: ['/scrobble?connected=Free%20prize%2C%20claim%20it'] } },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('heading', { name: 'Scrobble' })
    await new Promise((resolve) => setTimeout(resolve, 300))
    await expect(within(canvasElement.ownerDocument.body).queryByText(/Free prize/)).toBeNull()
  },
}

/** A non-admin cannot set trackers up, so one that is not set up says who can. */
export const ReaderView: Story = {
  parameters: { auth: 'reader', msw: scrobbleHandlers(scrobbleStatusMixed) },
  play: async ({ canvas }) => {
    const others = within(await canvas.findByRole('list', { name: 'Also works with' }))
    await expect(others.getByText('An admin has to set it up')).toBeVisible()
    await expect(others.queryByRole('link', { name: 'Connect Kavita' })).toBeNull()
    await expect(canvas.queryByRole('link', { name: 'Set up trackers' })).toBeNull()
  },
}

export const AdminSeesSetupLinks: Story = {
  parameters: { msw: scrobbleHandlers(scrobbleStatusMixed) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'Set up trackers' })).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/scrobble/status'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/scrobble/status'), () => failWith(500, 'The scrobble service did not answer.'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load scrobbling")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
