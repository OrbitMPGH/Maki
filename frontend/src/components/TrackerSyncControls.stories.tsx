import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { spyJson } from '../../.storybook/mocks/api'
import { connectedConnections, disconnectedConnections } from '../../.storybook/mocks/insights'
import { bodyOf, calledWith, clickBtn, clickRole, isChecked, isDisabled, isEnabled, noRole, seeText } from '../../.storybook/storyHelpers'
import { TrackerSyncControls } from './TrackerSyncControls'

const saved = fn()
const meta = {
  component: TrackerSyncControls, tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: [spyJson<{ reading: boolean; ratings: boolean; anime?: boolean }>('put', '/scrobble/preferences/:service', (b) => saved(b), (b) => ({ service: 'anilist', ...b, anime: b.anime ?? null }))] },
  args: { service: 'anilist', label: 'AniList', connection: connectedConnections[0] },
  beforeEach: () => saved.mockClear(),
} satisfies Meta<typeof TrackerSyncControls>
export default meta
type Story = StoryObj<typeof meta>

export const Connected: Story = {
  play: async ({ canvas }) => {
    await isChecked(canvas, 'switch', 'Scrobble reading')
    await isChecked(canvas, 'switch', /Use anime for recommendation taste/)
    await isEnabled(canvas, 'button', 'Import ratings')
  },
}
export const TogglingReading: Story = {
  play: async ({ canvas, userEvent }) => { await clickRole(canvas, userEvent, 'switch', 'Scrobble reading'); await calledWith(saved, { reading: false, ratings: true, anime: true }) },
}
export const WithoutAnimeList: Story = {
  args: { service: 'mangabaka', label: 'MangaBaka', connection: connectedConnections[3] },
  play: async ({ canvas, userEvent }) => { await noRole(canvas, 'switch', /anime/); await clickRole(canvas, userEvent, 'switch', 'Sync ratings'); await calledWith(saved, { reading: true, ratings: false }) },
}
export const RatingsSyncOff: Story = {
  args: { service: 'mal', label: 'MyAnimeList', connection: connectedConnections[1] },
  play: async ({ canvas }) => { await isChecked(canvas, 'switch', 'Sync ratings', false); await isDisabled(canvas, 'switch', 'Also sync "so far" ratings') },
}
export const SoFarSync: Story = {
  play: async ({ canvas, userEvent }) => {
    const soFar = await canvas.findByRole('switch', { name: 'Also sync "so far" ratings' })
    await waitFor(() => expect(soFar).not.toBeChecked())
    await userEvent.click(soFar)
    await calledWith(saved, { reading: true, ratings: true, anime: true, soFar: true })
  },
}
export const NotConnected: Story = {
  args: { connection: disconnectedConnections[0] },
  play: async ({ canvas }) => { await isDisabled(canvas, 'button', 'Import ratings'); await seeText(canvas, 'Connect on the Scrobble page to sync and import.') },
}
export const StatusLoading: Story = { args: { connection: undefined }, play: async ({ canvas }) => { await isDisabled(canvas, 'switch', 'Scrobble reading') } }
export const OpensRatingImport: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Import ratings')
    const body = bodyOf(canvasElement)
    const dialog = await body.findByRole('dialog', { name: 'Import ratings from AniList' })
    await waitFor(() => expect(dialog).toBeVisible())
    await seeText(body, '6 of 6 selected')
  },
}
