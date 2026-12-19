import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getFail, getHang, getJson, getRoutes } from '../../../.storybook/mocks/api'
import { discoverPage, feedbackLab, resetTabState } from '../../../.storybook/mocks/discover'
import { bodyOf, clickBtn, dialogOf, noRole, noText, seeRole, seeText, type ClickUser, type Scope } from '../../../.storybook/storyHelpers'
import { ManageSignalsModal } from './ManageSignalsModal'

type TypeUser = ClickUser & { type: (el: Element, text: string) => Promise<void> }
const modal = (
  fnPlay: (d: Scope, el: HTMLElement, u: TypeUser) => Promise<void>,
  rest?: Partial<Story>,
): Story => ({
  ...rest,
  play: async ({ canvasElement, userEvent }) => fnPlay(await dialogOf(undefined, canvasElement), canvasElement, userEvent),
})

const meta = {
  component: ManageSignalsModal, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { opened: true, onClose: fn() }, parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof ManageSignalsModal>
export default meta
type Story = StoryObj<typeof meta>

export const Titles = modal(async (d) => {
  const all = await d.findByRole('button', { name: /^All\s*\d+$/ })
  await waitFor(() => expect(all).toHaveAttribute('aria-pressed', 'true'))
  await seeText(d, 'Lanterns Over Kasumi')
})
export const FilteredToHidden = modal(async (d, _, u) => {
  await clickBtn(d, u, /^Hidden\s*\d+$/)
  await seeText(d, /Showing \d+ of \d+/)
})
export const RowActions = modal(async (d, el, u) => {
  await clickBtn(d, u, 'Actions for Lanterns Over Kasumi')
  await seeRole(bodyOf(el), 'menu')
})
export const SearchNoMatches = modal(async (d, _, u) => {
  await u.type(await d.findByPlaceholderText('Search titles'), 'zzzz nothing')
  await seeText(d, 'No titles match "zzzz nothing"')
  await noText(d, /Showing \d+ of \d+/)
})
export const AnimeTab = modal(async (d) => { await seeRole(d, 'tab', 'Anime') }, { args: { initialTab: 'anime' } })
export const NoAnimeSignals = modal(
  async (d) => { await d.findByText('Lanterns Over Kasumi'); await noRole(d, 'tab', 'Anime') },
  { parameters: { msw: discoverPage(getJson('/recommendations/feedback-lab', { ...feedbackLab, capabilities: { ...feedbackLab.capabilities, animeSignals: false } })) } },
)
export const Loading = modal(
  async (d) => { await expect(await d.findByPlaceholderText('Search titles')).toBeVisible(); await noText(d, /No titles/, /Showing \d+ of \d+/) },
  { parameters: { msw: discoverPage(getHang('/recommendations/feedback')) } },
)
export const Empty = modal(
  async (d) => { await seeText(d, 'No titles yet'); await noText(d, /Showing \d+ of \d+/) },
  {
    parameters: {
      msw: discoverPage(...getRoutes({
        '/recommendations/feedback-lab': { ...feedbackLab, sources: [] },
        '/recommendations/feedback': { items: [], nextCursor: null, feedbackRevision: 7, signalRevision: 3 },
      })),
    },
  },
)
export const LoadFailed = modal(
  async (d) => { await seeText(d, "Couldn't load your signals"); await expect(d.getByText('Feedback store unavailable')).toBeVisible(); await noText(d, /No titles/) },
  { parameters: { msw: discoverPage(getFail('/recommendations/feedback-lab', 500, 'Feedback store unavailable')) } },
)
export const AnimeLoading = modal(
  async (d) => { await seeRole(d, 'tab', 'Anime'); await expect(d.queryByPlaceholderText('Search shows')).toBeNull() },
  { args: { initialTab: 'anime' }, parameters: { msw: discoverPage(getHang('/recommendations/anime-signals')) } },
)
