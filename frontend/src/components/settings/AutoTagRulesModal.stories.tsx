import type { Meta, StoryObj } from '@storybook/react-vite'
import { fn } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import {
  calledWith, clickBtn, clickRole, dialogOf, isDisabled, isEnabled, noText, openDialog, seeRole, seeText,
  type Scope,
} from '../../../.storybook/storyHelpers'
import { AutoTagRulesModal } from './AutoTagRulesModal'

const meta = {
  component: AutoTagRulesModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { layout: 'fullscreen', msw: settingsMsw() },
} satisfies Meta<typeof AutoTagRulesModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const story = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => run(await dialogOf('Auto-tag rules', ctx.canvasElement), ctx),
})

export const Default = story(async (d) => {
  await seeText(d, 'Weekend read', 'Type: Manhwa · How it was added: Import list')
})
export const Empty = story(async (d) => { await seeText(d, 'No rules yet') }, getJson('/tags/rules', []))
export const Loading = story(async (d) => {
  await seeRole(d, 'button', 'Add rule')
  await noText(d, 'No rules yet')
}, getHang('/tags/rules'))
export const LoadFailed = story(async (d) => {
  await seeText(d, "Couldn't load your rules")
  await seeRole(d, 'button', 'Retry')
  await noText(d, 'No rules yet')
}, getFail('/tags/rules'))

const onSave = fn()
export const AddRule = story(async (d, { canvasElement, userEvent }) => {
  const editor = await openDialog(d, userEvent, 'Add rule', 'New rule', canvasElement)
  await isDisabled(editor, 'button', 'Save rule')
  await clickBtn(editor, userEvent, /Tag to add/)
  await clickRole(editor, userEvent, 'radio', 'Favourites')
  await clickBtn(editor, userEvent, /^Type/)
  await clickRole(editor, userEvent, 'radio', 'Manhua')
  await isEnabled(editor, 'button', 'Save rule')
  await clickBtn(editor, userEvent, 'Save rule')
  await calledWith(onSave, { tagId: 1, enabled: true, groups: [[{ field: 'type', value: 'manhua' }]] })
}, spyJson<Record<string, unknown>>('post', '/tags/rules', (b) => onSave(b), (b) => ({ id: 9, ...b })))
