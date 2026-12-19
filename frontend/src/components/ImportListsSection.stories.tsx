import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { importListsStatus } from '../../.storybook/mocks/settings/data'
import { bodyOf, clickBtn, isEnabled, noRole, noText, openDialog, seeRoles, seeText, textPlay, withMaxWidth } from '../../.storybook/storyHelpers'
import { ImportListsSection } from './ImportListsSection'

const withLists = (patch: Partial<typeof importListsStatus>) => settingsMsw(getJson('/importlists', { ...importListsStatus, ...patch }))
const meta = {
  component: ImportListsSection, tags: ['ai-generated'], decorators: [withMaxWidth(860)],
  parameters: { layout: 'padded', msw: settingsMsw() },
} satisfies Meta<typeof ImportListsSection>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const aniListStory = (run: (ctx: PlayCtx) => Promise<void>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra, play: async (ctx) => { await clickBtn(ctx.canvas, ctx.userEvent, /^AniList/); await run(ctx) },
})

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, /^Not connected: .*MyAnimeList/, '1 list entry could not be matched and was not added to the library.')
    await expect(canvas.getByRole('link', { name: 'Connect one on the Scrobble page' })).toHaveAttribute('href', '/scrobble')
    await noText(canvas, 'Cloudless Archipelago')
    await seeText(await openDialog(canvas, userEvent, 'Review', 'Not matched or ignored'), 'Cloudless Archipelago')
  },
}
export const ConnectedTrackerControls = aniListStory(async ({ canvas }) => {
  await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Max per run' })).toHaveValue('25'))
  await seeRoles(canvas, 'button', 'Run now', 'Sync everything')
})
export const SyncEverythingConfirm = aniListStory(async ({ canvas, canvasElement, userEvent }) => {
  await clickBtn(canvas, userEvent, 'Sync everything')
  const dialog = await bodyOf(canvasElement).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  await seeText(within(dialog), 'Sync everything from AniList?')
})
export const RunNow = aniListStory(async ({ canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Run now'); await isEnabled(canvas, 'button', 'Run now') })
export const ReaderFilesRequests = aniListStory(async ({ canvas }) => { await seeText(canvas, 'Entries are filed as requests for an admin to approve.') }, { parameters: { auth: 'reader' } })

let lastEntryRetried = false
export const ResolvingTheLastEntryClosesTheReview: Story = {
  beforeEach: () => { lastEntryRetried = false },
  parameters: {
    msw: settingsMsw(
      getJson('/importlists', () => ({ ...importListsStatus, skipped: lastEntryRetried ? [] : importListsStatus.skipped.filter((s) => s.reason === 'Unmatched').slice(0, 1) })),
      http.delete(api('/importlists/skipped/:id'), () => { lastEntryRetried = true; return new HttpResponse(null, { status: 204 }) }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await clickBtn(await openDialog(canvas, userEvent, 'Review', 'Not matched or ignored'), userEvent, 'Retry')
    await waitFor(() => { expect(bodyOf().queryByRole('dialog', { name: 'Not matched or ignored' })).toBeNull(); expect(canvas.queryByRole('button', { name: 'Review' })).toBeNull() })
  },
}
export const NothingSkipped: Story = {
  parameters: { msw: withLists({ skipped: [] }) },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^AniList/ })).toBeVisible())
    await noText(canvas, 'Not matched or ignored')
    await noRole(canvas, 'button', 'Review')
  },
}
export const TurnedOffForInstance: Story = { parameters: { msw: withLists({ enabled: false }) }, play: textPlay('Import lists are turned off for this instance.') }
export const Loading: Story = { parameters: { msw: settingsMsw(getHang('/importlists')) } }
export const LoadFailed: Story = { parameters: { msw: settingsMsw(getFail('/importlists', 500)) } }
export const OnlyIgnored: Story = {
  parameters: { msw: withLists({ skipped: [{ id: 7, service: 'anilist', remoteId: '6001', title: 'Paper Lantern Days', reason: 'Ignored', createdAt: new Date().toISOString() }] }) },
  play: async ({ canvas }) => {
    await seeText(canvas, '1 list entry is ignored.')
    await noText(canvas, 'Not matched or ignored')
    await expect(canvas.getByRole('button', { name: 'Review' })).toBeVisible()
  },
}
