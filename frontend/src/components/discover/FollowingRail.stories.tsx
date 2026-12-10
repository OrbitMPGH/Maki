import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { catalogue } from '../../../.storybook/mocks/shared'
import { FollowingRail, creatorHref } from './FollowingRail'

const owned = new Map(catalogue.map((c) => [String(c.mangaBakaId), c.id]))

const meta = {
  component: FollowingRail,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: {
    enabled: true,
    limit: 40,
    seriesIdFor: (item) => owned.get(item.providerId) ?? null,
    onOpen: fn(),
    onShowMore: fn(),
  },
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof FollowingRail>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByRole('heading', { name: 'New from creators you follow' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Show more' }))
    await waitFor(() => expect(args.onShowMore).toHaveBeenCalledWith(
      expect.objectContaining({ key: 'following', sort: 'newest', excludeInteracted: true, releasedWithinMonths: 12 }),
    ))
  },
}

export const Unfollow: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Manage' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Unfollow Mio Tachibana' }))
    await waitFor(() => expect(within(dialog).getAllByRole('button', { name: /^Unfollow / })).toHaveLength(2))
  },
}

export const UnfollowLastKeepsManagerOpen: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/discover/following'), () =>
        HttpResponse.json({ creators: [{ name: 'Mio Tachibana', role: 'author' }] }),
      ),
      http.put(api('/recommendations/discover/following'), () => neverResolve()),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Manage' }))
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Unfollow Mio Tachibana' }))
    await expect(await within(dialog).findByText('No creators followed')).toBeVisible()
  },
}

export const NothingNew: Story = {
  parameters: { msw: discoverPage(http.post(api('/recommendations/discover/feed'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Nothing new from them in the last 12 months/)).toBeVisible()
  },
}

export const FollowingNobody: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/discover/following'), () => HttpResponse.json({ creators: [] }))),
  },
}

export const Loading: Story = {
  parameters: { msw: discoverPage(http.get(api('/recommendations/discover/following'), () => neverResolve())) },
}

export const LoadFailed: Story = {
  parameters: { msw: discoverPage(http.post(api('/recommendations/discover/feed'), () => failWith(500, 'Catalogue unavailable'))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load new titles from creators you follow")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.queryByText(/Nothing new from them/)).toBeNull()
  },
}

export const Disabled: Story = {
  args: { enabled: false },
}

export const CreatorLinks: StoryObj = {
  render: () => (
    <ul>
      <li>{creatorHref({ name: 'Aoi Mizuhara' })}</li>
      <li>{creatorHref({ name: 'Studio Lark', role: 'studio' })}</li>
    </ul>
  ),
}
