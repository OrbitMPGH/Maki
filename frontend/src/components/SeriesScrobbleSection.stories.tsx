import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { getFail, getJson } from '../../.storybook/mocks/api'
import { scrobble, seriesMsw } from '../../.storybook/mocks/series'
import { bodyOf, clickBtn, isEnabled, seeText, textPlay } from '../../.storybook/storyHelpers'
import type { SeriesScrobbleDto } from '../api/types'
import { SeriesScrobbleSection } from './SeriesScrobbleSection'

const serving = (body: SeriesScrobbleDto) => ({ parameters: { msw: seriesMsw(getJson('/series/:id/scrobble', body)) } })
const firstError = (error: string) => serving({ ...scrobble, services: scrobble.services.map((s, i) => (i === 0 ? { ...s, error } : s)) })
const longError = 'Request to https://graphql.anilist.co/api/v2/SaveMediaListEntry?mediaId=1234567890&progress=131 failed: upstream_connect_error_or_disconnect_reset_before_headers'
const meta = { component: SeriesScrobbleSection, tags: ['ai-generated'], args: { seriesId: 1 }, parameters: { layout: 'padded', msw: seriesMsw() } } satisfies Meta<typeof SeriesScrobbleSection>
export default meta
type Story = StoryObj<typeof meta>

export const Mixed: Story = { play: textPlay('AniList', 'MyAnimeList') }
export const ReviewMatchLinksCandidate: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Use' }))[0])
    await seeText(bodyOf(canvasElement), 'Linked to the tracker entry')
  },
}
export const ReviewIgnore: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => { await clickBtn(canvas, userEvent, 'Ignore'); await seeText(bodyOf(canvasElement), /will be ignored/) },
}
export const ReviewManualLink: Story = {
  play: async ({ canvas, userEvent }) => { await userEvent.type(await canvas.findByRole('textbox', { name: 'Paste id or URL' }), '5521'); await isEnabled(canvas, 'button', 'Link') },
}
export const AllSynced: Story = serving({
  ...scrobble,
  services: scrobble.services.map((s) => ({ ...s, connected: true, reviewReason: null, reviewCandidates: [], chapter: 131, volume: 14, status: 'reading', syncedAt: '2026-10-19T06:00:00Z' })),
})
export const SyncError: Story = { ...firstError('The tracker rejected the token'), play: textPlay('The tracker rejected the token') }
export const LongSyncError: Story = {
  ...firstError(longError),
  play: async ({ canvas, canvasElement }) => {
    const message = await seeText(canvas, longError)
    await expect(message.getBoundingClientRect().width).toBeLessThanOrEqual(400)
    const table = canvasElement.querySelector('table')!
    await expect(table.scrollWidth).toBeLessThanOrEqual(table.parentElement!.clientWidth)
  },
}
export const NoTrackersConnected: Story = {
  ...serving({ ...scrobble, services: scrobble.services.map((s) => ({ ...s, connected: false, reviewReason: null, reviewCandidates: [] })) }),
  play: async ({ canvas }) => { await expect(await canvas.findAllByText('Not connected')).toHaveLength(scrobble.services.length) },
}
export const NotConfigured: Story = serving({ configured: false, matched: false, kavitaSeriesId: null, services: [] })
export const NotMatchedInKavita: Story = serving({ ...scrobble, matched: false, kavitaSeriesId: null, services: [] })
export const Failed: Story = { parameters: { msw: seriesMsw(getFail('/series/:id/scrobble', 500)) } }
