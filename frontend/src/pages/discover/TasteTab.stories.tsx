import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { getFail, getHang, getJson, getRoutes } from '../../../.storybook/mocks/api'
import { discoverPage, readingBehaviourEmpty, resetTabState, tasteInsightsUnavailable, tasteProfileEmpty } from '../../../.storybook/mocks/discover'
import { clickText, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { TasteTab } from './TasteTab'

const meta = {
  component: TasteTab, tags: ['ai-generated'], beforeEach: resetTabState,
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof TasteTab>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('How you read', {}, { timeout: 8000 })).toBeVisible()
    await expect(await canvas.findByRole('heading', { level: 3, name: 'Found Family + Travel' })).toBeVisible()
    await seeText(canvas, 'The odd one out', 'Outside your core', 'From your own shelf')
    const lead = canvasElement.querySelector<HTMLAnchorElement>('.taste-shelf-lead-cover a.cover-card')
    await expect(lead).not.toBeNull()
    await expect(lead!.getAttribute('aria-label')?.length ?? 0).toBeGreaterThan(0)
    await seeText(
      canvas, "More than you'd expect", 'How deep you go', 'You collect these, but rarely open them',
      'The length you finish', /read in one or two days/, 'What steers your picks most', 'Recommendations you took up',
    )
  },
}
export const ShelfView: Story = {
  play: async ({ canvas, userEvent }) => { await clickText(canvas, userEvent, 'Everything you own'); await seeText(canvas, /across all 10 series you own/) },
}
export const Loading: Story = {
  parameters: { msw: discoverPage(...['/recommendations/taste-insights', '/recommendations/reading-behaviour', '/recommendations/taste-profile'].map(getHang)) },
}
export const ProfileError: Story = {
  parameters: { msw: discoverPage(getFail('/recommendations/taste-profile', 500, 'The profile service is down')) },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't read your profile"); await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
export const NothingYet: Story = {
  parameters: {
    msw: discoverPage(...getRoutes({
      '/recommendations/taste-profile': tasteProfileEmpty,
      '/recommendations/taste-insights': tasteInsightsUnavailable,
      '/recommendations/reading-behaviour': readingBehaviourEmpty,
    })),
  },
  play: textPlay('Nothing to profile yet'),
}
export const IndexNotBuilt: Story = {
  parameters: { msw: discoverPage(getJson('/recommendations/taste-insights', tasteInsightsUnavailable)) },
  play: textPlay(/embedding index is not built yet/),
}
