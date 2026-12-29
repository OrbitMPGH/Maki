import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { metadataSettings } from '../../../.storybook/mocks/shared'
import {
  discoverPage,
  resetTabState,
  tasteProfileEmpty,
} from '../../../.storybook/mocks/discover'
import { shortlistEntries, shortlistMock } from '../../../.storybook/mocks/shortlist'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import DiscoverPage from './DiscoverPage'

const route = (initial: string) => ({ path: '/discover/:tab?', initialEntries: [initial] })

const meta = {
  component: DiscoverPage,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  parameters: { layout: 'fullscreen', router: route('/discover'), msw: discoverPage() },
} satisfies Meta<typeof DiscoverPage>

export default meta
type Story = StoryObj<typeof meta>

const nothingPersonal = [
  http.get(api('/recommendations/discover/recent'), () => HttpResponse.json(null)),
  http.get(api('/recommendations/discover/side-interests'), () => HttpResponse.json([])),
  http.post(api('/recommendations/discover/cohort'), () => HttpResponse.json(null)),
  http.get(api('/recommendations/discover/following'), () => HttpResponse.json({ creators: [] })),
  http.get(api('/recommendations/taste-profile'), () => HttpResponse.json(tasteProfileEmpty)),
]

export const Browse: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Trending this week' })).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'Readers like you also finished' })).toBeVisible()
    await expect(await canvas.findByRole('heading', { name: 'New from creators you follow' })).toBeVisible()
  },
}

export const BrowseLoading: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/discover'), () => neverResolve()),
      http.get(api('/recommendations/discover/recent'), () => neverResolve()),
      http.get(api('/recommendations/discover/side-interests'), () => neverResolve()),
      http.get(api('/recommendations/discover/genres'), () => neverResolve()),
      http.post(api('/recommendations/discover/cohort'), () => neverResolve()),
      http.get(api('/recommendations/discover/following'), () => neverResolve()),
    ),
  },
}

export const BrowseError: Story = {
  parameters: {
    msw: discoverPage(http.get(api('/recommendations/discover'), () => failWith(500, 'The catalogue query timed out'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Catalogue unavailable')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Try again' })).toBeVisible()
  },
}

export const NoLocalDatabase: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/settings/metadata'), () => HttpResponse.json({ ...metadataSettings, dumpPresent: false })),
      http.get(api('/recommendations/discover'), () =>
        failWith(400, 'The local MangaBaka database is not installed.', 'error.metadata.noDump'),
      ),
      http.get(api('/recommendations/discover/genres'), () => HttpResponse.json([])),
      ...nothingPersonal,
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Catalogue unavailable')).toBeVisible()
    // The Callout says it; the global query toast stays quiet.
    await pastTheClaimWindow()
    await expect(toastsSaying('The local MangaBaka database is not installed.')).toHaveLength(0)
  },
}

export const BrowseEmptyCatalogue: Story = {
  parameters: {
    msw: discoverPage(
      http.get(api('/recommendations/discover'), () => HttpResponse.json([])),
      http.get(api('/recommendations/discover/genres'), () => HttpResponse.json([])),
      ...nothingPersonal,
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing to browse yet')).toBeVisible()
  },
}

export const BrowseNewReader: Story = {
  parameters: { msw: discoverPage(...nothingPersonal) },
}

export const BrowseReader: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Trending this week' })).toBeVisible()
  },
}

export const DetailModal: Story = {
  play: async ({ canvas, canvasElement }) => {
    const cards = await canvas.findAllByRole('button', { name: /^View and add / })
    cards[0].click()
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByText('Synopsis')).toBeVisible()
  },
}

/** Opens the first rail's Show all and returns its view. */
async function openShowMore(canvas: ReturnType<typeof within>, canvasElement: HTMLElement, click: (el: Element) => Promise<void>) {
  const heading = await canvas.findByRole('heading', { name: 'Because of what you read lately' })
  await click(within(heading.closest('.section-header') as HTMLElement).getByRole('button', { name: 'Show all' }))
  return waitFor(() => {
    const view = canvasElement.querySelector<HTMLElement>('section.rail-expand')
    if (!view) throw new Error('Show all view not open')
    return view
  })
}

export const ExpandedRail: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Drawn in place of the sections, not as a dialog: the page's tabs give way to it.
    const view = await openShowMore(canvas, canvasElement, (el) => userEvent.click(el))
    await waitFor(() => expect(canvas.queryByRole('tab', { name: 'Recommended' })).toBeNull())
    await expect(await within(view).findByRole('toolbar', { name: 'Filters' })).toBeVisible()
    await userEvent.click(await within(view).findByRole('button', { name: 'More filter actions' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('menuitem', { name: 'Hidden everywhere (2)' })).toBeVisible()
  },
}

