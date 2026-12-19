import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { getFail, getHang, getJson, postJson } from '../../.storybook/mocks/api'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { bodyOf, clickBtn, dialogOf, isChecked, isDisabled, isEnabled, noText, seeRole, seeText, textPlay, withMaxWidth, type Scope } from '../../.storybook/storyHelpers'
import { NotificationsSection } from './NotificationsSection'

const meta = {
  component: NotificationsSection, tags: ['ai-generated'], parameters: { layout: 'padded', msw: settingsMsw() }, decorators: [withMaxWidth(980)],
} satisfies Meta<typeof NotificationsSection>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const modal = (
  waitText: string, btn: string, run: (d: Scope, u: PlayCtx['userEvent'], el: HTMLElement) => Promise<unknown>,
  idx?: number, override?: Parameters<typeof settingsMsw>[0],
): Story => ({
  ...(override ? { parameters: { msw: settingsMsw(override) } } : {}),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByText(waitText)
    await userEvent.click(idx === undefined ? await canvas.findByRole('button', { name: btn }) : (await canvas.findAllByRole('button', { name: btn }))[idx])
    const d = await dialogOf(undefined, canvasElement)
    await waitFor(() => expect(bodyOf(canvasElement).getByRole('dialog')).toBeVisible())
    await run(d, userEvent, canvasElement)
  },
})
const fillWebhook = async (d: Scope, u: PlayCtx['userEvent']) => {
  await u.type(await d.findByRole('textbox', { name: 'Name' }), 'Weekend digest')
  await u.type(await d.findByRole('textbox', { name: 'Webhook URL' }), 'https://discord.com/api/webhooks/1/abc')
}

export const Connections: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'Reading room Discord', 'Phone alerts', 'Home Assistant')
    for (const status of ['Connected', 'Not tested', 'Off']) await expect((await canvas.findAllByText(status))[0]).toBeVisible()
  },
}
export const FailingConnectionShowsItsError: Story = {
  play: async ({ canvas }) => {
    await seeText(within((await canvas.findByText('Phone alerts')).closest('.settings-row') as HTMLElement), 'Failing', /4 misses in a row/, 'Favourites')
  },
}
export const Empty: Story = { parameters: { msw: settingsMsw(getJson('/notifications', [])) }, play: textPlay('No connections yet') }
export const Loading: Story = {
  parameters: { msw: settingsMsw(getHang('/notifications')) },
  play: async ({ canvas }) => { await seeRole(canvas, 'button', 'Add connection'); await noText(canvas, 'No connections yet') },
}
export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(getFail('/notifications')) },
  play: async ({ canvas }) => {
    await seeText(canvas, "Couldn't load notification connections"); await seeRole(canvas, 'button', 'Retry'); await noText(canvas, 'No connections yet')
  },
}
export const EditConnection = modal('Reading room Discord', 'Edit connection', async (d) => {
  await waitFor(() => expect(d.getByRole('textbox', { name: 'Name' })).toHaveValue('Reading room Discord'))
  await isChecked(d, 'switch', /^Chapter downloaded/)
  await isChecked(d, 'switch', /^Series added/, false)
}, 0)
export const AddConnectionNeedsRequiredFields = modal('Reading room Discord', 'Add connection', async (d, u) => {
  await isDisabled(d, 'button', 'Save'); await isDisabled(d, 'button', 'Test')
  await fillWebhook(d, u)
  await isEnabled(d, 'button', 'Save')
})
export const AddConnectionTestAndSave = modal('Reading room Discord', 'Add connection', async (d, u, el) => {
  await fillWebhook(d, u)
  await clickBtn(d, u, 'Test'); await isEnabled(d, 'button', 'Test')
  await clickBtn(d, u, 'Save')
  await waitFor(() => expect(bodyOf(el).queryByRole('dialog')).toBeNull())
})
export const TestFails = modal('Reading room Discord', 'Edit connection', async (d, u) => {
  await clickBtn(d, u, 'Test'); await isEnabled(d, 'button', 'Test')
}, 0, postJson('/notifications/test', { success: false }))
export const DeleteConnectionConfirm = modal('Home Assistant', 'Delete connection', (d) =>
  seeText(d, 'Delete Home Assistant?', "Nothing is sent to it any more. This can't be undone."), 2)
