import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import {
  activityHandler, insightsHandler, libraryGrowthHandler, libraryHandler,
  progressSummaryNewcomer, progressSummaryOff, standingHandler, statsPageBase, yearsHandler,
} from '../../.storybook/mocks/insights'
import { bodyOf, clickBtn, isDisabled, isEnabled, route, seeRole, textPlay } from '../../.storybook/storyHelpers'
import StatsPage from './StatsPage'

const STATS_ENDPOINTS = ['/stats/activity', '/stats/insights', '/stats/standing', '/stats/library']
const meta = {
  title: 'Pages/StatsPage/States', component: StatsPage, tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/stats'), msw: statsPageBase() },
} satisfies Meta<typeof StatsPage>
export default meta
type Story = StoryObj<typeof meta>

export const RewindOpens: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const play = await canvas.findByRole('button', { name: 'Play Rewind' })
    await isEnabled(canvas, 'button', 'Play Rewind')
    await userEvent.click(play)
    const body = bodyOf(canvasElement)
    await seeRole(body, 'dialog', '2026 Rewind')
    await clickBtn(body, userEvent, 'Close Rewind')
  },
}
export const ReadTrackingOff: Story = {
  parameters: { msw: [...statsPageBase(), activityHandler('untracked'), getJson('/stats/years', [])] },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('No reading tracked yet').length).toBeGreaterThan(0))
    await isDisabled(canvas, 'button', 'Play Rewind')
  },
}
export const NewReader: Story = {
  parameters: {
    msw: [
      ...statsPageBase(progressSummaryNewcomer), activityHandler('sparse'), insightsHandler('sparse'),
      standingHandler('sparse'), libraryHandler('empty'), libraryGrowthHandler('empty'), yearsHandler([2026]),
    ],
  },
  play: textPlay('Day by day', 'No timed reading yet'),
}
export const ProgressSwitchedOff: Story = { parameters: { msw: statsPageBase(progressSummaryOff) }, play: textPlay(/Progress tracking is switched off/) }
export const Loading: Story = { parameters: { msw: [...statsPageBase(), ...[...STATS_ENDPOINTS, '/stats/years'].map(getHang)] } }
export const ServerError: Story = {
  parameters: { msw: [...statsPageBase(), ...STATS_ENDPOINTS.map((p) => getFail(p, 500))] },
  play: textPlay("Couldn't load library stats"),
}
