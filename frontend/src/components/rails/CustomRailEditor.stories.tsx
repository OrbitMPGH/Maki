import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { failApi, getJson } from '../../../.storybook/mocks/api'
import { customRails, homePage } from '../../../.storybook/mocks/home'
import { metadataSettings } from '../../../.storybook/mocks/shared'
import {
  bodyOf, calledTimes, calledWith, clickBtn, clickRole, dialogOf, isDisabled, isEnabled, noRole, noText,
  phoneViewport, seeRole, seeText, type Scope,
} from '../../../.storybook/storyHelpers'
import { CustomRailEditor, CustomRailForm } from './CustomRailEditor'

const meta = {
  component: CustomRailEditor, tags: ['ai-generated'],
  args: { onClose: fn(), onSaved: fn(), draft: { placement: 'home', spec: { source: 'library' } } },
  parameters: { msw: homePage() },
} satisfies Meta<typeof CustomRailEditor>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const editArgs = (rail: (typeof customRails)[number]): Partial<ComponentProps<typeof CustomRailEditor>> => ({ rail, draft: undefined })
const modalStory = (
  title: 'New rail' | 'Edit rail',
  play: (m: Scope, ctx: PlayCtx) => Promise<unknown>,
  extra?: Partial<Story>,
): Story => ({ ...extra, play: async (ctx) => { await play(await dialogOf(title, ctx.canvasElement), ctx) } })
const hasName = (m: Scope, value: string) => waitFor(() => expect(m.getByRole('textbox', { name: 'Name' })).toHaveValue(value))

export const NewRail = modalStory('New rail', async (m) => { await seeRole(m, 'textbox', 'Name'); await seeText(m, '128 titles match') })
export const SortByOnPhone = modalStory('New rail', async (m, { canvasElement }) => {
  await m.findByText('Recently added')
  const root = canvasElement.ownerDocument.body.querySelector<HTMLElement>('[role="dialog"]')!
  const control = root.querySelector<HTMLElement>('.mantine-SegmentedControl-root[aria-label="Sort by"]')!
  const body = root.querySelector<HTMLElement>('.mantine-Modal-body')!
  await expect(control.getBoundingClientRect().right).toBeLessThanOrEqual(body.getBoundingClientRect().right)
  for (const label of control.querySelectorAll<HTMLElement>('.mantine-SegmentedControl-label'))
    await expect(label.scrollWidth).toBeLessThanOrEqual(label.clientWidth)
}, { globals: phoneViewport.globals })
export const EditLibraryRail = modalStory('Edit rail', (m) => hasName(m, 'Unread favourites'), { args: editArgs(customRails[0]) })
export const EditRecommendationsRail = modalStory('Edit rail', (m) => seeText(m, 'Seeded from', /Picks for you/), { args: editArgs(customRails[1]) })
export const EditCatalogueRail = modalStory('Edit rail', (m) => waitFor(() => expect(m.getByLabelText('Leave out series in your library')).toBeChecked()), { args: editArgs(customRails[2]) })
export const NewDiscoverRail = modalStory('New rail', (m) => isDisabled(m, 'radio', 'Your library'), { args: { draft: { placement: 'discover', spec: { source: 'recommendations' } } } })
export const CopyOfExistingRail = modalStory('New rail', (m) => hasName(m, 'Cozy picks'), { args: { draft: { name: 'Cozy picks', placement: 'discover', spec: customRails[1].spec } } })
export const WithoutLocalDatabase = modalStory('New rail', async (m) => {
  await isDisabled(m, 'radio', 'Catalogue')
  await isDisabled(m, 'radio', 'Discover')
}, { parameters: { msw: homePage(getJson('/settings/metadata', { ...metadataSettings, dumpPresent: false })) } })
export const NameRequired = modalStory('New rail', async (m, { userEvent, args }) => {
  await clickBtn(m, userEvent, 'Add rail')
  await seeText(m, 'Give it a name')
  await waitFor(() => expect(args.onSaved).not.toHaveBeenCalled())
})
export const CreatesRail = modalStory('New rail', async (m, { canvasElement, userEvent, args }) => {
  await userEvent.type(await m.findByRole('textbox', { name: 'Name' }), 'Weekend reads')
  await clickBtn(m, userEvent, 'Add rail')
  await calledTimes(args.onSaved, 1)
  await waitFor(() => expect(args.onClose).toHaveBeenCalled())
  await seeText(bodyOf(canvasElement), 'Rail added')
})
export const SaveFails = modalStory('New rail', async (m, { userEvent, args }) => {
  await userEvent.type(await m.findByRole('textbox', { name: 'Name' }), 'Weekend reads')
  await clickBtn(m, userEvent, 'Add rail')
  await seeText(m, 'Could not save the rail')
  await waitFor(() => expect(args.onSaved).not.toHaveBeenCalled())
}, { parameters: { msw: homePage(failApi('post', '/rails', 500, 'Could not save the rail')) } })
export const SwitchSourceToCatalogue = modalStory('New rail', async (m, { userEvent }) => {
  await isEnabled(m, 'radio', 'Catalogue')
  await clickRole(m, userEvent, 'radio', 'Catalogue')
  await expect(await m.findByLabelText('Leave out series in your library')).toBeInTheDocument()
})
export const FromSavedLibraryFilter = modalStory('New rail', async (m, { canvasElement, userEvent, args }) => {
  await clickRole(m, userEvent, 'combobox', 'Saved Library filter')
  await clickRole(bodyOf(canvasElement), userEvent, 'option', 'Favourites')
  await seeText(m, /Series your saved Library filter shows/)
  await noRole(m, 'radiogroup', 'Sort by')
  await userEvent.type(await m.findByRole('textbox', { name: 'Name' }), 'Bedtime')
  await clickBtn(m, userEvent, 'Add rail')
  await calledWith(args.onSaved, expect.objectContaining({ spec: expect.objectContaining({ source: 'library', libraryFilterId: 2 }) }))
})
export const SavedLibraryFilterDeleted = modalStory('Edit rail', async (m) => {
  await seeText(m, /saved Library filter this rail used was deleted/)
  await seeRole(m, 'radiogroup', 'Sort by')
}, { args: editArgs({ ...customRails[0], spec: { source: 'library', libraryFilterId: 99 } }) })
export const FormInDrawer: Story = {
  render: (args) => <div style={{ maxWidth: 640 }}><CustomRailForm rail={customRails[2]} onSaved={args.onSaved} onCancel={args.onClose} placementLocked /></div>,
  parameters: { layout: 'padded' },
  play: async ({ canvas }) => { await hasName(canvas, 'Top rated romance'); await noText(canvas, 'Show on'); await seeRole(canvas, 'button', 'Save') },
}
