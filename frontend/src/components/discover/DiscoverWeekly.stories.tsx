import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { LAST_WEEK, weeklyHandlers, weeklyIssue } from '../../../.storybook/mocks/discoverWeekly'
import type { ShortlistIdsResponse } from '../../api/shortlist'
import type { RecommendationItem } from '../../api/hooks'
import { DiscoverWeeklySection, HomeWeeklySection } from './DiscoverWeekly'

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

/** Home's row: equal posters with their reasons. */
export const HomeRow: StoryObj<typeof HomeWeeklySection> = {
  render: (args) => <HomeWeeklySection {...args} />,
  parameters: { msw: discoverPage(saved([Number(five.picks[1].item.providerId)]), ...weeklyHandlers(five)) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Discover Weekly' })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('article')).toHaveLength(5))
  },
}

/** Home leaves the row out when the week has nothing to show. */
export const HomeEmpty: StoryObj<typeof HomeWeeklySection> = {
  render: (args) => <HomeWeeklySection {...args} />,
  parameters: { msw: discoverPage(...weeklyHandlers(weeklyIssue(0, { state: 'NoMatches' }))) },
  play: async ({ canvas }) => {
    await new Promise((r) => setTimeout(r, 300))
    await expect(canvas.queryByRole('heading', { name: 'Discover Weekly' })).toBeNull()
  },
}
