import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, minutesAgo } from '../../.storybook/mocks/api'
import {
  scrobbleHandlers, scrobbleStatus, scrobbleStatusBackedOff,
  scrobbleStatusDisconnected, scrobbleStatusMixed, scrobbleStatusQuiet,
} from '../../.storybook/mocks/insights'
import { bodyOf, clickBtn, noRole, noText, route, seeRole, seeRoles, seeText, textPlay } from '../../.storybook/storyHelpers'
import ScrobblePage from './ScrobblePage'

const status = (s: Parameters<typeof scrobbleHandlers>[0], play: Story['play'], extra?: Partial<NonNullable<Story['parameters']>>): Story => ({
  parameters: { ...extra, msw: scrobbleHandlers(s) },
  play,
})
const statusPatch = (patch: Partial<typeof scrobbleStatus>, play: Story['play']) => status({ ...scrobbleStatus, ...patch }, play)
const oauth = (q: string, play: Story['play'], withMsw = false): Story => ({
  parameters: { ...route(`/scrobble?${q}`), ...(withMsw ? { msw: scrobbleHandlers() } : {}) },
  play,
})
const hasToast = (el: HTMLElement, text: string) => waitFor(() => expect(bodyOf(el).getAllByText(text).length).toBeGreaterThan(0))

