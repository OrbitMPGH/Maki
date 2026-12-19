import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { animeSignals, animeSignalsOff, animeSignalsSyncing, discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { noText, seeText } from '../../../.storybook/storyHelpers'
import { AnimeSignalRow, AnimeSignalsSection, AnimeSignalsStatusLine } from './AnimeSignalsSection'

const serve = (data: object): Story => ({ parameters: { msw: discoverPage(getJson('/recommendations/anime-signals', data)) } })

const meta = {
  component: AnimeSignalsSection, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { onOpenList: fn() }, parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof AnimeSignalsSection>
export default meta
type Story = StoryObj<typeof meta>

export const Enabled: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'Clockwork Tea House: The Animation')
    await expect(await canvas.findByRole('radiogroup', { name: 'How much they count' })).toHaveAccessibleDescription(/^Half of what rating the manga would carry\./)
  },
}
export const SwitchedOff = serve(animeSignalsOff)
export const Syncing = serve(animeSignalsSyncing)
export const NoTrackerConnected = serve({
  ...animeSignals, services: [], entries: [], lastSyncAtUtc: null,
  counts: { total: 0, matched: 0, positive: 0, avoided: 0, neutral: 0, superseded: 0, unmatched: 0 },
})
export const InstanceDisabled = serve({ ...animeSignals, instanceEnabled: false, enabled: false })
export const Loading: Story = {
  parameters: { msw: discoverPage(getHang('/recommendations/anime-signals')) },
  play: async ({ canvas }) => { await new Promise((r) => setTimeout(r, 300)); await noText(canvas, "Anime you've watched") },
}
export const LoadError: Story = {
  parameters: { msw: discoverPage(getFail('/recommendations/anime-signals', 500, 'Tracker sync is unavailable')) },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load anime signals"); await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
export const StatusLine: StoryObj = { render: () => <AnimeSignalsStatusLine data={animeSignals} /> }
export const StatusLineSyncing: StoryObj = { render: () => <AnimeSignalsStatusLine data={animeSignalsSyncing} /> }
export const Row: StoryObj = {
  render: () => <div style={{ display: 'grid', gap: 8 }}>{animeSignals.entries.map((e) => <AnimeSignalRow key={e.key} entry={e} />)}</div>,
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByText('Iron Petal Academy')).not.toHaveLength(0)) },
}
