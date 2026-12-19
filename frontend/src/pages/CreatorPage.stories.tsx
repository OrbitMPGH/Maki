import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http } from 'msw'
import { api, emptyApi, failApi, neverResolve, postJson } from '../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../.storybook/mocks/discover'
import { bodyOf, clickBtn, clickRole, dialogOf, isEnabled, rolePlay, route, seeRole, seeText, textPlay } from '../../.storybook/storyHelpers'
import CreatorPage from './CreatorPage'

const at = (url: string) => route('/creator/:name', [url])
const atStory = (url: string, play: Story['play']): Story => ({ parameters: at(url), play })
const creatorMsw = (handler: Parameters<typeof discoverPage>[0], play?: Story['play']): Story => ({ parameters: { msw: discoverPage(handler) }, ...(play ? { play } : {}) })

const meta = {
  component: CreatorPage, tags: ['ai-generated'], beforeEach: resetTabState,
  parameters: { layout: 'fullscreen', ...at('/creator/Aoi%20Mizuhara?role=author'), msw: discoverPage() },
} satisfies Meta<typeof CreatorPage>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => { await seeRole(canvas, 'heading', 'Aoi Mizuhara'); await seeText(canvas, 'Titles', 'Average score') },
}
export const Following: Story = { play: rolePlay('button', 'Following') }
export const FollowThisCreator = atStory('/creator/Haru%20Takeda?role=author', async ({ canvas, userEvent }) => {
  const follow = await canvas.findByRole('button', { name: 'Follow' })
  await isEnabled(canvas, 'button', 'Follow')
  await userEvent.click(follow)
  await seeRole(canvas, 'button', 'Following')
})
export const ScopedToOneRole = creatorMsw(
  postJson('/recommendations/creator', { name: 'Aoi Mizuhara', roles: ['author', 'artist'], workCount: 0, items: [] }),
  async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.creator-header-meta [aria-current="true"]')).not.toBeNull())
    const marked = canvasElement.querySelector('.creator-header-meta [aria-current="true"]')
    await expect(marked).toHaveTextContent('Story')
    await expect(marked).toHaveAttribute('data-active', 'true')
    await expect(canvasElement.querySelectorAll('.creator-header-meta [data-active]')).toHaveLength(1)
  },
)
export const Studio = atStory('/creator/Studio%20Lark?role=studio', rolePlay('heading', 'Studio Lark'))
export const FiltersOpen: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Genres')
    await seeText(bodyOf(canvasElement), 'Genres and tags')
  },
}
export const Loading = creatorMsw(http.post(api('/recommendations/creator'), neverResolve))
export const NothingToShow = creatorMsw(
  postJson('/recommendations/creator', { name: 'Aoi Mizuhara', roles: ['author'], workCount: 4, items: [] }),
  textPlay('Nothing to show'),
)
export const UnknownCreator = atStory('/creator/Nobody%20Atall', textPlay('No such creator'))
export const ServerError = creatorMsw(
  failApi('post', '/recommendations/creator', 500, 'The credit index is rebuilding'),
  async ({ canvas }) => { await seeText(canvas, 'Failed to load this creator'); await seeRole(canvas, 'button', 'Retry') },
)
export const MalformedAnswer = creatorMsw(emptyApi('post', '/recommendations/creator', 204), async ({ canvas, userEvent }) => {
  await seeText(canvas, 'Failed to load this creator')
  await expect(canvas.queryByText(/data is undefined/)).not.toBeVisible()
  await clickBtn(canvas, userEvent, 'Details')
  await seeText(canvas, /data is undefined/)
})
export const BlankName = atStory('/creator/%20', textPlay('Not a valid creator name'))
export const OpenedFromNotification = atStory('/creator/Aoi%20Mizuhara?role=author&open=30000', async ({ canvasElement }) => {
  await seeRole(await dialogOf(undefined, canvasElement), 'heading', 'The Salt Cartographer')
})
export const ReaderView: Story = { parameters: { auth: 'reader' }, play: rolePlay('heading', 'Aoi Mizuhara') }
export const DensityHasItsOwnButton: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const density = await canvas.findByRole('button', { name: 'Density' })
    const more = canvas.getAllByRole('button', { name: /^More (options|filter actions)$/ })
    await expect(more).toHaveLength(1)
    const glyph = (b: HTMLElement) => b.querySelector('svg path')?.getAttribute('d')
    await expect(glyph(density)).toBeTruthy()
    await expect(glyph(density)).not.toBe(glyph(more[0]))
    await userEvent.click(density)
    const body = bodyOf(canvasElement)
    await clickRole(body, userEvent, 'menuitem', 'Comfortable')
    await userEvent.click(density)
    await waitFor(() => expect(body.getByRole('menuitem', { name: 'Comfortable' })).toHaveAttribute('aria-current', 'true'))
  },
}
