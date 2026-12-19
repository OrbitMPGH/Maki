import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, within } from 'storybook/test'
import { getFail, getJson } from '../../../.storybook/mocks/api'
import { chaptersFor } from '../../../.storybook/mocks/series/fixtures'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { clickBtn, dialogOf, seeRole, seeText, type ClickUser } from '../../../.storybook/storyHelpers'
import { ComparePicker } from './ComparePicker'

const series = [
  { id: 1, title: 'Starlit Ferry', displayTitle: 'Starlit Ferry', sortTitle: 'Starlit Ferry' },
  { id: 2, title: 'The Ninth Kitchen', displayTitle: 'The Ninth Kitchen', sortTitle: 'Ninth Kitchen' },
]
const meta = {
  component: ComparePicker, tags: ['ai-generated'], args: { opened: true, onClose: fn(), onPick: fn() },
  parameters: { msw: settingsMsw(getJson('/series', series), getJson('/chapter', [])) },
} satisfies Meta<typeof ComparePicker>
export default meta
type Story = StoryObj<typeof meta>
const modalOf = (el: HTMLElement) => dialogOf('Pick another page', el)
const pickFirst = async (el: HTMLElement, user: ClickUser) => { const m = await modalOf(el); await clickBtn(m, user, 'Starlit Ferry'); return m }

export const PickASeries: Story = { play: async ({ canvasElement }) => { await seeRole(await modalOf(canvasElement), 'button', 'Starlit Ferry') } }
export const SearchMatchesNothing: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const m = await modalOf(canvasElement)
    await userEvent.type(await m.findByRole('textbox', { name: 'Search your series' }), 'zzzz')
    const empty = await seeText(m, 'No series match that search')
    await clickBtn(within(empty.closest('.empty-state') as HTMLElement), userEvent, 'Clear search')
    await seeRole(m, 'button', 'Starlit Ferry')
  },
}
export const NoChapterFiles: Story = { play: async ({ canvasElement, userEvent }) => { await seeText(await pickFirst(canvasElement, userEvent), 'This series has no chapter files to compare') } }
export const SeriesFailToLoad: Story = {
  parameters: { msw: settingsMsw(getFail('/series', 500)) },
  play: async ({ canvasElement }) => { await seeText(await modalOf(canvasElement), "Couldn't load your series") },
}
export const ClearedPageStaysEmpty: Story = {
  parameters: { msw: settingsMsw(getJson('/series', series), getJson('/chapter', chaptersFor(1, { limit: 3, trailingMissing: 0 }))) },
  play: async ({ canvasElement, userEvent }) => {
    const m = await pickFirst(canvasElement, userEvent)
    await clickBtn(m, userEvent, /Ch\. ?1\b/)
    const page = await m.findByRole('textbox', { name: 'Page' })
    await expect(page).toHaveValue('')
    await expect(page).toHaveAttribute('placeholder', '12')
    await userEvent.type(page, '5')
    await expect(page).toHaveValue('5')
    await userEvent.clear(page)
    await expect(page).toHaveValue('')
    await expect(m.getByRole('button', { name: 'Compare this page' })).toBeEnabled()
  },
}
