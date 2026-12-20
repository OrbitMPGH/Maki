import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, getJson } from '../../.storybook/mocks/api'
import { paletteSeries } from '../../.storybook/mocks/shell/series'
import { bodyOf, clickBtn, clickRole, noRole, noText, seeRole, seeText, type Scope } from '../../.storybook/storyHelpers'
import { ALL_ITEMS } from '../nav'
import CommandPalette from './CommandPalette'

const INPUT_NAME = 'Jump to a series, page or setting…'
const meta = { component: CommandPalette, tags: ['ai-generated'], args: { navItems: ALL_ITEMS }, parameters: { layout: 'centered', msw: [getJson('/series', paletteSeries)] } } satisfies Meta<typeof CommandPalette>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const paletteStory = (run: (b: Scope, input: HTMLElement, ctx: PlayCtx) => Promise<void>, query?: string, extra?: Omit<Story, 'play'>): Story => ({
  ...extra,
  play: async (ctx) => {
    await clickBtn(ctx.canvas, ctx.userEvent, /^Search/)
    const b = bodyOf(ctx.canvasElement)
    const input = await b.findByRole('combobox', { name: INPUT_NAME })
    if (query) await ctx.userEvent.type(input, query)
    await run(b, input, ctx)
  },
})
const shortcutPlay = (before?: (ctx: PlayCtx) => Promise<unknown>): Story['play'] => async (ctx) => {
  await before?.(ctx)
  await ctx.userEvent.keyboard('{Control>}k{/Control}')
  await waitFor(async () => expect(await bodyOf(ctx.canvasElement).findByRole('combobox', { name: INPUT_NAME })).toBeVisible())
}
export const Closed: Story = { play: async ({ canvas }) => { await seeRole(canvas, 'button', /^Search/); await seeText(canvas, 'Search') } }
export const Opened = paletteStory(async (b, input) => {
  await waitFor(() => expect(input).toHaveFocus())
  await waitFor(async () => expect(await b.findByRole('option', { name: /Library/ })).toBeVisible())
  await waitFor(() => expect(b.getAllByRole('option')).toHaveLength(ALL_ITEMS.length + 1))
  await expect(b.getByRole('option', { name: /Notifications/ })).toBeVisible()
})
export const OpenedWithShortcut: Story = { play: shortcutPlay() }
export const OpenedWithShortcutFromField: Story = {
  decorators: [(Story) => (<><input aria-label="Filter library" /><Story /></>)], play: shortcutPlay(({ canvas, userEvent }) => clickRole(canvas, userEvent, 'textbox', 'Filter library')),
}
export const SearchSeries = paletteStory(async (b) => {
  const option = await b.findByRole('option', { name: /Paper Moon Detective/ })
  await waitFor(() => expect(option).toBeVisible())
  await seeText(within(option), 'Hiatus')
  await seeRole(b, 'option', /Search for “moon”/)
}, 'moon')
export const SearchByOtherTitle = paletteStory(async (b) => {
  const option = await b.findByRole('option', { name: /Paper Moon Detective/ })
  await expect(await within(option).findByText('紙の月')).toHaveProperty('tagName', 'MARK')
  await expect(option).toHaveTextContent('紙の月探偵')
}, '紙の月')
export const SearchSetting = paletteStory(async (b) => {
  await waitFor(() => expect(b.getAllByRole('option').some((o: HTMLElement) => /Settings ›/.test(o.textContent ?? ''))).toBe(true))
}, 'appearance')
export const ArrowKeysMoveSelection = paletteStory(async (b, _i, { userEvent }) => {
  const options = await b.findAllByRole('option')
  await waitFor(() => expect(options[0]).toHaveAttribute('aria-selected', 'true'))
  await userEvent.keyboard('{ArrowDown}')
  await waitFor(() => expect(b.getAllByRole('option')[1]).toHaveAttribute('aria-selected', 'true'))
  await userEvent.keyboard('{ArrowUp}{ArrowUp}')
  await waitFor(() => expect(b.getAllByRole('option').at(-1)).toHaveAttribute('aria-selected', 'true'))
}, 'a')
export const NoSeriesMatch = paletteStory(async (b) => {
  const options = await b.findAllByRole('option')
  await waitFor(() => { expect(options).toHaveLength(1); expect(options[0]).toHaveTextContent('Search for “zzzqx”'); expect(options[0]).toHaveTextContent('Add series') })
}, 'zzzqx')
export const ReaderSeesRequest = paletteStory(async (b) => {
  await waitFor(() => expect(b.getByRole('option', { name: /Search for/ })).toHaveTextContent('Request series'))
}, 'zzzqx', { parameters: { auth: 'reader' } })
export const LibraryStillLoading = paletteStory(async (b, _i, { canvasElement }) => {
  await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[aria-busy]')).not.toBeNull())
  await noText(b, 'No matches')
}, 'zzzqx', { args: { navItems: [] }, parameters: { msw: [getHang('/series')] } })
export const LibraryFailed = paletteStory(async (b) => {
  await seeText(b, "Couldn't search your library")
  await expect(b.getByRole('button', { name: 'Retry' })).toBeVisible()
  await noText(b, 'No matches')
}, 'lantern', { parameters: { msw: [getFail('/series', 500)] } })
export const NotificationsWithoutNavItems = paletteStory(async (b) => {
  await waitFor(async () => expect(await b.findByRole('option', { name: /Notifications/ })).toBeVisible())
  await waitFor(() => expect(b.getAllByRole('option')).toHaveLength(1))
}, undefined, { args: { navItems: [] } })
export const ReboundKeysLeaveTypingAndButtonsAlone: Story = {
  parameters: { msw: [getJson('/series', paletteSeries), getJson('/settings/shortcuts', { bindings: { 'app.search': ['j', 'Enter'] } })] },
  decorators: [(Story) => (<><input aria-label="Filter library" /><button type="button" onClick={(e) => (e.currentTarget.textContent = 'Pressed')}>Press me</button><Story /></>)],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Search/ })).toHaveTextContent('J'))
    await clickRole(canvas, userEvent, 'textbox', 'Filter library')
    await userEvent.keyboard('jo')
    await expect(canvas.getByRole('textbox', { name: 'Filter library' })).toHaveValue('jo')
    canvas.getByRole('button', { name: 'Press me' }).focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Pressed' })).toBeVisible())
    await noRole(bodyOf(canvasElement), 'combobox', INPUT_NAME)
  },
}
export const ClearsTheQuery = paletteStory(async (b, input, { userEvent }) => {
  await noRole(b, 'button', 'Clear search')
  await userEvent.type(input, 'moon')
  await clickBtn(b, userEvent, 'Clear search')
  await waitFor(() => { expect(input).toHaveValue(''); expect(input).toHaveFocus(); expect(b.getAllByRole('option')).toHaveLength(ALL_ITEMS.length + 1) })
})
