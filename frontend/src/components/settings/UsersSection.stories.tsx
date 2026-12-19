import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { failApi, getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { users } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, calledWith, clickBtn, dialogOf, isChecked, isDisabled, isEnabled, noText, openDialog,
  phoneViewport, rolePlay, seeRole, seeText, withMaxWidth, type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { UsersSection } from './UsersSection'

const meta = {
  component: UsersSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(980)],
} satisfies Meta<typeof UsersSection>

export default meta
type Story = StoryObj<typeof meta>

const story = (play: Story['play'], ...h: HttpHandler[]): Story => ({ ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}), play })
async function clickRowBtn(c: Scope, u: ClickUser, name: string, btn: RegExp) {
  await c.findByText('Noa')
  await clickBtn(within((await c.findByText(name)).closest('tr')!), u, btn)
}

export const UserList = story(async ({ canvas }) => {
  await seeText(canvas, 'Noa', 'You', 'Disabled', 'guest')
  await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Delete / })).toHaveLength(users.length - 1))
})
export const UserListOnPhone: Story = {
  ...phoneViewport,
  play: async ({ canvas, canvasElement }) => {
    const disabled = await seeText(canvas, 'Disabled')
    const table = canvasElement.querySelector<HTMLElement>('.users-table')!
    await expect(table.scrollWidth).toBeLessThanOrEqual(table.parentElement!.clientWidth)
    const edge = window.innerWidth
    await expect(disabled.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    for (const btn of await canvas.findAllByRole('button', { name: /^(Edit|Delete) / }))
      await expect(btn.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    await expect(table.querySelectorAll('tbody td[data-label="Last sign-in"]').length).toBe(users.length)
  },
}
export const Loading = story(rolePlay('button', 'Add user'), getHang('/users'))
export const LoadFailed = story(async ({ canvas }) => {
  await seeRole(canvas, 'button', 'Add user')
  await seeText(canvas, "Couldn't load the accounts")
  await seeRole(canvas, 'button', 'Retry')
  await noText(canvas, 'Noa')
}, getFail('/users'))
export const SingleUserModeLocked = story(async ({ canvas }) => {
  await canvas.findByRole('switch', { name: /^Single-user mode/ })
  await isDisabled(canvas, 'switch', /^Single-user mode/)
  await seeText(canvas, /Multi-user mode is on because more than one account is enabled/)
})
export const SingleUserModeSwitchedOn = story(async ({ canvas, userEvent }) => {
  const mode = await canvas.findByRole('switch', { name: /^Single-user mode/ })
  await waitFor(() => expect(mode).toBeEnabled())
  await expect(mode).not.toBeChecked()
  await userEvent.click(mode)
  await waitFor(() => expect(mode).toBeChecked())
}, getJson('/settings/usermode', { singleUser: false, available: true }))

const onCreateUser = fn()
export const AddUser: Story = {
  ...story(async ({ canvas, canvasElement, userEvent }) => {
    const d = await openDialog(canvas, userEvent, 'Add user', undefined, canvasElement)
    await waitFor(() => expect(d.getByRole('textbox', { name: /^Username/ })).toHaveValue(''))
    await userEvent.type(await d.findByRole('textbox', { name: /^Username/ }), 'sora')
    await userEvent.type(await d.findByLabelText(/^Password/), 'a-long-enough-password')
    await clickBtn(d, userEvent, 'Create')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
    await calledWith(onCreateUser, expect.objectContaining({ username: 'sora', password: 'a-long-enough-password' }))
  }, spyJson<Record<string, unknown>>('post', '/users', (b) => onCreateUser(b), (b) => ({ ...users[1], id: 9, ...b }))),
  beforeEach: () => onCreateUser.mockClear(),
}
export const AddUserRejected = story(async ({ canvas, canvasElement, userEvent }) => {
  const d = await openDialog(canvas, userEvent, 'Add user', undefined, canvasElement)
  await userEvent.type(await d.findByRole('textbox', { name: /^Username/ }), 'rin')
  await userEvent.type(await d.findByLabelText(/^Password/), 'a-long-enough-password')
  await clickBtn(d, userEvent, 'Create')
  await isEnabled(d, 'button', 'Create')
  await seeRole(bodyOf(canvasElement), 'dialog')
}, failApi('post', '/users', 409, 'That username is taken.'))
export const EditYourself = story(async ({ canvas, canvasElement, userEvent }) => {
  await canvas.findByText('Noa')
  await userEvent.click((await canvas.findAllByRole('button', { name: /^Edit / }))[0])
  const d = await dialogOf(undefined, canvasElement)
  await isDisabled(d, 'switch', /^Administrator/)
  await isDisabled(d, 'switch', /^Disabled/)
})
export const EditARestrictedReader = story(async ({ canvas, canvasElement, userEvent }) => {
  await clickRowBtn(canvas, userEvent, 'Rin', /^Edit /)
  const d = await dialogOf(undefined, canvasElement)
  await waitFor(() => expect(d.getByRole('textbox', { name: /^Username/ })).toHaveValue('reader'))
  await isChecked(d, 'switch', /^Access all root folders/, false)
  await seeText(d, '/library/manga')
})
export const EditUserWithTwoFactorAndSso = story(async ({ canvas, canvasElement, userEvent }) => {
  await clickRowBtn(canvas, userEvent, 'Noa', /^Edit /)
  const d = await dialogOf(undefined, canvasElement)
  await seeRole(d, 'button', 'Reset two-factor')
  await clickBtn(d, userEvent, 'Remove single sign-on')
  await waitFor(() => expect(bodyOf(canvasElement).getByText(/Remove single sign-on for/)).toBeVisible())
}, getJson('/users', users.map((u) => (u.id === 3 ? { ...u, twoFactorEnabled: true, oidcLinked: true } : u))))
export const DeleteConfirm = story(async ({ canvas, canvasElement, userEvent }) => {
  await clickRowBtn(canvas, userEvent, 'Noa', /^Delete /)
  const d = await dialogOf(undefined, canvasElement)
  await seeText(d, 'Delete Noa?', "They will no longer be able to sign in. This can't be undone.")
  await clickBtn(d, userEvent, 'Delete user')
  await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
})