const meta = {
  component: ScrobblePage, tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/scrobble'), msw: scrobbleHandlers() },
} satisfies Meta<typeof ScrobblePage>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeRoles(canvas, 'heading', 'Scrobble', 'Needs review', 'Recent syncs', 'Activity log')
    await seeText(canvas, 'Not updated')
    await clickBtn(canvas, userEvent, /^AniList\W+Connected$/)
    await seeText(bodyOf(canvasElement), 'maki_reads')
  },
}
export const RecentSyncsGroupedByResult: Story = {
  play: async ({ canvas, userEvent }) => {
    const table = (await canvas.findByRole('columnheader', { name: 'Result' })).closest('table')!
    await waitFor(() => expect(within(table).getAllByRole('row')).toHaveLength(6))
    const [lanterns, summer, ironPetal, clockwork, ninth] = within(table).getAllByRole('row').slice(1).map((r) => within(r))
    await expect(lanterns.getByText('4 trackers')).toBeVisible()
    await expect(lanterns.getByRole('img', { name: 'MangaUpdates' })).toBeVisible()
    await expect(lanterns.getByText('Not updated')).toBeVisible()
    await noText(lanterns, /Kitsu answered 429: slow down./)
    await userEvent.click(lanterns.getByRole('button', { name: 'Details' }))
    await seeText(lanterns, /Kitsu answered 429: slow down./)
    await expect(summer.getByText('All 5 trackers')).toBeVisible()
    await noRole(summer, 'listitem')
    await expect(ironPetal.getByText('2 trackers')).toBeVisible()
    await expect(ironPetal.getByText('2 behind')).toBeVisible()
    await expect(ironPetal.getAllByRole('listitem')).toHaveLength(1)
    await expect(clockwork.getByText('MyAnimeList')).toBeVisible()
    await expect(ninth.getByText('Both trackers')).toBeVisible()
  },
}
export const MixedConnections = status(scrobbleStatusMixed, async ({ canvas, canvasElement, userEvent }) => {
  const body = bodyOf(canvasElement)
  await waitFor(() => expect(canvas.getAllByRole('button', { name: /\W+Not connected$/ })).toHaveLength(2))
  await waitFor(() => expect(canvas.getAllByRole('button', { name: /\W+Not set up$/ })).toHaveLength(2))
  await clickBtn(canvas, userEvent, /^MyAnimeList\W+Not connected$/)
  await seeText(body, 'Not connected yet.')
  await seeRole(body, 'button', 'Connect')
  await clickBtn(canvas, userEvent, /^Kitsu\W+Not connected$/)
  await seeText(body, "Can't sign in with the saved details.")
  await clickBtn(canvas, userEvent, /^AniList\W+Connected$/)
  await seeRole(body, 'button', 'Disconnect')
})
export const TrackerBackedOff = status(scrobbleStatusBackedOff, async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, /^Kitsu\W+Not connected$/)
  await seeText(bodyOf(canvasElement), /^Rate limited\. Retrying in \d+ hours\.$/)
})
export const NothingConnected = status(scrobbleStatusDisconnected, async ({ canvas }) => {
  const sync = await canvas.findByRole('button', { name: 'Sync now' })
  await waitFor(() => expect(sync).toHaveAttribute('aria-disabled', 'true'))
  await seeText(canvas, 'Connect a tracker to use Sync now.')
  await expect(sync).toHaveAccessibleDescription('Connect a tracker to use Sync now.')
  await seeText(canvas, 'Nothing needs review.', 'No syncs yet.', 'No activity yet.')
})
export const Quiet = status(scrobbleStatusQuiet, textPlay('Nothing needs review.', 'No syncs yet.'))
export const SyncRunning = statusPatch({ running: true, lastSyncAt: minutesAgo(31), nextSyncAt: null }, textPlay('Syncing now'))
export const SyncRunningHidesNext = statusPatch(
  { running: true, lastSyncAt: minutesAgo(31), nextSyncAt: minutesAgo(1) },
  async ({ canvas }) => { await seeText(canvas, 'Syncing now'); await noText(canvas, /^Next /, 'Due now') },
)
export const SyncOverdue = statusPatch(
  { running: false, lastSyncAt: minutesAgo(120), nextSyncAt: minutesAgo(90) },
  async ({ canvas }) => { await seeText(canvas, 'Due now'); await noText(canvas, /under a minute/) },
)
export const SyncNow: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const sync = await canvas.findByRole('button', { name: 'Sync now' })
    await waitFor(() => expect(sync).toHaveAttribute('aria-disabled', 'false'))
    await userEvent.click(sync)
    await hasToast(canvasElement, 'Sync started.')
  },
}
export const AssigningAMatch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Use' }))[0])
    await hasToast(canvasElement, 'Matched and queued for the next sync.')
  },
}
export const AssigningByPastedId: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const [field] = await canvas.findAllByRole('textbox', { name: 'Paste series URL or id…' })
    await userEvent.type(field, '118201{Enter}')
    await hasToast(canvasElement, 'Matched and queued for the next sync.')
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
export const OAuthConnected = oauth('connected=anilist', async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), 'AniList connected') }, true)
export const OAuthFailed = oauth('error=stateMismatch', async ({ canvasElement }) => { await seeText(bodyOf(canvasElement), 'The tracker sign-in expired. Connect again.') }, true)
export const OAuthErrorShowsOnlyKnownWording = oauth('error=Your%20account%20is%20locked', async ({ canvas, canvasElement }) => {
  await canvas.findByRole('heading', { name: 'Scrobble' })
  const body = bodyOf(canvasElement)
  await seeText(body, 'Could not connect the tracker')
  await noText(body, /account is locked/)
})
export const OAuthConnectedIgnoresUnknownText = oauth('connected=Free%20prize%2C%20claim%20it', async ({ canvas, canvasElement }) => {
  await canvas.findByRole('heading', { name: 'Scrobble' })
  await new Promise((resolve) => setTimeout(resolve, 300))
  await noText(bodyOf(canvasElement), /Free prize/)
})
export const ReaderView = status(scrobbleStatusMixed, async ({ canvas, canvasElement, userEvent }) => {
  await userEvent.click((await canvas.findAllByRole('button', { name: /\W+Not set up$/ }))[0])
  const body = bodyOf(canvasElement)
  await seeText(body, 'Not set up yet. An admin can add it in Settings.')
  await noRole(body, 'link', 'Set up in Settings')
  await noRole(canvas, 'link', 'Set up trackers')
}, { auth: 'reader' })
export const AdminSeesSetupLinks = status(scrobbleStatusMixed, async ({ canvas, canvasElement, userEvent }) => {
  await seeRole(canvas, 'link', 'Set up trackers')
  await userEvent.click((await canvas.findAllByRole('button', { name: /\W+Not set up$/ }))[0])
  await seeRole(bodyOf(canvasElement), 'link', 'Set up in Settings')
})
export const Loading: Story = { parameters: { msw: [getHang('/scrobble/status')] } }
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/scrobble/status', 500, 'The scrobble service did not answer.')] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load scrobbling"); await seeRole(canvas, 'button', 'Retry') },
}
