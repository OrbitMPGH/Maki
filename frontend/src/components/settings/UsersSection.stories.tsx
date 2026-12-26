import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { expectSaveAndUndo, storedRecord } from '../../../.storybook/mocks/settings/record'
import { users } from '../../../.storybook/mocks/settings/data'
import { UsersSection } from './UsersSection'

const meta = {
  component: UsersSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 980 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof UsersSection>

export default meta
type Story = StoryObj<typeof meta>

const loginNames = storedRecord('/settings/loginnames', { visible: true })
const onUserMode = fn()

async function dialogOf(canvasElement: HTMLElement) {
  const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
  await waitFor(() => expect(dialog).toBeVisible())
  return within(dialog)
}

export const UserList: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Noa')).toBeVisible()
    await expect(await canvas.findByText('You')).toBeVisible()
    await expect(await canvas.findByText('Disabled')).toBeVisible()
    await expect(await canvas.findByText('guest')).toBeVisible()
    // Your own row has no Delete: the server refuses it anyway.
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /^Delete / })).toHaveLength(users.length - 1))
  },
}


/** On a phone each account is a stacked row: badges whole and both actions inside the panel. */
export const UserListOnPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement }) => {
    const disabled = await canvas.findByText('Disabled')
    await expect(disabled).toBeVisible()
    // The table fits its scroll box, so nothing sits off to the side waiting for a sideways scroll.
    const table = canvasElement.querySelector<HTMLElement>('.users-table')!
    await expect(table.scrollWidth).toBeLessThanOrEqual(table.parentElement!.clientWidth)
    const edge = window.innerWidth
    await expect(disabled.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    const actions = await canvas.findAllByRole('button', { name: /^(Edit|Delete) / })
    for (const button of actions) await expect(button.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    // The header row is hidden here, so each stacked value names its column through data-label.
    await expect(table.querySelectorAll('tbody td[data-label="Last sign-in"]').length).toBe(users.length)
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/users'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Add user' })).toBeVisible()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/users'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Add user' })).toBeVisible()
    await expect(await canvas.findByText("Couldn't load the accounts")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.queryByText('Noa')).toBeNull()
  },
}

export const SingleUserModeLocked: Story = {
  play: async ({ canvas }) => {
    const mode = await canvas.findByRole('switch', { name: /^Single-user mode/ })
    await waitFor(() => expect(mode).toBeDisabled())
    await expect(await canvas.findByText(/Multi-user mode is on because more than one account is enabled/)).toBeVisible()
  },
}

export const SingleUserModeSwitchedOn: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/settings/usermode'), () => HttpResponse.json({ singleUser: false, available: true })),
      http.put(api('/settings/usermode'), async ({ request }) => {
        const body = (await request.json()) as { singleUser: boolean }
        onUserMode(body)
        return HttpResponse.json({ ...body, available: true })
      }),
    ),
  },
  beforeEach: () => onUserMode.mockClear(),
  play: async ({ canvas, userEvent }) => {
    const mode = await canvas.findByRole('switch', { name: /^Single-user mode/ })
    await waitFor(() => expect(mode).toBeEnabled())
    await expect(mode).not.toBeChecked()
    await userEvent.click(mode)
    await waitFor(() => expect(mode).toBeChecked())
    await waitFor(() => expect(onUserMode).toHaveBeenLastCalledWith({ singleUser: true }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(onUserMode).toHaveBeenLastCalledWith({ singleUser: false }))
    await waitFor(() => expect(mode).not.toBeChecked())
  },
}

export const LoginNamesSaveAtOnce: Story = {
  parameters: { msw: settingsMsw(...loginNames.handlers) },
  beforeEach: () => loginNames.reset(),
  play: async ({ canvas, userEvent }) => {
    const names = await canvas.findByRole('switch', { name: 'Show login names to everyone' })
    await waitFor(() => expect(names).toBeChecked())
    await userEvent.click(names)
    await expectSaveAndUndo(loginNames, { visible: false }, canvas, userEvent)
  },
}

