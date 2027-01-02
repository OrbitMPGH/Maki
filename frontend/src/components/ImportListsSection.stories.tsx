import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { importListsStatus } from '../../.storybook/mocks/settings/data'
import { ImportListsSection } from './ImportListsSection'

const meta = {
  component: ImportListsSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof ImportListsSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText(/^Not connected: .*MyAnimeList/)).toBeVisible()
    await expect(canvas.getByRole('link', { name: 'Connect one on the Scrobble page' })).toHaveAttribute('href', '/scrobble')
    // Unmatched entries are a warning, and open in a modal from their count.
    await expect(await canvas.findByText('1 list entry could not be matched and was not added to the library.')).toBeVisible()
    await expect(canvas.queryByText('Cloudless Archipelago')).toBeNull()
    await userEvent.click(await canvas.findByRole('button', { name: 'Review' }))
    const modal = within(await within(document.body).findByRole('dialog', { name: 'Not matched or ignored' }))
    await expect(await modal.findByText('Cloudless Archipelago')).toBeVisible()
  },
}

export const ConnectedTrackerControls: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    await expect(within(canvas.getByRole('group', { name: 'Max per run' })).getByText('25')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Run now' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Sync everything' })).toBeVisible()
  },
}

const sentPrefs: unknown[] = []
let refusePrefs = false
/** What the server holds for AniList: the last save it took. */
let storedPrefs: object = importListsStatus.trackers[0].prefs
const prefsMsw = settingsMsw(
  http.get(api('/importlists'), () => {
    const [anilist, ...others] = importListsStatus.trackers
    return HttpResponse.json({ ...importListsStatus, trackers: [{ ...anilist, prefs: storedPrefs }, ...others] })
  }),
  http.put(api('/importlists/prefs'), async ({ request }) => {
    const sent = (await request.json()) as object
    sentPrefs.push(sent)
    if (refusePrefs) return failWith(500, 'The disk is full')
    storedPrefs = sent
    return new HttpResponse(null, { status: 204 })
  }),
)
const anilistPrefs = { service: 'anilist', ...importListsStatus.trackers[0].prefs }

/** Each row sends the tracker's whole record with its own field changed. */
export const TrackerRowsSaveAtOnce: Story = {
  parameters: { msw: prefsMsw },
  beforeEach: () => {
    sentPrefs.length = 0
    storedPrefs = importListsStatus.trackers[0].prefs
    refusePrefs = false
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    const more = within(canvas.getByRole('group', { name: 'Max per run' })).getByRole('button', { name: 'Increase' })
    await userEvent.click(more)
    await userEvent.click(more)
    await waitFor(() => expect(sentPrefs).toEqual([{ ...anilistPrefs, maxPerRun: 27 }]))
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(sentPrefs[1]).toEqual(anilistPrefs))
  },
}

export const TrackerRowNotSaved: Story = {
  parameters: { msw: prefsMsw },
  beforeEach: () => {
    sentPrefs.length = 0
    storedPrefs = importListsStatus.trackers[0].prefs
    refusePrefs = true
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    const monitored = await canvas.findByRole('switch', { name: 'Monitor for new chapters' })
    await userEvent.click(monitored)
    await expect(await canvas.findByText('Not saved. The disk is full')).toBeVisible()
    await waitFor(() => expect(monitored).toBeChecked())
  },
}

export const SyncEverythingConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Sync everything' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await waitFor(() => expect(dialog).toBeVisible())
    await expect(await within(dialog).findByText('Sync everything from AniList?')).toBeVisible()
  },
}

export const RunNow: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Run now' }))
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Run now' })).toBeEnabled())
  },
}

export const ReaderFilesRequests: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^AniList/ }))
    await expect(await canvas.findByText('Entries are filed as requests for an admin to approve.')).toBeVisible()
  },
}

let lastEntryRetried = false

export const ResolvingTheLastEntryClosesTheReview: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/importlists'), () =>
        HttpResponse.json({
          ...importListsStatus,
          skipped: lastEntryRetried ? [] : importListsStatus.skipped.filter((s) => s.reason === 'Unmatched').slice(0, 1),
        }),
      ),
      http.delete(api('/importlists/skipped/:id'), () => {
        lastEntryRetried = true
        return new HttpResponse(null, { status: 204 })
      }),
    ),
  },
  beforeEach: () => {
    lastEntryRetried = false
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Review' }))
    const modal = within(await within(document.body).findByRole('dialog', { name: 'Not matched or ignored' }))
    await userEvent.click(await modal.findByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(within(document.body).queryByRole('dialog', { name: 'Not matched or ignored' })).toBeNull())
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Review' })).toBeNull())
  },
}

export const NothingSkipped: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/importlists'), () => HttpResponse.json({ ...importListsStatus, skipped: [] }))),
  },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^AniList/ })).toBeVisible())
    await expect(canvas.queryByText('Not matched or ignored')).toBeNull()
    await expect(canvas.queryByRole('button', { name: 'Review' })).toBeNull()
  },
}

export const TurnedOffForInstance: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/importlists'), () => HttpResponse.json({ ...importListsStatus, enabled: false }))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Import lists are turned off for this instance.')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/importlists'), () => neverResolve())) },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/importlists'), () => failWith(500))) },
}

/** Ignored entries were chosen; with nothing unmatched the count is a plain row, not a warning. */
export const OnlyIgnored: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/importlists'), () =>
        HttpResponse.json({
          ...importListsStatus,
          skipped: [
            { id: 7, service: 'anilist', remoteId: '6001', title: 'Paper Lantern Days', reason: 'Ignored', createdAt: new Date().toISOString() },
          ],
        }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('1 list entry is ignored.')).toBeVisible()
    await expect(canvas.queryByText('Not matched or ignored')).toBeNull()
    await expect(canvas.getByRole('button', { name: 'Review' })).toBeVisible()
  },
}
