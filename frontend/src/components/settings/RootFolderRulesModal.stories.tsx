import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import {
  calledWith, clickBtn, clickRole, dialogOf, isDisabled, isEnabled, noText, openDialog, seeRole, seeText,
  type Scope,
} from '../../../.storybook/storyHelpers'
import { RootFolderRulesModal } from './RootFolderRulesModal'

const meta = {
  component: RootFolderRulesModal,
  tags: ['ai-generated'],
  args: { opened: true, onClose: fn() },
  parameters: { layout: 'fullscreen', msw: settingsMsw() },
} satisfies Meta<typeof RootFolderRulesModal>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const story = (run: (d: Scope, ctx: PlayCtx) => Promise<void>, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => run(await dialogOf('Root folder rules', ctx.canvasElement), ctx),
})

export const Default = story(async (d) => {
  await expect(await d.findByRole('button', { name: 'Copy /library/webtoons' })).toBeInTheDocument()
  await seeText(d, 'Type: Manhwa or Type: Manhua')
  await waitFor(() => expect(d.getAllByRole('button', { name: /^Move rule \d+ up$/ })[0]).toHaveAttribute('aria-disabled', 'true'))
})
export const Empty = story(async (d) => { await seeText(d, 'No rules yet') }, getJson('/rootfolder/rules', []))
export const Loading = story(async (d) => {
  await seeRole(d, 'button', 'Add rule')
  await noText(d, 'No rules yet')
}, getHang('/rootfolder/rules'))
export const LoadFailed = story(async (d) => {
  await seeText(d, "Couldn't load your rules")
  await seeRole(d, 'button', 'Retry')
  await noText(d, 'No rules yet')
}, getFail('/rootfolder/rules'))

const onSave = fn()
export const AddRuleWithAlternatives = story(async (d, { canvasElement, userEvent }) => {
  await d.findByRole('button', { name: 'Add rule' })
  await isEnabled(d, 'button', 'Add rule')
  const editor = await openDialog(d, userEvent, 'Add rule', 'New rule', canvasElement)
  await isDisabled(editor, 'button', 'Save rule')
  await clickBtn(editor, userEvent, /^Put it in/)
  await clickRole(editor, userEvent, 'radio', '/library/webtoons')
  await clickBtn(editor, userEvent, /^Type/)
  await clickRole(editor, userEvent, 'radio', 'Manhwa')
  await clickBtn(editor, userEvent, 'Or match other conditions')
  await waitFor(() => expect(editor.getAllByRole('button', { name: /^Type/ })).toHaveLength(2))
  await userEvent.click(editor.getAllByRole('button', { name: /^Type/ })[1])
  await clickRole(editor, userEvent, 'radio', 'Manhua')
  await isEnabled(editor, 'button', 'Save rule')
  await clickBtn(editor, userEvent, 'Save rule')
  await calledWith(onSave, {
    rootFolderId: 2, enabled: true, groups: [[{ field: 'type', value: 'manhwa' }], [{ field: 'type', value: 'manhua' }]],
  })
}, spyJson<Record<string, unknown>>('post', '/rootfolder/rules', (b) => onSave(b), (b) => ({ id: 9, position: 2, ...b })))
export const CheckASeries = story(async (d, { canvasElement, userEvent }) => {
  const check = await openDialog(d, userEvent, 'Check a series', 'Check a series', canvasElement)
  await userEvent.click((await check.findAllByRole('radio'))[0])
  await seeText(check, /would put/)
})
