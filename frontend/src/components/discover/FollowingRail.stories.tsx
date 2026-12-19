import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http } from 'msw'
import { api, failApi, getHang, getJson, neverResolve, postJson } from '../../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { catalogue } from '../../../.storybook/mocks/shared'
import { calledWith, clickBtn, noText, openDialog, seeRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { FollowingRail, creatorHref } from './FollowingRail'

const owned = new Map(catalogue.map((c) => [String(c.mangaBakaId), c.id]))
const meta = {
  component: FollowingRail, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { enabled: true, limit: 40, seriesIdFor: (item) => owned.get(item.providerId) ?? null, onOpen: fn(), onShowMore: fn() },
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof FollowingRail>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await seeRole(canvas, 'heading', 'New from creators you follow')
    await clickBtn(canvas, userEvent, 'Show more')
    await calledWith(args.onShowMore, expect.objectContaining({ key: 'following', sort: 'newest', excludeInteracted: true, releasedWithinMonths: 12 }))
  },
}
export const Unfollow: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDialog(canvas, userEvent, 'Manage', undefined, canvasElement)
    await clickBtn(d, userEvent, 'Unfollow Mio Tachibana')
    await waitFor(() => expect(d.getAllByRole('button', { name: /^Unfollow / })).toHaveLength(2))
  },
}
export const UnfollowLastKeepsManagerOpen: Story = {
  parameters: {
    msw: discoverPage(
      getJson('/recommendations/discover/following', { creators: [{ name: 'Mio Tachibana', role: 'author' }] }),
      http.put(api('/recommendations/discover/following'), neverResolve),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDialog(canvas, userEvent, 'Manage', undefined, canvasElement)
    await clickBtn(d, userEvent, 'Unfollow Mio Tachibana')
    await seeText(d, 'No creators followed')
  },
}
export const NothingNew: Story = { parameters: { msw: discoverPage(postJson('/recommendations/discover/feed', [])) }, play: textPlay(/Nothing new from them in the last 12 months/) }
export const FollowingNobody: Story = { parameters: { msw: discoverPage(getJson('/recommendations/discover/following', { creators: [] })) } }
export const Loading: Story = { parameters: { msw: discoverPage(getHang('/recommendations/discover/following')) } }
export const LoadFailed: Story = {
  parameters: { msw: discoverPage(failApi('post', '/recommendations/discover/feed', 500, 'Catalogue unavailable')) },
  play: async ({ canvas }) => {
    await seeText(canvas, "Couldn't load new titles from creators you follow")
    await seeRole(canvas, 'button', 'Retry')
    await noText(canvas, /Nothing new from them/)
  },
}
export const Disabled: Story = { args: { enabled: false } }
export const CreatorLinks: StoryObj = {
  render: () => <ul><li>{creatorHref({ name: 'Aoi Mizuhara' })}</li><li>{creatorHref({ name: 'Studio Lark', role: 'studio' })}</li></ul>,
}
