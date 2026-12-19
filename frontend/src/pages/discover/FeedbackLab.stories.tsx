import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { discoverPage, feedbackLab, feedbackLabEmpty, resetTabState } from '../../../.storybook/mocks/discover'
import { clickBtn, openDialog, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { SignalsCard } from './FeedbackLab'

const lab = (data: object, play: Story['play']): Story => ({ parameters: { msw: discoverPage(getJson('/recommendations/feedback-lab', data)) }, play })
const [liked] = feedbackLab.activity.items
const repeated = {
  ...feedbackLab,
  activity: {
    ...feedbackLab.activity,
    items: [liked, { ...liked, id: 39, action: 'dismiss', occurredAtUtc: new Date(new Date(liked.occurredAtUtc).getTime() - 60_000).toISOString() }, ...feedbackLab.activity.items.slice(1)],
  },
}

const meta = {
  component: SignalsCard, tags: ['ai-generated'], beforeEach: resetTabState,
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof SignalsCard>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('Titles on the shelf', 'Recent feedback') }
export const NoFeedbackYet = lab(feedbackLabEmpty, textPlay('No feedback yet'))
export const FallbackRanking = lab({ ...feedbackLab, rankingMode: 'fallback' }, textPlay(/Catalogue fallback is active/))
export const RepeatedTitleSharesRow = lab(repeated, async ({ canvas }) => {
  await seeText(canvas, /Liked/)
  await waitFor(() => expect(canvas.getAllByText(liked.title!)).toHaveLength(1))
  await waitFor(() => expect(canvas.getAllByText('Dismissed')).toHaveLength(2))
})
export const Loading: Story = { parameters: { msw: discoverPage(getHang('/recommendations/feedback-lab')) } }
export const LoadError: Story = {
  parameters: { msw: discoverPage(getFail('/recommendations/feedback-lab', 500, 'Feedback store unavailable')) },
  play: async ({ canvas }) => { await seeText(canvas, /Couldn't load your signals/); await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible() },
}
export const HowItWorks: Story = {
  play: async ({ canvas, userEvent }) => {
    await clickBtn(canvas, userEvent, 'How signals work')
    const note = await canvas.findByText('Thumbs up')
    await waitFor(() => expect(note).toBeVisible())
  },
}
export const ManageOpened: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await (await openDialog(canvas, userEvent, 'Manage signals', undefined, canvasElement)).findByPlaceholderText('Search titles')).toBeVisible()
  },
}
