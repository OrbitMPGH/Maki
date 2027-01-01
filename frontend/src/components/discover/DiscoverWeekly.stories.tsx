import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { catalogueItem, discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { LAST_WEEK, weeklyHandlers, weeklyIssue } from '../../../.storybook/mocks/discoverWeekly'
import type { ShortlistIdsResponse } from '../../api/shortlist'
import type { RecommendationItem } from '../../api/hooks'
import { DiscoverWeeklySection } from './DiscoverWeekly'

const five = weeklyIssue(5)
const ownedId = five.picks[2].item.providerId
const seriesIdFor = (item: RecommendationItem) => (item.providerId === ownedId ? 3 : null)

const saved = (ids: number[]) =>
  http.get(api('/shortlist/ids'), () => HttpResponse.json({ ids, count: ids.length } satisfies ShortlistIdsResponse))

const meta = {
  component: DiscoverWeeklySection,
  tags: ['ai-generated'],
  beforeEach: resetTabState,
  args: { enabled: true, seriesIdFor, onOpen: fn() },
  parameters: { layout: 'padded', msw: discoverPage(...weeklyHandlers(five)) },
} satisfies Meta<typeof DiscoverWeeklySection>

export default meta
type Story = StoryObj<typeof meta>

/** Five picks. The arrow keys move the selection; pressing the chosen cover opens the detail card. */
export const FivePicks: Story = {
  play: async ({ args, canvas, userEvent }) => {
    const first = await canvas.findByRole('button', { name: new RegExp(`^${five.picks[0].item.title}\\.`) })
    await waitFor(() => expect(first).toHaveAttribute('aria-pressed', 'true'))
    first.focus()
    for (let i = 0; i < 4; i++) await userEvent.keyboard('{ArrowRight}')
    const last = canvas.getByRole('button', { name: new RegExp(`^${five.picks[4].item.title}\\.`) })
    await waitFor(() => expect(last).toHaveAttribute('aria-pressed', 'true'))
    await expect(last).toHaveFocus()
    await expect(await canvas.findByRole('heading', { name: five.picks[4].item.title })).toBeVisible()
    await userEvent.click(last)
    await waitFor(() => expect(args.onOpen).toHaveBeenCalledWith(five.picks[4].item, expect.objectContaining({ savedFrom: 'rail:weekly' })))
  },
}

export const ThreePicks: Story = {
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(3))) },
}

/** One pick shows its whole cover and no strips. */
export const OnePick: Story = {
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(1))) },
}

/** An owned pick offers Open series; a shortlisted one is counted in the footer. */
export const OwnedAndShortlisted: Story = {
  parameters: { msw: discoverPage(saved([Number(five.picks[0].item.providerId)]), ...weeklyHandlers(five)) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('5 picks, 1 shortlisted')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: new RegExp(`^${five.picks[2].item.title}\\.`) }))
    await expect(await canvas.findByRole('button', { name: `Open series: ${five.picks[2].item.title}` })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Details' })).toBeVisible()
    // Where the main button opens the details, no second one does the same.
    await userEvent.click(canvas.getByRole('button', { name: new RegExp(`^${five.picks[1].item.title}\\.`) }))
    await expect(await canvas.findByRole('button', { name: `View and add ${five.picks[1].item.title}` })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Details' })).toBeNull()
  },
}

/** Earlier weeks open from the menu; Back to this week returns in one step. */
export const EarlierWeek: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Previous weeks' }))
    const menu = await within(canvasElement.ownerDocument.body).findByRole('menu')
    const rows = await within(menu).findAllByRole('menuitem')
    await userEvent.click(rows[1])
    await expect(await canvas.findByText('Earlier week')).toBeVisible()
    await expect(await canvas.findByText(/Picked for you on/)).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Back to this week' }))
    await waitFor(() => expect(canvas.queryByText('Earlier week')).toBeNull())
  },
}

export const ArchivedWeek: Story = {
  beforeEach: () => {
    resetTabState()
    sessionStorage.setItem('maki.discoverWeekly.week', LAST_WEEK)
  },
}

export const NotEnoughSignals: Story = {
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(0, { state: 'InsufficientSignals', earlierWeek: null }))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No picks this week')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Earlier week' })).toBeDisabled()
  },
}

export const CatalogueUnavailable: Story = {
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(0, { state: 'CatalogueUnavailable' }))) },
}

export const NothingMatched: Story = {
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(0, { state: 'NoMatches' }))) },
}

/** Every pick was hidden or put out of reach after the week was chosen. Nothing replaces them. */
export const Restricted: Story = {
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(0))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing left to show this week')).toBeVisible()
  },
}

const phone = { viewport: { value: 'mobile1', isRotated: false } }
const faceOf = (title: string) => ({ name: new RegExp(`^${title}\\.`) })

/** On a phone: the dots and a neighbour's cover bring a pick to the middle; the middle one opens the window. */
export const PhoneSwipe: Story = {
  globals: phone,
  play: async ({ args, canvas, userEvent }) => {
    const [first, second, , fourth] = five.picks.map((p) => p.item.title)
    await waitFor(() => expect(canvas.getByRole('button', faceOf(first))).toHaveAttribute('aria-current', 'true'))
    await expect(await canvas.findByRole('heading', { name: first })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', faceOf(second)))
    await waitFor(() => expect(canvas.getByRole('button', faceOf(second))).toHaveAttribute('aria-current', 'true'))
    await expect(args.onOpen).not.toHaveBeenCalled()
    await userEvent.click(canvas.getByRole('button', { name: 'Pick 4 of 5' }))
    await waitFor(() => expect(canvas.getByRole('heading', { name: fourth })).toBeVisible())
    await expect(canvas.queryByRole('button', { name: 'Details' })).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: `View and add ${fourth}` }))
    await waitFor(() =>
      expect(args.onOpen).toHaveBeenCalledWith(five.picks[3].item, expect.objectContaining({ savedFrom: 'rail:weekly' })),
    )
  },
}

/** One pick stands in the middle, without dots. */
export const PhoneOnePick: Story = {
  globals: phone,
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(1))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: `View and add ${five.picks[0].item.title}` })).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Pick 1/ })).toBeNull()
  },
}

export const PhoneTwoPicks: Story = {
  globals: phone,
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(2))) },
}

const odd = weeklyIssue(4)
odd.picks[0] = { ...odd.picks[0], item: { ...odd.picks[0].item, title: catalogueItem(24).title } }
odd.picks[1] = { ...odd.picks[1], item: { ...odd.picks[1].item, coverUrl: null, thumbUrl: null, thumbUrlHiDpi: null } }

/** A title past two lines is cut, and a pick without a cover shows its name on the card. */
export const PhoneLongTitleAndNoCover: Story = {
  globals: phone,
  parameters: { msw: discoverPage(...weeklyHandlers(odd)) },
}

export const PhoneOwnedAndShortlisted: Story = {
  globals: phone,
  parameters: { msw: discoverPage(saved([Number(five.picks[0].item.providerId)]), ...weeklyHandlers(five)) },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('5 picks, 1 shortlisted')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: `Remove ${five.picks[0].item.title} from your shortlist` })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Pick 3 of 5' }))
    await expect(await canvas.findByRole('button', { name: `Open series: ${five.picks[2].item.title}` })).toBeVisible()
  },
}

/** Someone who may only ask gets Request in the same place. */
export const PhoneRequestOnly: Story = {
  globals: phone,
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: `Request: ${five.picks[0].item.title}` })).toBeVisible()
  },
}
