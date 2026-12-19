import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { Menu, UnstyledButton } from '@mantine/core'
import { expect, fn, within } from 'storybook/test'
import { failApi, getJson } from '../../.storybook/mocks/api'
import { discoverPage } from '../../.storybook/mocks/discover'
import { bodyOf, calledWith, clickBtn, clickRole, clickText, dialogOf, isChecked, seeRole, seeText, type Scope } from '../../.storybook/storyHelpers'
import { HiddenContentMenuItem, HiddenContentModal, PresetMenu } from './DiscoverPresets'

const meta = {
  component: PresetMenu, tags: ['ai-generated'],
  args: { current: () => ({ types: ['manhwa'], minRating: 70 }), onLoad: fn() },
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof PresetMenu>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

function HiddenMenu() {
  const [open, setOpen] = useState(false)
  return (
    <>
      <Menu defaultOpened><Menu.Target><UnstyledButton>More filter actions</UnstyledButton></Menu.Target><Menu.Dropdown><HiddenContentMenuItem onOpen={() => setOpen(true)} /></Menu.Dropdown></Menu>
      {open && <HiddenContentModal opened onExited={() => {}} onClose={() => setOpen(false)} />}
    </>
  )
}
const savedStory = (run: (b: Scope, ctx: PlayCtx) => Promise<void>, msw?: ReturnType<typeof discoverPage>): Story => ({
  ...(msw ? { parameters: { msw } } : {}),
  play: async (ctx) => { await clickBtn(ctx.canvas, ctx.userEvent, 'Saved filters'); await run(bodyOf(ctx.canvasElement), ctx) },
})
const saveDialog = (run: (d: Scope, b: Scope, ctx: PlayCtx) => Promise<void>, msw?: ReturnType<typeof discoverPage>) =>
  savedStory(async (b, ctx) => { await clickText(b, ctx.userEvent, 'Save these filters…'); await run(await dialogOf('Save filters', ctx.canvasElement), b, ctx) }, msw)
const hiddenStory = (play: StoryObj['play'], msw?: ReturnType<typeof discoverPage>): StoryObj => ({ render: () => <HiddenMenu />, ...(msw ? { parameters: { msw } } : {}), play })
const hiddenDialog = (run: (d: Scope, b: Scope, ctx: Parameters<NonNullable<StoryObj['play']>>[0]) => Promise<void>) =>
  hiddenStory(async (ctx) => {
    const b = bodyOf(ctx.canvasElement)
    await clickRole(b, ctx.userEvent, 'menuitem', /Hidden everywhere/)
    await run(await dialogOf('Hidden everywhere', ctx.canvasElement), b, ctx)
  })

export const Closed: Story = {}
export const LoadPreset = savedStory(async (b, { args, userEvent }) => {
  await clickText(b, userEvent, 'Short and finished')
  await calledWith(args.onLoad, expect.objectContaining({ statuses: ['completed'], maxChapters: 60 }))
})
export const NothingSaved = savedStory(async (b) => { await expect(await b.findByText('Nothing saved yet.')).toBeInTheDocument() }, discoverPage(getJson('/discover/filters', [])))
export const SaveCurrentFilters = saveDialog(async (d, b, { userEvent }) => {
  await clickBtn(d, userEvent, 'Save')
  await seeText(d, 'Give it a name')
  await userEvent.type(await d.findByLabelText('Name'), 'Long running manhwa')
  await clickBtn(d, userEvent, 'Save')
  await seeText(b, 'Filter saved')
})
export const SaveFails = saveDialog(async (d, _b, { userEvent }) => {
  await userEvent.type(await d.findByLabelText('Name'), 'Duplicate')
  await clickBtn(d, userEvent, 'Save')
  await seeText(d, 'A filter with that name exists')
}, discoverPage(failApi('post', '/discover/filters', 409, 'A filter with that name exists')))
export const DeleteWithUndo = savedStory(async (b, { userEvent }) => {
  await userEvent.click((await b.findAllByRole('button', { name: /^Delete saved filter/ }))[0])
  await seeText(b, 'Deleted saved filter Short and finished.')
  await seeRole(b, 'button', 'Undo')
})
export const HiddenMenuItem = hiddenStory(async ({ canvasElement }) => { await seeRole(bodyOf(canvasElement), 'menuitem', 'Hidden everywhere (2)') })
export const HiddenMenuItemEmptyList = hiddenStory(async ({ canvasElement }) => { await seeRole(bodyOf(canvasElement), 'menuitem', 'Hidden everywhere') }, discoverPage(getJson('/recommendations/discover/hidden', { terms: [] })))
export const HiddenListModal = hiddenDialog(async (d, b, { userEvent }) => { await seeText(d, 'Gore'); await clickBtn(d, userEvent, 'Save'); await seeText(b, 'Hidden list saved') })
export const HiddenListEscapeOnTagPage = hiddenDialog(async (d, b, { userEvent }) => {
  await clickBtn(d, userEvent, 'More options for Gore')
  await clickRole(d, userEvent, 'radio', /^Core/)
  await userEvent.keyboard('{Escape}')
  await isChecked(within(await d.findByRole('radiogroup', { name: 'How strongly Gore must apply' })), 'radio', 'Core')
  await expect(b.getByRole('dialog', { name: 'Hidden everywhere' })).toBeInTheDocument()
})
