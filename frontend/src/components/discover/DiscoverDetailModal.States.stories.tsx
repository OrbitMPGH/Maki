import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent, waitFor, within } from 'storybook/test'
import { getFail, getHang } from '../../../.storybook/mocks/api'
import { catalogueItem, discoverPage, ownedItem, resetTabState } from '../../../.storybook/mocks/discover'
import { shortlistMock } from '../../../.storybook/mocks/shortlist'
import { bodyOf, clickBtn, dialogOf, noRole, seeRole, seeRoles, seeText, type Scope, type TextMatch } from '../../../.storybook/storyHelpers'
import { DiscoverDetailModal } from './DiscoverDetailModal'

const meta = {
  title: 'Components/Discover/DiscoverDetailModal/States', component: DiscoverDetailModal, tags: ['ai-generated'], beforeEach: resetTabState,
  args: {
    item: catalogueItem(0), inLibrarySeriesId: null, onClose: fn(), feedbackContext: { surface: 'browse' },
    rootFolders: [
      { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
      { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
    ],
  },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof DiscoverDetailModal>
export default meta
type Story = StoryObj<typeof meta>
type Props = Partial<ComponentProps<typeof DiscoverDetailModal>>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const modalStory = (play: (d: Scope, ctx: PlayCtx) => Promise<unknown>, opts?: { args?: Props; parameters?: Story['parameters']; beforeEach?: Story['beforeEach'] }): Story => ({
  ...opts,
  play: async (ctx) => { await play(await dialogOf(undefined, ctx.canvasElement), ctx) },
})
const textModal = (texts: TextMatch[], opts?: { args?: Props; parameters?: Story['parameters'] }) =>
  modalStory((d) => seeText(d, ...texts), opts)
const whereNext = async (d: Scope) => {
  await clickBtn(d, userEvent, 'Where next')
  return within(await d.findByRole('region', { name: 'Where next' }))
}

export const Loading = modalStory((d) => seeRole(d, 'heading', 'The Salt Cartographer'), {
  parameters: { msw: discoverPage(getHang('/recommendations/detail/:id')) },
})
export const DetailFailed = modalStory(async (d) => {
  await seeText(d, "Couldn't load the details for this title.")
  await seeRole(d, 'button', 'Retry')
}, { parameters: { msw: discoverPage(getFail('/recommendations/detail/:id', 500, 'The catalogue is unavailable')) } })
export const InLibrary = modalStory(async (d) => {
  await seeRole(d, 'button', 'View in library')
  await noRole(d, 'button', 'Preview first chapter')
}, { args: { item: ownedItem(1), inLibrarySeriesId: 1 } })
export const WithAnimeAdaptation = textModal(['Anime coverage', 'Mark ch. 1 to 22 watched'], { args: { item: catalogueItem(6) } })
export const ReaderCohortHint = modalStory(async (d) => {
  await userEvent.hover(await seeText(d, 'Higher for readers like you'))
  await seeText(bodyOf(), '412 AniList readers with reading habits like yours scored this 0.7 higher than AniList readers overall.')
}, { args: { item: catalogueItem(3) } })
export const NoSynopsisOrReviews = textModal(['The catalogue has no synopsis for this one.'], { args: { item: catalogueItem(14, { description: null }) } })
export const WithRerollDice = modalStory((d) => seeRole(d, 'button', 'Roll again'), { args: { onReroll: fn() } })
export const FromARecommendation = textModal(['Feels like Iron Petal Academy'], { args: { item: { ...catalogueItem(0), becauseOfTitle: 'Iron Petal Academy' } } })
export const OpenedOutsideRecommendations = modalStory((d) => seeRoles(d, 'button', 'Thumbs up', 'Thumbs down'), { args: { feedbackContext: undefined } })
export const ReaderAsksForTitle = textModal(['Ask for this'], { parameters: { auth: 'reader' } })
export const OpenPreviewReader = modalStory(async (d, { canvasElement, userEvent: u }) => {
  await clickBtn(d, u, 'Preview first chapter')
  await seeRole(bodyOf(canvasElement), 'button', 'Close preview')
})
export const CloseButton = modalStory(async (d, { args, userEvent: u }) => {
  await clickBtn(d, u, 'Close')
  await waitFor(() => expect(args.onClose).toHaveBeenCalled())
})

const modalShortlist = shortlistMock([])
export const ShortlistFromTheModal = modalStory(async (d, { userEvent: u }) => {
  await clickBtn(d, u, 'Shortlist')
  await expect(await d.findByRole('button', { name: 'Shortlisted' })).toHaveAttribute('aria-pressed', 'true')
  await seeRole(d, 'textbox', 'Note for later')
  await waitFor(() => expect(modalShortlist.snapshot().map((e) => e.savedFrom)).toEqual(['rail:trending']))
}, { args: { savedFrom: { savedFrom: 'rail:trending' } }, beforeEach: () => modalShortlist.reset(), parameters: { msw: discoverPage(...modalShortlist.handlers) } })
export const ShortlistHiddenWhenOwned = modalStory(async (d) => {
  await expect(await d.findByRole('heading', { level: 1 })).toBeVisible()
  await noRole(d, 'button', 'Shortlist')
}, { args: { item: ownedItem(3), inLibrarySeriesId: 3 } })
export const WhereNext = modalStory(async (d) => {
  const s = await whereNext(d)
  await seeRole(s, 'button', 'Mixed')
  await waitFor(() => expect(s.getAllByText('Reader pick').length).toBeGreaterThan(0))
  await clickBtn(s, userEvent, /Deeper cuts/)
  await waitFor(() => expect(s.queryByText('Reader pick')).toBeNull())
})
export const HopAndStepBack = modalStory(async (d) => {
  const s = await whereNext(d)
  await userEvent.click((await s.findAllByRole('button', { name: /^View and add/ }))[0])
  const trail = within(await d.findByRole('navigation', { name: 'Trail' }))
  await seeText(d, /Readers of The Salt Cartographer recommend this/)
  await clickBtn(trail, userEvent, 'Back to The Salt Cartographer')
  await seeRole(d, 'heading', 'The Salt Cartographer')
})
export const FromTheSeriesPage = modalStory(async (d) => {
  const trail = within(await d.findByRole('navigation', { name: 'Trail' }))
  await seeRole(trail, 'button', 'Back to My Own Series')
}, { args: { item: catalogueItem(2), trailOrigin: { ...catalogueItem(5), providerId: '999001', title: 'My Own Series' } } })
