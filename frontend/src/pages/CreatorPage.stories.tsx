import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../.storybook/mocks/discover'
import type { CreatorProfile } from '../api/hooks'
import CreatorPage from './CreatorPage'

const creator = (over: Partial<CreatorProfile>): CreatorProfile => ({
  name: 'Aoi Mizuhara',
  roles: ['author'],
  workCount: 0,
  inLibrary: 0,
  activeSince: null,
  averageScore: null,
  sort: 'popular',
  items: [],
  ...over,
})

const at = (url: string) => ({ path: '/creator/:name', initialEntries: [url] })

const meta = {
  component: CreatorPage,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  parameters: { layout: 'fullscreen', router: at('/creator/Aoi%20Mizuhara?role=author'), msw: discoverPage() },
} satisfies Meta<typeof CreatorPage>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Aoi Mizuhara' })).toBeVisible()
    await expect(await canvas.findByText('Titles')).toBeVisible()
    await expect(await canvas.findByText('Average score')).toBeVisible()
  },
}

export const Following: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Following' })).toBeVisible()
  },
}

export const FollowThisCreator: Story = {
  parameters: { router: at('/creator/Haru%20Takeda?role=author') },
  play: async ({ canvas, userEvent }) => {
    const follow = await canvas.findByRole('button', { name: 'Follow' })
    await waitFor(() => expect(follow).toBeEnabled())
    await userEvent.click(follow)
    await expect(await canvas.findByRole('button', { name: 'Following' })).toBeVisible()
  },
}

export const ScopedToOneRole: Story = {
  parameters: {
    msw: discoverPage(
      http.post(api('/recommendations/creator'), () =>
        HttpResponse.json(creator({ roles: ['author', 'artist'] })),
      ),
    ),
  },
  play: async ({ canvasElement }) => {
    // Opened for the story credit: that chip is marked, the art chip is not.
    await waitFor(() => expect(canvasElement.querySelector('.creator-header-meta [aria-current="true"]')).not.toBeNull())
    const marked = canvasElement.querySelector('.creator-header-meta [aria-current="true"]')
    await expect(marked).toHaveTextContent('Story')
    await expect(marked).toHaveAttribute('data-active', 'true')
    await expect(canvasElement.querySelectorAll('.creator-header-meta [data-active]')).toHaveLength(1)
  },
}

/** Newest first, which the server chose, and no filter for creators on a creator's own page. */
export const Publisher: Story = {
  parameters: { router: at('/creator/Studio%20Lark?role=studio') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Studio Lark' })).toBeVisible()
    await expect(await canvas.findByText('Publisher')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /Newest/ })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Creators/ })).toBeNull()
  },
}

/** Nothing for filters to narrow, and a figure nobody knows still keeps its cell. */
export const FewWorks: Story = {
  parameters: {
    msw: discoverPage(http.post(api('/recommendations/creator'), () => HttpResponse.json(creator({ workCount: 7 })))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findAllByText('-')).toHaveLength(2)
    await expect(canvas.getByText('Active since')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Genres' })).toBeNull()
  },
}

export const FiltersOpen: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Genres' }))
    await expect(await within(canvasElement.ownerDocument.body).findByText('Genres and tags')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: discoverPage(http.post(api('/recommendations/creator'), () => neverResolve())) },
}

export const NothingToShow: Story = {
  parameters: {
    msw: discoverPage(
      http.post(api('/recommendations/creator'), () =>
        HttpResponse.json(creator({ workCount: 4 })),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing to show')).toBeVisible()
  },
}

export const UnknownCreator: Story = {
  parameters: { router: at('/creator/Nobody%20Atall') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No such creator')).toBeVisible()
  },
}

export const ServerError: Story = {
  parameters: {
    msw: discoverPage(http.post(api('/recommendations/creator'), () => failWith(500, 'The credit index is rebuilding'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Failed to load this creator')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

/** A failure that isn't the server's own refusal: a plain sentence, the raw text behind Details. */
export const MalformedAnswer: Story = {
  parameters: {
    msw: discoverPage(http.post(api('/recommendations/creator'), () => new HttpResponse(null, { status: 204 }))),
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Failed to load this creator')).toBeVisible()
    await expect(canvas.queryByText(/data is undefined/)).not.toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Details' }))
    await expect(await canvas.findByText(/data is undefined/)).toBeVisible()
  },
}

export const BlankName: Story = {
  parameters: { router: at('/creator/%20') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not a valid creator name')).toBeVisible()
  },
}

export const OpenedFromNotification: Story = {
  parameters: { router: at('/creator/Aoi%20Mizuhara?role=author&open=30000') },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByRole('heading', { name: 'The Salt Cartographer' })).toBeVisible()
  },
}

export const ReaderView: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Aoi Mizuhara' })).toBeVisible()
  },
}

/** Density has its own button, so the filter bar's menu is the only "..." at the right. */
export const DensityHasItsOwnButton: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    // The filter bar waits for the work count, and the density button stands in it.
    const more = await canvas.findAllByRole('button', { name: /^More (options|filter actions)$/ })
    const density = await canvas.findByRole('button', { name: 'Density' })
    await expect(more).toHaveLength(1)
    // Its own glyph too, not a second "..." that only its name tells apart.
    const glyph = (button: HTMLElement) => button.querySelector('svg path')?.getAttribute('d')
    await expect(glyph(density)).toBeTruthy()
    await expect(glyph(density)).not.toBe(glyph(more[0]))
    await userEvent.click(density)
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Comfortable' }))
    await userEvent.click(density)
    await waitFor(() => expect(body.getByRole('menuitem', { name: 'Comfortable' })).toHaveAttribute('aria-current', 'true'))
  },
}
