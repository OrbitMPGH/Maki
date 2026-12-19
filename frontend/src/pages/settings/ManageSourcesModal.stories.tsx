import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import * as d from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, clickRole, isChecked, isDisabled, isEnabled, noRole, phoneViewport, seeRole, seeText,
  type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { ManageSourcesModal } from './ManageSourcesModal'

const meta = {
  component: ManageSourcesModal,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', msw: settingsMsw() },
  args: { opened: true, onClose: fn() },
} satisfies Meta<typeof ManageSourcesModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const msw = (...h: HttpHandler[]) => ({ parameters: { msw: settingsMsw(...h) } })
async function openModal(el: HTMLElement) {
  const dlg = await bodyOf(el).findByRole('dialog')
  await waitFor(() => expect(dlg).toBeVisible())
  return within(dlg)
}
const modal = (fnPlay: (dlg: Scope, ctx: PlayCtx) => Promise<unknown>, extra?: Omit<Story, 'play'>): Story => ({
  ...extra,
  play: async (ctx) => { await fnPlay(await openModal(ctx.canvasElement), ctx) },
})
async function openAddMenu(dlg: Scope, el: HTMLElement, u: ClickUser, item: string) {
  const body = bodyOf(el)
  await clickBtn(dlg, u, 'Add source')
  await clickRole(body, u, 'menuitem', item)
  return body
}
async function testThenEnableSave(body: Scope, u: ClickUser) {
  await isDisabled(body, 'button', 'Save')
  await clickBtn(body, u, 'Test')
  await seeText(body, 'Every check passed')
  await isEnabled(body, 'button', 'Save')
}
const withCustomSources = () => msw(
  getJson('/search/sources', [...d.sources, ...d.customSourceInfos]),
  getJson('/settings/sources/priority', { ...d.sourcePriority, order: [...d.sourcePriority.order, 'custom-quietpen', 'custom-later'] }),
  getJson('/custom-sources', d.customSourcesList),
)

