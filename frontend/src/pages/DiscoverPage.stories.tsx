import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, getFail, getHang, getJson, getRoutes, neverResolve, postJson } from '../../.storybook/mocks/api'
import { metadataSettings } from '../../.storybook/mocks/shared'
import { discoverPage, resetTabState, tasteProfileEmpty } from '../../.storybook/mocks/discover'
import { shortlistEntries, shortlistMock } from '../../.storybook/mocks/shortlist'
import { pastTheClaimWindow, toastsSaying } from '../../.storybook/mocks/toasts'
import { bodyOf, clickBtn, clickRole, dialogOf, isDisabled, noRole, rolePlay, route, seeRole, seeRoles, seeText, textPlay, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import DiscoverPage from './DiscoverPage'

const at = (url: string) => route('/discover/:tab?', [url])
const meta = {
  component: DiscoverPage, tags: ['ai-generated'], beforeEach: resetTabState,
  parameters: { layout: 'fullscreen', ...at('/discover'), msw: discoverPage() },
} satisfies Meta<typeof DiscoverPage>
export default meta
type Story = StoryObj<typeof meta>

const nothingPersonal = [
  ...getRoutes({
    '/recommendations/discover/recent': null,
    '/recommendations/discover/side-interests': [],
    '/recommendations/discover/following': { creators: [] },
    '/recommendations/taste-profile': tasteProfileEmpty,
  }),
  postJson('/recommendations/discover/cohort', null),
]
const waitExpand = (el: HTMLElement) => waitFor(() => {
  const view = el.querySelector<HTMLElement>('section.rail-expand')
  if (!view) throw new Error('Show more view not open')
  return view
})
async function openShowMore(canvas: Scope, el: HTMLElement, user: ClickUser) {
  await user.click((await canvas.findAllByRole('button', { name: 'Show more' }))[0])
  return waitExpand(el)
}

export const Browse: Story = {
  play: async ({ canvas }) => { await seeRoles(canvas, 'heading', 'Trending this week', 'Readers like you also finished', 'New from creators you follow') },
}
export const BrowseLoading: Story = {
  parameters: {
    msw: discoverPage(
      ...['/recommendations/discover', '/recommendations/discover/recent', '/recommendations/discover/side-interests', '/recommendations/discover/genres', '/recommendations/discover/following'].map(getHang),
      http.post(api('/recommendations/discover/cohort'), neverResolve),
    ),
  },
}
export const BrowseError: Story = {
  parameters: { msw: discoverPage(getFail('/recommendations/discover', 500, 'The catalogue query timed out')) },
  play: async ({ canvas }) => { await seeText(canvas, 'Catalogue unavailable'); await seeRole(canvas, 'button', 'Try again') },
}
export const NoLocalDatabase: Story = {
  parameters: {
    msw: discoverPage(
      getJson('/settings/metadata', { ...metadataSettings, dumpPresent: false }),
      getFail('/recommendations/discover', 400, 'The local MangaBaka database is not installed.', 'error.metadata.noDump'),
      getJson('/recommendations/discover/genres', []),
      ...nothingPersonal,
    ),
  },
  play: async ({ canvas }) => {
    await seeText(canvas, 'Catalogue unavailable')
    await pastTheClaimWindow()
    await expect(toastsSaying('The local MangaBaka database is not installed.')).toHaveLength(0)
  },
}
export const BrowseEmptyCatalogue: Story = {
  parameters: { msw: discoverPage(...getRoutes({ '/recommendations/discover': [], '/recommendations/discover/genres': [] }), ...nothingPersonal) },
  play: textPlay('Nothing to browse yet'),
}
export const BrowseNewReader: Story = { parameters: { msw: discoverPage(...nothingPersonal) } }
export const BrowseReader: Story = { parameters: { auth: 'reader' }, play: rolePlay('heading', 'Trending this week') }
export const DetailModal: Story = {
  play: async ({ canvas, canvasElement }) => {
    ;(await canvas.findAllByRole('button', { name: /^View and add / }))[0].click()
    await seeText(await dialogOf(undefined, canvasElement), 'Synopsis')
  },
}
export const ExpandedRail: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const view = within(await openShowMore(canvas, canvasElement, userEvent))
    await waitFor(() => expect(canvas.queryByRole('tab', { name: 'Recommended' })).toBeNull())
    await seeRole(view, 'toolbar', 'Filters')
    await clickBtn(view, userEvent, 'More filter actions')
    await seeRole(bodyOf(canvasElement), 'menuitem', 'Hidden everywhere (2)')
  },
}
export const ExpandedRailBack: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const view = await openShowMore(canvas, canvasElement, userEvent)
    await userEvent.click(within(view).getByRole('button', { name: 'Discover' }))
    await seeRole(canvas, 'tab', 'Recommended')
    await expect(view).not.toBeInTheDocument()
  },
}
export const EmptyFilteredCohort: Story = {
  parameters: {
    msw: discoverPage(http.post(api('/recommendations/discover/cohort'), async ({ request }) => {
      const body = (await request.json()) as { filters?: { statuses?: string[] } }
      return body.filters?.statuses?.length ? HttpResponse.json(null) : undefined
    })),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const section = (await canvas.findByRole('heading', { name: 'Readers like you also finished' })).closest('section')!
    await clickBtn(within(section), userEvent, 'Show more')
    const view = within(await waitExpand(canvasElement))
    await clickBtn(view, userEvent, /^Status/)
    await clickBtn(bodyOf(canvasElement), userEvent, 'Completed')
    await seeText(view, 'No matches')
  },
}
export const DetailOverExpandedRail: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = bodyOf(canvasElement)
    const history = canvasElement.ownerDocument.defaultView!.history
    const view = await openShowMore(canvas, canvasElement, userEvent)
    await userEvent.click((await within(view).findAllByRole('button', { name: /^View and add / }))[0])
    const detail = await body.findByRole('dialog')
    const dScope = within(detail)
    await clickBtn(dScope, userEvent, 'Where next')
    const section = await dScope.findByRole('region', { name: 'Where next' })
    await userEvent.click((await within(section).findAllByRole('button', { name: /^View and add / }))[0])
    const trail = within(await dScope.findByRole('navigation', { name: 'Trail' }))
    await waitFor(() => expect(trail.getByRole('button', { name: /^Stop 2:/ })).toHaveAttribute('aria-current', 'step'))
    history.back()
    await waitFor(() => expect(trail.getByRole('button', { name: /^Stop 1:/ })).toHaveAttribute('aria-current', 'step'))
    await expect(body.getByRole('dialog')).toBe(detail)
    history.back()
    await waitFor(() => expect(body.queryAllByRole('dialog')).toHaveLength(0))
    await expect(view).toBeVisible()
    history.back()
    await waitFor(() => expect(view).not.toBeInTheDocument())
    await seeRole(canvas, 'tab', 'Recommended')
  },
}
export const EditLayout: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'More options')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Edit layout')
    await isDisabled(canvas, 'tab', 'Recommended')
  },
}
export const Recommended: Story = {
  parameters: at('/discover/recommended'),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('tab', { name: /Because of what you collect/ })).toHaveAttribute('aria-selected', 'true')
    await seeRole(canvas, 'tab', /Related to your library/)
    await seeText(canvas, 'All 9 picks shown')
    await noRole(canvas, 'button', 'Show more')
  },
}
export const YourTaste: Story = {
  parameters: at('/discover/taste'),
  play: async ({ canvas }) => { await expect(await canvas.findByText('How you read', {}, { timeout: 8000 })).toBeVisible() },
}
const shortlistTab = shortlistMock(shortlistEntries)
export const Shortlist: Story = {
  beforeEach: () => shortlistTab.reset(),
  parameters: { ...at('/discover/shortlist'), msw: discoverPage(...shortlistTab.handlers) },
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'Changed since you saved them')
    await expect(await canvas.findByRole('tab', { name: /^Shortlist/ })).toHaveAttribute('aria-selected', 'true')
  },
}
