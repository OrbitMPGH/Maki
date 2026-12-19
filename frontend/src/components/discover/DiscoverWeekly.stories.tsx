import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { getJson } from '../../../.storybook/mocks/api'
import { discoverPage, resetTabState } from '../../../.storybook/mocks/discover'
import { LAST_WEEK, weeklyHandlers, weeklyIssue } from '../../../.storybook/mocks/discoverWeekly'
import { bodyOf, calledWith, clickBtn, isDisabled, seeRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import type { ShortlistIdsResponse } from '../../api/shortlist'
import type { RecommendationItem } from '../../api/hooks'
import { DiscoverWeeklySection } from './DiscoverWeekly'

const five = weeklyIssue(5)
const ownedId = five.picks[2].item.providerId
const seriesIdFor = (item: RecommendationItem) => (item.providerId === ownedId ? 3 : null)
const issueMsw = (...args: Parameters<typeof weeklyIssue>) => ({ msw: discoverPage(...weeklyHandlers(weeklyIssue(...args))) })

const meta = {
  component: DiscoverWeeklySection, tags: ['ai-generated'], beforeEach: resetTabState,
  args: { enabled: true, seriesIdFor, onOpen: fn() }, parameters: { layout: 'padded', msw: discoverPage(...weeklyHandlers(five)) },
} satisfies Meta<typeof DiscoverWeeklySection>
export default meta
type Story = StoryObj<typeof meta>

export const FivePicks: Story = {
  play: async ({ args, canvas, userEvent }) => {
    const first = await canvas.findByRole('button', { name: new RegExp(`^${five.picks[0].item.title}\\.`) })
    await waitFor(() => expect(first).toHaveAttribute('aria-pressed', 'true'))
    first.focus()
    for (let i = 0; i < 4; i++) await userEvent.keyboard('{ArrowRight}')
    const last = canvas.getByRole('button', { name: new RegExp(`^${five.picks[4].item.title}\\.`) })
    await waitFor(() => expect(last).toHaveAttribute('aria-pressed', 'true'))
    await expect(last).toHaveFocus()
    await seeRole(canvas, 'heading', five.picks[4].item.title)
    await userEvent.click(last)
    await calledWith(args.onOpen, five.picks[4].item, expect.objectContaining({ savedFrom: 'rail:weekly' }))
  },
}
export const ThreePicks: Story = { parameters: issueMsw(3) }
export const OnePick: Story = { parameters: issueMsw(1) }
export const OwnedAndShortlisted: Story = {
  parameters: {
    msw: discoverPage(
      getJson('/shortlist/ids', { ids: [Number(five.picks[0].item.providerId)], count: 1 } satisfies ShortlistIdsResponse),
      ...weeklyHandlers(five),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, '5 picks, 1 shortlisted')
    await clickBtn(canvas, userEvent, new RegExp(`^${five.picks[2].item.title}\\.`))
    await seeRole(canvas, 'button', `Open series: ${five.picks[2].item.title}`)
  },
}
export const EarlierWeek: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Previous weeks')
    const rows = await within(await bodyOf(canvasElement).findByRole('menu')).findAllByRole('menuitem')
    await userEvent.click(rows[1])
    await seeText(canvas, 'Earlier week', /Picked for you on/)
    await clickBtn(canvas, userEvent, 'Back to this week')
    await waitFor(() => expect(canvas.queryByText('Earlier week')).toBeNull())
  },
}
export const ArchivedWeek: Story = { beforeEach: () => { resetTabState(); sessionStorage.setItem('maki.discoverWeekly.week', LAST_WEEK) } }
export const NotEnoughSignals: Story = {
  parameters: issueMsw(0, { state: 'InsufficientSignals', earlierWeek: null }),
  play: async ({ canvas }) => { await seeText(canvas, 'No picks this week'); await isDisabled(canvas, 'button', 'Earlier week') },
}
export const CatalogueUnavailable: Story = { parameters: issueMsw(0, { state: 'CatalogueUnavailable' }) }
export const NothingMatched: Story = { parameters: issueMsw(0, { state: 'NoMatches' }) }
export const Restricted: Story = { parameters: issueMsw(0), play: textPlay('Nothing left to show this week') }