export const Catalogue = modal(async (dlg) => {
  await isChecked(dlg, 'switch', 'Enable MangaDex')
  await isChecked(dlg, 'switch', 'Enable Weeb Central', false)
  await seeText(dlg, 'No changes yet')
  await isDisabled(dlg, 'button', 'Save changes')
})
export const SuwayomiProvider = modal(async (dlg) => {
  await seeText(dlg, 'Multi Archive', 'Several languages, pick one')
  await noRole(dlg, 'switch', 'Enable MangaDex')
}, { args: { initialProvider: 'suwayomi' } })
export const SearchNarrowsTheList = modal(async (dlg, { userEvent }) => {
  await dlg.findByRole('switch', { name: 'Enable MangaDex' })
  await userEvent.type(await dlg.findByRole('textbox', { name: 'Search sources' }), 'comick')
  await waitFor(() => expect(dlg.queryByRole('switch', { name: 'Enable MangaDex' })).toBeNull())
  await expect(await dlg.findByRole('switch', { name: 'Enable Comick' })).toBeInTheDocument()
})
export const SearchWithNoMatches = modal(async (dlg, { userEvent }) => {
  await dlg.findByRole('switch', { name: 'Enable MangaDex' })
  await userEvent.type(await dlg.findByRole('textbox', { name: 'Search sources' }), 'zzzz')
  await seeText(dlg, 'No sources match')
})
export const TurnASourceOn = modal(async (dlg, { userEvent }) => {
  await clickRole(dlg, userEvent, 'switch', 'Enable Weeb Central')
  await seeText(dlg, /1 turned on/)
  await isEnabled(dlg, 'button', 'Save changes')
})
export const TurnASourceOff = modal(async (dlg, { userEvent }) => {
  await clickRole(dlg, userEvent, 'switch', 'Enable Comick')
  await seeText(dlg, /1 turned off/)
})
export const SaveChanges = modal(async (dlg, { args, userEvent }) => {
  await clickRole(dlg, userEvent, 'switch', 'Enable Weeb Central')
  await clickBtn(dlg, userEvent, 'Save changes')
  await waitFor(() => expect(args.onClose).toHaveBeenCalled())
})
export const DiscardPromptOnCancel = modal(async (dlg, { canvasElement, userEvent }) => {
  await clickRole(dlg, userEvent, 'switch', 'Enable Weeb Central')
  await clickBtn(dlg, userEvent, 'Cancel')
  await seeText(bodyOf(canvasElement), 'Discard changes?')
})
export const CancelWithoutChangesClosesStraightAway = modal(async (dlg, { args, userEvent }) => {
  await clickBtn(dlg, userEvent, 'Cancel')
  await waitFor(() => expect(args.onClose).toHaveBeenCalled())
})
export const ResetToDefaults = modal(async (dlg, { userEvent }) => {
  await dlg.findByRole('switch', { name: 'Enable MangaDex' })
  await clickBtn(dlg, userEvent, 'Reset to defaults')
  await seeText(dlg, /turned (on|off)|Order changed/)
})
export const FilterByState = modal(async (dlg, { userEvent }) => {
  await dlg.findByRole('switch', { name: 'Enable MangaDex' })
  await clickBtn(dlg, userEvent, /^Disabled\s*\d+$/)
  await waitFor(() => expect(dlg.queryByRole('switch', { name: 'Enable MangaDex' })).toBeNull())
  await expect(await dlg.findByRole('switch', { name: 'Enable Weeb Central' })).toBeInTheDocument()
})
export const PriorityRailMoveDown = modal(async (dlg, { userEvent }) => {
  await clickBtn(dlg, userEvent, 'Move MangaDex down')
  await seeText(dlg, 'Order changed')
})
export const PhoneLayoutSwitchesPane = modal(async (dlg, { userEvent }) => {
  await dlg.findByRole('switch', { name: 'Enable MangaDex' })
  await clickRole(dlg, userEvent, 'tab', 'Priority')
  await expect(await dlg.findByRole('button', { name: 'Move MangaDex down' })).toBeInTheDocument()
}, phoneViewport)
export const NothingEnabled = modal((dlg) => seeText(dlg, 'Nothing enabled'), msw(
  getJson('/settings/sources/priority', { ...d.sourcePriority, disabled: d.sourcePriority.order }),
  getJson('/search/sources', d.sources.map((s) => ({ ...s, enabled: false }))),
))
export const Loading = modal((dlg) => isDisabled(dlg, 'button', 'Save changes'), msw(getHang('/search/sources')))
export const SourcesFailedToLoad = modal((dlg) => isDisabled(dlg, 'button', 'Save changes'), msw(getFail('/search/sources')))
export const CustomSources = modal(async (dlg) => {
  await expect(await dlg.findByRole('switch', { name: 'Enable Quiet Pen' })).toBeInTheDocument()
  await seeText(dlg, 'Link by URL', 'Not working')
  await seeRole(dlg, 'button', 'More for Quiet Pen')
}, withCustomSources())
export const CustomSourceProviderFilter = modal(async (dlg) => {
  await expect(await dlg.findByRole('switch', { name: 'Enable Quiet Pen' })).toBeInTheDocument()
  await noRole(dlg, 'switch', 'Enable MangaDex')
}, { args: { initialProvider: 'custom' }, ...withCustomSources() })
export const ImportACustomSource = modal(async (dlg, { canvasElement, userEvent }) => {
  const body = await openAddMenu(dlg, canvasElement, userEvent, 'Import definition')
  await userEvent.click(await body.findByRole('textbox', { name: 'Definition' }))
  await userEvent.paste(JSON.stringify(d.customSourcesList[0].definition))
  await testThenEnableSave(body, userEvent)
})
export const SetUpASite = modal(async (dlg, { canvasElement, userEvent }) => {
  const body = await openAddMenu(dlg, canvasElement, userEvent, 'Set up a site')
  await userEvent.type(await body.findByRole('textbox', { name: 'Series page' }), 'https://quietpen.example/series/blue/')
  await userEvent.type(body.getByRole('textbox', { name: /Chapter page/ }), 'https://quietpen.example/blue-chapter-2/')
  await clickBtn(body, userEvent, 'Read the site')
  for (const expected of ['Read Blue Hour directly.', 'Ch. 2', '40 pages on the sample chapter.']) {
    await seeText(body, expected)
    await clickBtn(body, userEvent, 'Continue')
  }
  await clickBtn(body, userEvent, 'Find search')
  await isChecked(body, 'radio', /Use the site's search/)
  await clickBtn(body, userEvent, 'Continue')
  await testThenEnableSave(body, userEvent)
})
export const Repositories = modal(async (dlg, { canvasElement, userEvent }) => {
  const body = await openAddMenu(dlg, canvasElement, userEvent, 'Repositories')
  await seeText(body, 'Quiet sources', 'Needs a newer Maki')
  await seeRole(body, 'button', 'Install')
  await seeRole(body, 'button', 'Replace with repository version')
  await clickBtn(body, userEvent, 'Update to version 2')
  await seeText(body, 'Version 1 to 2. These parts of the definition change:')
  await clickBtn(body, userEvent, 'Apply update')
  await waitFor(() => expect(body.queryByRole('button', { name: 'Apply update' })).toBeNull())
})
export const ReaderSeesNoAddButton = modal(async (dlg) => {
  await dlg.findByRole('switch', { name: 'Enable MangaDex' })
  await noRole(dlg, 'button', 'Add source')
}, { parameters: { auth: 'reader' } })
export const Closed: Story = { args: { opened: false } }
export const ScanlationGroupsFromTheMangaDexRow = modal(async (dlg, { canvasElement, userEvent }) => {
  await clickBtn(dlg, userEvent, 'Scanlation groups for MangaDex')
  await seeText(bodyOf(canvasElement), 'Preferred groups', 'Tidewater Scans')
  await noRole(dlg, 'button', 'Scanlation groups for Comick')
})
