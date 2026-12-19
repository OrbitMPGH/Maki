import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failApi, postJson, putJson } from '../../../.storybook/mocks/api'
import { discoverPage, feedbackMutation, resetTabState } from '../../../.storybook/mocks/discover'
import { bodyOf, clickBtn, clickRole, isDisabled, isEnabled, noText, seeText, type ClickUser, type Scope } from '../../../.storybook/storyHelpers'
import { RecommendationFeedbackMenu } from './RecommendationFeedbackMenu'

const meta = {
  component: RecommendationFeedbackMenu, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { providerId: '30000' }, parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof RecommendationFeedbackMenu>
export default meta
type Story = StoryObj<typeof meta>

const ready = async (canvas: Scope, name: string) => {
  const btn = await canvas.findByRole('button', { name })
  await waitFor(() => expect(btn).toBeEnabled())
  return btn
}
const openMenu = async (canvas: Scope, user: ClickUser, el: HTMLElement) => {
  await clickBtn(canvas, user, 'More recommendation feedback actions')
  return bodyOf(el)
}
const thumbClickStory = (btn: 'Thumbs up' | 'Thumbs down', text: RegExp, msw?: Story['parameters'], extra?: (b: Scope) => Promise<unknown>): Story => ({
  ...(msw ? { parameters: msw } : {}),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await ready(canvas, btn))
    const b = bodyOf(canvasElement)
    await seeText(b, text)
    if (extra) await extra(b)
  },
})

export const Default: Story = { play: async ({ canvas }) => { await expect(await ready(canvas, 'Thumbs up')).toHaveAttribute('aria-pressed', 'false') } }
export const AlreadyLiked: Story = {
  args: { providerId: '30001' },
  play: async ({ canvas }) => { const btn = await ready(canvas, 'Thumbs up'); await waitFor(() => expect(btn).toHaveAttribute('aria-pressed', 'true')) },
}
export const DislikedAndHidden: Story = {
  args: { providerId: '30007' },
  play: async ({ canvas, userEvent, canvasElement }) => {
    const down = await ready(canvas, 'Thumbs down')
    await waitFor(() => expect(down).toHaveAttribute('aria-pressed', 'true'))
    const b = await openMenu(canvas, userEvent, canvasElement)
    await isEnabled(b, 'menuitem', 'Restore hidden or dismissed title')
    await isDisabled(b, 'menuitem', 'Hide this title')
  },
}
export const MenuOpen: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = await openMenu(canvas, userEvent, canvasElement)
    for (const name of ['Hide this title', 'Dismiss for 30 days', 'Seen anime'])
      await expect(await b.findByRole('menuitem', { name })).toBeInTheDocument()
  },
}
export const HideFranchise: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = await openMenu(canvas, userEvent, canvasElement)
    await clickRole(b, userEvent, 'menuitem', 'Hide this and its franchise')
    await seeText(b, /Hidden 3 titles/)
  },
}
export const ThumbsDownLeavesTheShortlist = thumbClickStory('Thumbs down', /It also left your shortlist\./, {
  msw: discoverPage(http.put(api('/recommendations/feedback/:id'), async ({ params, request }) => {
    const { action } = (await request.json()) as { action: string }
    return HttpResponse.json({ ...feedbackMutation(Number(params.id), action), shortlistRemoved: true })
  })),
})
export const ThumbsUpSaysNothingAboutTheShortlist = thumbClickStory('Thumbs up', /Thumbs up\. This title now steers/, undefined, (b) => noText(b, /left your shortlist/))
export const HideFranchiseLeavesTheShortlist: Story = {
  parameters: { msw: discoverPage(postJson('/recommendations/feedback/:id/franchise', { changed: 2, titles: [], feedbackRevision: 8, shortlistRemoved: true })) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const b = await openMenu(canvas, userEvent, canvasElement)
    await clickRole(b, userEvent, 'menuitem', 'Hide this and its franchise')
    await seeText(b, /The ones on your shortlist left it\./)
  },
}
export const UpdateFails = thumbClickStory('Thumbs down', /Could not update feedback/, {
  msw: discoverPage(failApi('put', '/recommendations/feedback/:id', 500, 'The feedback store is read-only')),
})
export const NoChange = thumbClickStory('Thumbs up', /No change: this title was already in that state/, {
  msw: discoverPage(putJson('/recommendations/feedback/:id', {
    changed: false, eventId: null, feedbackRevision: 8, signalRevision: 3,
    queueEffect: 'unchanged', tasteEffect: 'unchanged', feedbackEffect: 'neutral', shortlistRemoved: false,
    state: { mangaBakaId: 30000, suppression: 'hidden', exposure: [], dismissedUntilUtc: null, revision: 3, title: null, sentiment: 'none', coverUrl: null, genres: null, updatedAtUtc: null },
  })),
})
export const NotACatalogueId: Story = { args: { providerId: 'activity-row' } }
