import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent, waitFor, within } from 'storybook/test'
import { http } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import {
  catalogueItem,
  discoverPage,
  ownedItem,
  resetTabState,
} from '../../../.storybook/mocks/discover'
import { shortlistMock } from '../../../.storybook/mocks/shortlist'
import { DiscoverDetailModal } from './DiscoverDetailModal'

const meta = {
  title: 'Components/Discover/DiscoverDetailModal/States',
  component: DiscoverDetailModal,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: {
    item: catalogueItem(0),
    inLibrarySeriesId: null,
    rootFolders: [
      { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
      { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
    ],
    onClose: fn(),
    feedbackContext: { surface: 'browse' },
  },
  parameters: { layout: 'fullscreen', msw: discoverPage() },
} satisfies Meta<typeof DiscoverDetailModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (el: HTMLElement) => within(el.ownerDocument.body).findByRole('dialog')

export const Loading: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/detail/:id'), () => neverResolve()),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('heading', { name: 'The Salt Cartographer' })).toBeVisible()
  },
}

export const DetailFailed: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/detail/:id'), () => failWith(500, 'The catalogue is unavailable'))),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText("Couldn't load the details for this title.")).toBeVisible()
    await expect(await within(dialog).findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const InLibrary: Story = {
  args: { item: ownedItem(1), inLibrarySeriesId: 1 },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('button', { name: 'View in library' })).toBeVisible()
    await expect(within(dialog).queryByRole('button', { name: 'Preview first chapter' })).toBeNull()
  },
}

export const WithAnimeAdaptation: Story = {
  args: { item: catalogueItem(6) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Anime coverage')).toBeVisible()
    await expect(await within(dialog).findByText('Mark ch. 1 to 22 watched')).toBeVisible()
  },
}

export const ReaderCohortHint: Story = {
  args: { item: catalogueItem(3) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    const badge = await within(dialog).findByText('Higher for readers like you')
    await expect(badge).toBeVisible()
    await userEvent.hover(badge)
    await expect(
      await within(document.body).findByText(
        '412 AniList readers with reading habits like yours scored this 0.7 higher than AniList readers overall.',
      ),
    ).toBeVisible()
  },
}

export const NoSynopsisOrReviews: Story = {
  args: { item: catalogueItem(14, { description: null }) },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('The catalogue has no synopsis for this one.')).toBeVisible()
  },
}

export const WithRerollDice: Story = {
  args: { onReroll: fn() },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('button', { name: 'Roll again' })).toBeVisible()
  },
}

/** Opened from a recommendation: the card's reason carries over as the header's kicker, and leads the panel. */
export const FromARecommendation: Story = {
  args: { item: { ...catalogueItem(0), becauseOfTitle: 'Iron Petal Academy' } },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(within(dialog).getAllByText('Feels like Iron Petal Academy')).toHaveLength(2))
  },
}

/** The panel above the reviews: the reader's own series first, then what it shares, then similar readers. */
export const WhyThisPick: Story = {
  args: {
    item: catalogueItem(0, { becauseOfTitle: 'Lanterns Over Kasumi', becauseOfId: '10001', coRecommended: true }),
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('heading', { name: 'Why this pick' })).toBeVisible()
    await expect(within(dialog).getByText('Shares what you like')).toBeVisible()
    await expect(within(dialog).getByText('Similar readers recommend it')).toBeVisible()
    await expect(await within(dialog).findByRole('link', { name: 'View Lanterns Over Kasumi' })).toHaveAttribute('href', '/series/1')
  },
}

/** A title from the catalogue was not picked for anyone, so there is no panel. */
export const NoReasonFromTheCatalogue: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('At a glance')).toBeVisible()
    await expect(within(dialog).queryByRole('heading', { name: 'Why this pick' })).toBeNull()
  },
}

export const OpenedOutsideRecommendations: Story = {
  args: { feedbackContext: undefined },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('button', { name: 'Thumbs up' })).toBeVisible()
    await expect(await within(dialog).findByRole('button', { name: 'Thumbs down' })).toBeVisible()
  },
}

export const ReaderAsksForTitle: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Ask for this')).toBeVisible()
  },
}

export const OpenPreviewReader: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Preview first chapter' }))
    await expect(await within(canvasElement.ownerDocument.body).findByRole('button', { name: 'Close preview' })).toBeVisible()
  },
}

export const CloseButton: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Close' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  },
}

const modalShortlist = shortlistMock([])

export const ShortlistFromTheModal: Story = {
  args: { savedFrom: { savedFrom: 'rail:trending' } },
  beforeEach: () => modalShortlist.reset(),
  parameters: { msw: discoverPage(...modalShortlist.handlers) },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Shortlist' }))
    await expect(await within(dialog).findByRole('button', { name: 'Shortlisted' })).toHaveAttribute('aria-pressed', 'true')
    await expect(await within(dialog).findByRole('textbox', { name: 'Note for later' })).toBeVisible()
    await waitFor(() => expect(modalShortlist.snapshot().map((e) => e.savedFrom)).toEqual(['rail:trending']))
  },
}

export const ShortlistHiddenWhenOwned: Story = {
  args: { item: ownedItem(3), inLibrarySeriesId: 3 },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByRole('heading', { level: 1 })).toBeVisible()
    await expect(within(dialog).queryByRole('button', { name: 'Shortlist' })).toBeNull()
  },
}

/** Jumps to "Where next", which is only asked for once the reader nears it or jumps there. */
async function whereNext(dialog: HTMLElement) {
  await userEvent.click(await within(dialog).findByRole('button', { name: 'Where next' }))
  return within(dialog).findByRole('region', { name: 'Where next' })
}

/** "Where next" closes the body: the mixed row, each card naming where it came from. */
export const WhereNext: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    const section = await whereNext(dialog)
    await expect(await within(section).findByRole('button', { name: 'Mixed' })).toBeVisible()
    await waitFor(() => expect(within(section).getAllByText('Reader pick').length).toBeGreaterThan(0))
    await userEvent.click(await within(section).findByRole('button', { name: /Deeper cuts/ }))
    await waitFor(() => expect(within(section).queryByText('Reader pick')).toBeNull())
  },
}

/** A hop swaps the series in place and starts the trail; Back returns to the first stop. */
export const HopAndStepBack: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    const section = await whereNext(dialog)
    const cards = await within(section).findAllByRole('button', { name: /^View and add/ })
    await userEvent.click(cards[0])
    const trail = await within(dialog).findByRole('navigation', { name: 'Trail' })
    await expect(await within(dialog).findByText(/Readers of The Salt Cartographer recommend this/)).toBeVisible()
    await userEvent.click(await within(trail).findByRole('button', { name: 'Back to The Salt Cartographer' }))
    await expect(await within(dialog).findByRole('heading', { name: 'The Salt Cartographer' })).toBeVisible()
  },
}

/** Opened from the reader's own series page: that series is the trail's first stop. */
export const FromTheSeriesPage: Story = {
  args: {
    item: catalogueItem(2),
    trailOrigin: { ...catalogueItem(5), providerId: '999001', title: 'My Own Series' },
  },
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    const trail = await within(dialog).findByRole('navigation', { name: 'Trail' })
    await expect(await within(trail).findByRole('button', { name: 'Back to My Own Series' })).toBeVisible()
  },
}
