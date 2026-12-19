import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getJson } from '../../../.storybook/mocks/api'
import {
  bodyOf, clickBtn, dialogOf, isEnabled, noRole, seeRole, seeText,
  type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { KeyboardShortcutsSection } from './KeyboardShortcutsSection'

const meta = { component: KeyboardShortcutsSection, tags: ['ai-generated'] } satisfies Meta<typeof KeyboardShortcutsSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

async function addKey(c: Scope, label: string) {
  const btn = await c.findByRole('button', { name: `Add a key to ${label}` })
  await waitFor(() => expect(btn).toBeEnabled())
  return btn
}
const recorder = (c: Scope, label: string) => c.findByRole('button', { name: new RegExp(`^Press a key, Esc cancels.*${label}`) })
const row = (c: Scope, label: string) => c.getByText(label, { selector: '.shortcut-label' }).closest('li') as HTMLElement
const rowHas = (c: Scope, label: string, text: string) => waitFor(() => expect(row(c, label)).toHaveTextContent(text))
const customNext = getJson('/settings/shortcuts', { bindings: { 'reader.next': ['j'] } })

async function openList(c: Scope, u: ClickUser) {
  await c.findByRole('button', { name: 'Edit shortcuts' })
  await isEnabled(c, 'button', 'Edit shortcuts')
  await clickBtn(c, u, 'Edit shortcuts')
  return dialogOf('Keyboard shortcuts')
}
const listStory = (run: (list: Scope, ctx: PlayCtx) => Promise<void>, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: h } } : {}),
  play: async (ctx) => run(await openList(ctx.canvas, ctx.userEvent), ctx),
})
async function recordKey(list: Scope, u: PlayCtx['userEvent'], label: string, key: string) {
  await u.click(await addKey(list, label))
  const rec = await recorder(list, label)
  await u.keyboard(key)
  return rec
}

export const Defaults: Story = {
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, 'Every key is the default')
    await noRole(canvas, 'button', 'Reset all')
    const list = await openList(canvas, userEvent)
    await list.findByText('Next page', { selector: '.shortcut-label' })
    await rowHas(list, 'Next page', 'Forward arrow')
    await expect(row(list, 'Open search')).toHaveTextContent('Ctrl + K')
    const columns = document.querySelector('.shortcut-columns')!
    await expect(columns.children).toHaveLength(2)
    await expect(getComputedStyle(columns).gridTemplateColumns.split(' ')).toHaveLength(2)
    await seeText(list, "Forward and back arrows follow the series' reading direction.")
    await noRole(list, 'button', 'Reset all')
  },
}
export const RecordsAKey = listStory(async (list, { userEvent }) => {
  await userEvent.click(await addKey(list, 'Next page'))
  await expect(await recorder(list, 'Next page')).toHaveFocus()
  await userEvent.keyboard('j')
  await rowHas(list, 'Next page', 'J')
  await waitFor(() => expect(list.getByRole('status')).toHaveTextContent('J added to Next page'))
  await waitFor(() => expect(list.getByRole('button', { name: 'Add a key to Next page' })).toHaveFocus())
  await seeRole(list, 'button', 'Reset all')
})
export const KeepsShiftOnLetters = listStory(async (list, { userEvent }) => {
  await recordKey(list, userEvent, 'Full screen', '{Shift>}b{/Shift}')
  await rowHas(list, 'Full screen', 'Shift + B')
  await expect(row(list, 'Bookmark this page')).toHaveTextContent('B')
  await expect(row(list, 'Bookmark this page')).not.toHaveTextContent('No key')
})
export const MovesAKeyInUse = listStory(async (list, { userEvent }) => {
  await recordKey(list, userEvent, 'Page thumbnails', 'b')
  await rowHas(list, 'Page thumbnails', 'B')
  await rowHas(list, 'Bookmark this page', 'No key')
})
export const ResettingARowTakesItsKeyBack = listStory(async (list, { userEvent }) => {
  await recordKey(list, userEvent, 'Page thumbnails', 'b')
  await rowHas(list, 'Bookmark this page', 'No key')
  await clickBtn(list, userEvent, 'Reset Bookmark this page to its default keys')
  await rowHas(list, 'Bookmark this page', 'B')
  await waitFor(() => expect(row(list, 'Page thumbnails')).not.toHaveTextContent('B'))
})
export const ArrowsOnPageTurnsFollowTheDirection = listStory(async (list, { userEvent }) => {
  await addKey(list, 'Next page')
  await clickBtn(list, userEvent, 'Remove Forward arrow from Next page')
  await rowHas(list, 'Next page', 'No key')
  await recordKey(list, userEvent, 'Next page', '{ArrowRight}')
  await rowHas(list, 'Next page', 'Forward arrow')
})
export const RefusesASideArrowElsewhere = listStory(async (list, { userEvent }) => {
  await recordKey(list, userEvent, 'Zoom in', '{ArrowRight}')
  await waitFor(() => expect(list.getByRole('status')).toHaveTextContent('The left and right arrows turn pages.'))
  await expect(row(list, 'Zoom in')).not.toHaveTextContent('→')
  await expect(row(list, 'Next page')).toHaveTextContent('Forward arrow')
})
export const RemovingKeepsFocusInTheRow = listStory(async (list, { userEvent }) => {
  await addKey(list, 'Full screen')
  await clickBtn(list, userEvent, 'Remove F from Full screen')
  await rowHas(list, 'Full screen', 'No key')
  await waitFor(() => expect(list.getByRole('button', { name: 'Add a key to Full screen' })).toHaveFocus())
})
export const ResetAllOffersUndo = listStory(async (list, { userEvent }) => {
  await rowHas(list, 'Next page', 'J')
  await clickBtn(list, userEvent, 'Reset all')
  await rowHas(list, 'Next page', 'Forward arrow')
  await waitFor(() => expect(list.getByRole('button', { name: 'Undo reset' })).toHaveFocus())
  await clickBtn(bodyOf(), userEvent, 'Undo')
  await rowHas(list, 'Next page', 'J')
}, customNext)
export const UndoResetInTheModal = listStory(async (list, { userEvent }) => {
  await rowHas(list, 'Next page', 'J')
  await clickBtn(list, userEvent, 'Reset all')
  await rowHas(list, 'Next page', 'Forward arrow')
  await clickBtn(list, userEvent, 'Undo reset')
  await rowHas(list, 'Next page', 'J')
  await waitFor(() => expect(list.queryByRole('button', { name: 'Undo reset' })).toBeNull())
}, customNext)
export const EscapeCancels = listStory(async (list, { userEvent }) => {
  await recordKey(list, userEvent, 'Full screen', '{Escape}')
  await waitFor(() => expect(list.queryByRole('button', { name: /^Press a key, Esc cancels/ })).toBeNull())
  await seeRole(bodyOf(), 'dialog', 'Keyboard shortcuts')
  await expect(row(list, 'Full screen')).toHaveTextContent('F')
})
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/settings/shortcuts', 500, 'Down')] },
  play: async ({ canvas }) => {
    await seeText(canvas, "Couldn't load your shortcuts.")
    await noRole(canvas, 'button', 'Edit shortcuts')
  },
}
