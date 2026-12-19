import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http } from 'msw'
import { adminMe, api, failApi, neverResolve, postJson } from '../../.storybook/mocks/api'
import { clickBtn, isDisabled, isEnabled, noText, phoneViewport, seeRole, seeText, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import { SetupAccountPage } from './SetupAccountPage'

const PASSWORD = 'correct horse battery'
type TypeUser = ClickUser & { type: (el: Element, text: string) => Promise<void> }
async function fillPasswords(canvas: Scope, user: TypeUser, submit = true) {
  await user.type(await canvas.findByLabelText(/^password/i, { selector: 'input' }), PASSWORD)
  await user.type(await canvas.findByLabelText(/^confirm password/i), PASSWORD)
  if (submit) await clickBtn(canvas, user, 'Create account')
}
const submitStory = (handler: ReturnType<typeof postJson>, check: (c: Scope) => Promise<void>): Story => ({
  parameters: { msw: [handler] },
  play: async ({ canvas, userEvent }) => { await fillPasswords(canvas, userEvent); await check(canvas) },
})

const meta = {
  component: SetupAccountPage, tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', auth: 'signedOut' },
} satisfies Meta<typeof SetupAccountPage>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'heading', 'Create your account')
    await waitFor(() => expect(canvas.getByLabelText(/^username/i)).toHaveValue('admin'))
    await isDisabled(canvas, 'button', 'Create account')
    await seeText(canvas, 'Before exposing Maki to the internet')
  },
}
export const PasswordTooShort: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText(/^password/i, { selector: 'input' }), 'short')
    await noText(canvas, 'Use at least 10 characters')
    await userEvent.tab()
    await seeText(canvas, 'Use at least 10 characters')
    await isDisabled(canvas, 'button', 'Create account')
  },
}
export const PasswordsDoNotMatch: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await canvas.findByLabelText(/^password/i, { selector: 'input' }), PASSWORD)
    const confirm = await canvas.findByLabelText(/^confirm password/i)
    await userEvent.type(confirm, 'correct horse')
    await noText(canvas, 'Passwords do not match')
    await userEvent.type(confirm, ' batter')
    await userEvent.tab()
    await seeText(canvas, 'Passwords do not match')
    await isDisabled(canvas, 'button', 'Create account')
  },
}
export const ReadyToSubmit: Story = {
  play: async ({ canvas, userEvent }) => {
    const username = await canvas.findByLabelText(/^username/i)
    await userEvent.clear(username)
    await userEvent.type(username, 'maki')
    await fillPasswords(canvas, userEvent, false)
    await isEnabled(canvas, 'button', 'Create account')
  },
}
export const Submitting = submitStory(
  http.post(api('/auth/setup'), neverResolve),
  async (c) => { await waitFor(() => expect(c.getByRole('button', { name: 'Create account' })).toHaveAttribute('data-loading', 'true')) },
)
export const CreatesTheAccount = submitStory(postJson('/auth/setup', adminMe), async (c) => { await expect(c.queryByRole('alert')).not.toBeInTheDocument() })
export const ServerRefuses = submitStory(
  failApi('post', '/auth/setup', 409, 'This instance already has an administrator.', 'error.auth.alreadySetUp'),
  async (c) => { await waitFor(() => expect(c.getByRole('alert')).toHaveTextContent('This instance already has an administrator.')) },
)
export const Mobile: Story = phoneViewport