/** Its back link brings the sections and the tabs back. */
export const ExpandedRailBack: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const view = await openShowMore(canvas, canvasElement, (el) => userEvent.click(el))
    await userEvent.click(within(view).getByRole('button', { name: 'Discover' }))
    await expect(await canvas.findByRole('tab', { name: 'Recommended' })).toBeVisible()
    await expect(view).not.toBeInTheDocument()
  },
}

/** A cohort filter with zero matches returns null from the API and must render the empty state without looping. */
export const EmptyFilteredCohort: Story = {
  parameters: {
    msw: discoverPage(
      http.post(api('/recommendations/discover/cohort'), async ({ request }) => {
        const body = (await request.json()) as { filters?: { statuses?: string[] } }
        if (body.filters?.statuses?.length) return HttpResponse.json(null)
        return undefined
      }),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const heading = await canvas.findByRole('heading', { name: 'Readers like you also finished' })
    const section = heading.closest('section')!
    await userEvent.click(await within(section).findByRole('button', { name: 'Show all' }))
    const view = await waitFor(() => {
      const el = canvasElement.querySelector<HTMLElement>('section.rail-expand')
      if (!el) throw new Error('Show all view not open')
      return el
    })
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await within(view).findByRole('button', { name: /^Status/ }))
    await userEvent.click(await body.findByRole('button', { name: 'Completed' }))
    await expect(await within(view).findByText('No matches')).toBeVisible()
  },
}

/**
 * A card opened from "Show all" opens the detail modal over the view. Browser Back steps the
 * card's trail, then closes the card, then the "Show all" view, each in turn.
 */
export const DetailOverExpandedRail: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const history = canvasElement.ownerDocument.defaultView!.history
    const view = await openShowMore(canvas, canvasElement, (el) => userEvent.click(el))
    await userEvent.click((await within(view).findAllByRole('button', { name: /^View and add / }))[0])
    const detail = await body.findByRole('dialog')
    await userEvent.click(await within(detail).findByRole('button', { name: 'Where next' }))
    const section = await within(detail).findByRole('region', { name: 'Where next' })
    await userEvent.click((await within(section).findAllByRole('button', { name: /^View and add / }))[0])
    const trail = await within(detail).findByRole('navigation', { name: 'Trail' })
    await waitFor(() =>
      expect(within(trail).getByRole('button', { name: /^Stop 2:/ })).toHaveAttribute('aria-current', 'step'),
    )

    history.back()
    await waitFor(() =>
      expect(within(trail).getByRole('button', { name: /^Stop 1:/ })).toHaveAttribute('aria-current', 'step'),
    )
    await expect(body.getByRole('dialog')).toBe(detail)

    history.back()
    await waitFor(() => expect(body.queryAllByRole('dialog')).toHaveLength(0))
    await expect(view).toBeVisible()

    history.back()
    await waitFor(() => expect(view).not.toBeInTheDocument())
    await expect(await canvas.findByRole('tab', { name: 'Recommended' })).toBeVisible()
  },
}

export const EditLayout: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More options' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('menuitem', { name: 'Edit layout' }))
    await waitFor(() => expect(canvas.getByRole('tab', { name: 'Recommended' })).toBeDisabled())
  },
}

export const Recommended: Story = {
  parameters: { router: route('/discover/recommended') },
  play: async ({ canvas }) => {
    const similarTab = await canvas.findByRole('tab', { name: /Because of what you collect/ })
    await expect(similarTab).toHaveAttribute('aria-selected', 'true')
    await expect(await canvas.findByRole('tab', { name: /Related to your library/ })).toBeVisible()
    // Page 2 auto-loads as the sentinel enters the viewport, with no Show all button.
    await expect(await canvas.findByText('All 9 picks shown')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Show all' })).toBeNull()
  },
}

export const YourTaste: Story = {
  parameters: { router: route('/discover/taste') },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('How you read', {}, { timeout: 8000 })).toBeVisible()
  },
}

const shortlistTab = shortlistMock(shortlistEntries)

export const Shortlist: Story = {
  beforeEach: () => shortlistTab.reset(),
  parameters: { router: route('/discover/shortlist'), msw: discoverPage(...shortlistTab.handlers) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Changed since you saved them' })).toBeVisible()
    await expect(await canvas.findByRole('tab', { name: /^Shortlist/ })).toHaveAttribute('aria-selected', 'true')
  },
}
