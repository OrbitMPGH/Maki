import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { spyJson } from '../../.storybook/mocks/api'
import { bodyOf, dialogOf } from '../../.storybook/storyHelpers'
import { askSoFarSync, resetSoFarSyncAsk } from '../lib/soFarSyncAsk'
import { SoFarSyncAskDialog } from './SoFarSyncAskDialog'
import { MODAL_SIZE } from './ui/modalSizes'

type Answer = { services: string[]; enabled: boolean; seriesId?: number }
let answer: Answer | null = null
const meta = {
  component: SoFarSyncAskDialog, tags: ['ai-generated'],
  parameters: { msw: [spyJson<Answer>('put', '/scrobble/sofar', (b) => { answer = b })] },
  beforeEach: () => {
    answer = null
    askSoFarSync({ trackers: [{ service: 'anilist', label: 'AniList' }, { service: 'mal', label: 'MyAnimeList' }], seriesId: 3 })
    return resetSoFarSyncAsk
  },
} satisfies Meta<typeof SoFarSyncAskDialog>
export default meta
type Story = StoryObj<typeof meta>

export const Asking: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await bodyOf(canvasElement).findByRole('dialog'), d = within(dialog)
    await expect(d.getByRole('button', { name: 'Send them' })).toBeVisible()
    await expect(d.getByRole('button', { name: 'Keep them in Maki' })).toBeVisible()
    await waitFor(() => expect(Math.round(dialog.getBoundingClientRect().width)).toBe(MODAL_SIZE.narrow))
  },
}
export const SendThem: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await dialogOf(undefined, canvasElement)
    await expect(d.getByText('Send "so far" scores to AniList and MyAnimeList too?')).toBeVisible()
    await userEvent.click(d.getByRole('button', { name: 'Send them' }))
    await waitFor(() => expect(answer).toEqual({ services: ['anilist', 'mal'], enabled: true, seriesId: 3 }))
  },
}
export const KeepThemInMaki: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await userEvent.click((await dialogOf(undefined, canvasElement)).getByRole('button', { name: 'Keep them in Maki' }))
    await waitFor(() => expect(answer?.enabled).toBe(false))
  },
}