const onCreateUser = fn()

export const AddUser: Story = {
  parameters: {
    msw: settingsMsw(
      http.post(api('/users'), async ({ request }) => {
        const body = (await request.json()) as object
        onCreateUser(body)
        return HttpResponse.json({ ...users[1], id: 9, ...body })
      }),
    ),
  },
  beforeEach: () => onCreateUser.mockClear(),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add user' }))
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(dialog.getByRole('textbox', { name: /^Username/ })).toHaveValue(''))
    await userEvent.type(await dialog.findByRole('textbox', { name: /^Username/ }), 'sora')
    await userEvent.type(await dialog.findByLabelText(/^Password/), 'a-long-enough-password')
    await userEvent.click(await dialog.findByRole('button', { name: 'Create' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull())
    await waitFor(() =>
      expect(onCreateUser).toHaveBeenCalledWith(expect.objectContaining({ username: 'sora', password: 'a-long-enough-password' })),
    )
  },
}

export const AddUserRejected: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/users'), () => failWith(409, 'That username is taken.'))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Add user' }))
    const dialog = await dialogOf(canvasElement)
    await userEvent.type(await dialog.findByRole('textbox', { name: /^Username/ }), 'rin')
    await userEvent.type(await dialog.findByLabelText(/^Password/), 'a-long-enough-password')
    await userEvent.click(await dialog.findByRole('button', { name: 'Create' }))
    await waitFor(() => expect(dialog.getByRole('button', { name: 'Create' })).toBeEnabled())
    await expect(await within(canvasElement.ownerDocument.body).findByRole('dialog')).toBeVisible()
  },
}

export const EditYourself: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Noa')
    const [edit] = await canvas.findAllByRole('button', { name: /^Edit / })
    await userEvent.click(edit)
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(dialog.getByRole('switch', { name: /^Administrator/ })).toBeDisabled())
    await waitFor(() => expect(dialog.getByRole('switch', { name: /^Disabled/ })).toBeDisabled())
  },
}

export const EditARestrictedReader: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Noa')
    const edit = await within((await canvas.findByText('Rin')).closest('tr')!).findByRole('button', { name: /^Edit / })
    await userEvent.click(edit)
    const dialog = await dialogOf(canvasElement)
    await waitFor(() => expect(dialog.getByRole('textbox', { name: /^Username/ })).toHaveValue('reader'))
    await waitFor(() => expect(dialog.getByRole('switch', { name: /^Access all root folders/ })).not.toBeChecked())
    await expect(await dialog.findByText('/library/manga')).toBeVisible()
  },
}

export const EditUserWithTwoFactorAndSso: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/users'), () =>
        HttpResponse.json(users.map((u) => (u.id === 3 ? { ...u, twoFactorEnabled: true, oidcLinked: true } : u))),
      ),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Noa')
    await userEvent.click(await within((await canvas.findByText('Noa')).closest('tr')!).findByRole('button', { name: /^Edit / }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByRole('button', { name: 'Reset two-factor' })).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'Remove single sign-on' }))
    const confirm = await within(canvasElement.ownerDocument.body).findByText(/Remove single sign-on for/)
    await waitFor(() => expect(confirm).toBeVisible())
  },
}

export const DeleteConfirm: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText('Noa')
    await userEvent.click(await within((await canvas.findByText('Noa')).closest('tr')!).findByRole('button', { name: /^Delete / }))
    const dialog = await dialogOf(canvasElement)
    await expect(await dialog.findByText('Delete Noa?')).toBeVisible()
    await expect(await dialog.findByText('Their account, reading progress, bookmarks and ratings')).toBeVisible()
    await userEvent.click(await dialog.findByRole('button', { name: 'Delete user' }))
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog')).toBeNull())
  },
}
